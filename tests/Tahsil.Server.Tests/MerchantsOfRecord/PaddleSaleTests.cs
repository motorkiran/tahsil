using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tahsil.Contracts;
using Tahsil.Infrastructure.Providers;
using Tahsil.Server.Tests.Checkout;
using PaymentStatus = Tahsil.Domain.Payments.PaymentStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>
/// The engine with the real Paddle adapter, over a Paddle that answers as its API reference describes: what the fake
/// provider lets pass and the adapter refuses, or the other way around, shows here.
/// </summary>
public sealed class PaddleSaleTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("team-monthly-usd", SubscriptionStatus.Active, 3_600)]
    [InlineData("pro-monthly-usd", SubscriptionStatus.Trialing, 0)]
    [Trait("Requirement", "PDL-6")]
    [Trait("Requirement", "PDL-9")]
    [Trait("Requirement", "PDL-11")]
    [Trait("Requirement", "PDL-21")]
    [Trait("Requirement", "CHK-36")]
    public async Task ASubscription_IsSoldFollowedAndEnded(string price, SubscriptionStatus status, long charged)
    {
        PaddleStub? stub = null;
        await using var shop = await ManagedShop.OpenAsync(server, services: services =>
        {
            stub = new PaddleStub(services.Select(service => service.ImplementationInstance).OfType<TimeProvider>().Last());
            services.AddHttpClient(ProviderContextFactory.ClientName("paddle")).ConfigurePrimaryHttpMessageHandler(() => stub);
        });
        var paddle = stub.ShouldNotBeNull();
        var connection = await ConnectAsync(shop);

        var session = await shop.SessionAsync([price]);
        using (var submitted = await CheckoutBrowser.SubmitAsync(shop.Browser, session.Url!, CheckoutBrowser.Form("ada@example.com", "Ada Lovelace", [])))
        {
            var overlay = await submitted.Content.ReadAsStringAsync(CancellationToken);
            submitted.StatusCode.ShouldBe(HttpStatusCode.OK, overlay);
            overlay.ShouldContain($"transactionId: \"{PaddleStub.Transaction}\"");
        }

        paddle.Pay();
        var payment = await shop.QueryAsync(context => context.Payments.SingleAsync(CancellationToken));
        using (var returned = await shop.Browser.GetAsync(new Uri($"{session.Url}/return/{payment.Id}"), CancellationToken))
        {
            returned.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await CheckoutBrowser.ParseAsync(returned)).QuerySelector("#continue")!.GetAttribute("href").ShouldBe("https://shop.example.com/done");
        }

        (await shop.QueryAsync(context => context.Payments.SingleAsync(CancellationToken))).ShouldSatisfyAllConditions(
            paid => paid.Status.ShouldBe(PaymentStatus.Succeeded),
            paid => paid.Amount.ShouldBe(charged));
        (await shop.AttentionAsync()).ShouldBeEmpty("what was sold is what was offered");
        var id = await shop.QueryAsync(context => context.Subscriptions.Select(row => row.Id).SingleAsync(CancellationToken));
        var sold = await shop.SubscriptionAsync(id);
        (sold.Status, sold.ManagedBy!.Provider, sold.ManagedBy.Reference).ShouldBe((status, "paddle", PaddleStub.Subscription));

        (await shop.ChangeAsync(id, new { at = "period_end" }, "cancel")).CancelAt.ShouldBe(sold.CurrentPeriodEnd);
        await shop.AdvanceToAsync(sold.CurrentPeriodEnd);
        using (var told = await NotifyAsync(shop, connection, paddle.End()))
        {
            told.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await shop.Host.RunWorkersUntilIdleAsync();
        (await shop.SubscriptionAsync(id)).Status.ShouldBe(SubscriptionStatus.Canceled);
        paddle.Unexpected.ShouldBeEmpty();
    }

    /// <summary>A sandbox connection for dollars. Its keys only look like Paddle's.</summary>
    private static async Task<Guid> ConnectAsync(ManagedShop shop)
    {
        using var created = await shop.Api.PostJsonAsync("/api/v1/provider-connections", new CreateConnectionRequest
        {
            Key = "paddle",
            Provider = "paddle",
            Name = "Paddle",
            Environment = ConnectionEnvironment.Sandbox,
            Credentials = new Dictionary<string, string>
            {
                ["apiKey"] = string.Join('_', "pdl", "sdbx", "apikey", new string('0', 26), new string('0', 22), "000"),
                ["notificationSecret"] = PaddleStub.Secret,
            },
            Settings = new Dictionary<string, JsonElement> { ["clientToken"] = JsonSerializer.SerializeToElement("test_" + new string('0', 27)) },
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(CancellationToken));
        using var routed = await shop.Api.PutAsJsonAsync("/api/v1/provider-connections/routing", new Dictionary<string, string> { ["TRY"] = "simulator", ["USD"] = "paddle" }, ApiClients.Json, CancellationToken);
        routed.StatusCode.ShouldBe(HttpStatusCode.OK, await routed.Content.ReadAsStringAsync(CancellationToken));
        return (await created.ReadAsync<ConnectionResponse>()).Id;
    }

    private static async Task<HttpResponseMessage> NotifyAsync(ManagedShop shop, Guid connection, (string Body, string Signature) notification)
    {
        using var client = shop.Host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/provider-notifications/{connection}", UriKind.Relative))
        {
            Content = new StringContent(notification.Body, Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Paddle-Signature", notification.Signature);
        return await client.SendAsync(request, CancellationToken);
    }

    /// <summary>Paddle's API for one sale: it keeps what it is asked to sell, and adds 20% tax.</summary>
    private sealed class PaddleStub(TimeProvider time) : HttpMessageHandler
    {
        public const string Transaction = "txn_01hv8wptq8987qeep44cyrewp9";
        public const string Subscription = "sub_01hv8x29kz0t586xy6zn1a62ny";
        public static readonly string Secret = string.Join('_', "pdl", "ntfset", new string('0', 26), new string('0', 32));

        private JsonObject _transaction = [];
        private JsonObject _subscription = [];

        /// <summary>Requests nobody described.</summary>
        public List<string> Unexpected { get; } = [];

        /// <summary>The customer pays: the sale is billed, and its recurring items become a subscription.</summary>
        public void Pay()
        {
            var now = time.GetUtcNow();
            var items = _transaction["items"]!.AsArray();
            var price = items[0]!["price"]!;
            var trial = price["trial_period"]?["frequency"]?.GetValue<int>();
            var end = trial is { } days ? now.AddDays(days) : now.AddMonths(1);
            var period = new JsonObject { ["starts_at"] = At(now), ["ends_at"] = At(end) };
            _subscription = new JsonObject
            {
                ["id"] = Subscription,
                ["status"] = trial is null ? "active" : "trialing",
                ["customer_id"] = _transaction["customer_id"]!.DeepClone(),
                ["currency_code"] = "USD",
                ["created_at"] = At(now),
                ["updated_at"] = At(now),
                ["started_at"] = At(now),
                ["current_billing_period"] = period,
                ["scheduled_change"] = null,
                ["items"] = new JsonArray(new JsonObject
                {
                    ["quantity"] = items[0]!["quantity"]!.DeepClone(),
                    ["price"] = price.DeepClone(),
                    ["product"] = price["product"]!.DeepClone(),
                    ["trial_dates"] = trial is null ? null : period.DeepClone(),
                }),
            };
            _transaction["status"] = "completed";
            _transaction["subscription_id"] = Subscription;
            _transaction["billed_at"] = At(now);
            _transaction["billing_period"] = period.DeepClone();
            _transaction["invoice_number"] = "325-10566";
        }

        /// <summary>The subscription is over: Paddle's signed notification.</summary>
        public (string Body, string Signature) End()
        {
            var now = time.GetUtcNow();
            _subscription["status"] = "canceled";
            _subscription["canceled_at"] = At(now);
            _subscription["updated_at"] = At(now);
            _subscription["scheduled_change"] = null;
            _subscription["current_billing_period"] = null;
            var body = new JsonObject { ["event_id"] = "evt_1", ["event_type"] = "subscription.canceled", ["occurred_at"] = At(now), ["data"] = _subscription.DeepClone() }.ToJsonString();
            var seconds = now.ToUnixTimeSeconds();
            return (body, $"ts={seconds};h1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), Encoding.UTF8.GetBytes($"{seconds}:{body}")))}");
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? [] : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
            var call = $"{request.Method} {request.RequestUri!.AbsolutePath}";
            JsonObject? data = call switch
            {
                "POST /customers" => Customer(body),
                "POST /transactions" => _transaction = Sale(body),
                $"GET /transactions/{Transaction}" => _transaction,
                $"GET /subscriptions/{Subscription}" => _subscription,
                $"POST /subscriptions/{Subscription}/cancel" when body["effective_from"]!.GetValue<string>() == "next_billing_period" => Planned(),
                _ => null,
            };
            if (data is null && call is "GET /transactions" or "GET /adjustments")
            {
                return Answer(HttpStatusCode.OK, new JsonArray());
            }

            if (data is null)
            {
                Unexpected.Add(call);
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = JsonContent.Create(new { error = new { type = "request_error", code = "not_found", detail = call } }) };
            }

            return Answer(request.Method == HttpMethod.Post ? HttpStatusCode.Created : HttpStatusCode.OK, data.DeepClone());
        }

        private static HttpResponseMessage Answer(HttpStatusCode status, JsonNode data) =>
            new(status) { Content = JsonContent.Create(new JsonObject { ["data"] = data, ["meta"] = new JsonObject { ["request_id"] = "1", ["pagination"] = new JsonObject { ["has_more"] = false } } }) };

        private static JsonObject Customer(JsonObject body)
        {
            var customer = body.DeepClone().AsObject();
            customer["id"] = "ctm_01hv8wt8nffez4p2t6typn4a5j";
            customer["status"] = "active";
            return customer;
        }

        private JsonObject Sale(JsonObject body)
        {
            var sale = body.DeepClone().AsObject();
            var item = sale["items"]!.AsArray().ShouldHaveSingleItem()!;
            var price = item["price"]!;
            price["id"] = "pri_01gsz8x8sawmvhz1pv30nge1ke";
            var subtotal = price["trial_period"] is null ? long.Parse(price["unit_price"]!["amount"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) * item["quantity"]!.GetValue<int>() : 0;
            var totals = new JsonObject { ["subtotal"] = Money(subtotal), ["discount"] = "0", ["tax"] = Money(subtotal / 5), ["total"] = Money(subtotal * 6 / 5) };
            var line = new JsonObject { ["price_id"] = price["id"]!.DeepClone(), ["quantity"] = item["quantity"]!.DeepClone(), ["tax_rate"] = "0.2", ["totals"] = totals.DeepClone(), ["product"] = price["product"]!.DeepClone() };
            totals["grand_total"] = Money(subtotal * 6 / 5);
            sale["id"] = Transaction;
            sale["status"] = "ready";
            sale["origin"] = "api";
            sale["created_at"] = At(time.GetUtcNow());
            sale["updated_at"] = At(time.GetUtcNow());
            sale["details"] = new JsonObject { ["totals"] = totals, ["line_items"] = new JsonArray(line) };
            sale["payments"] = new JsonArray();
            return sale;
        }

        private JsonObject Planned()
        {
            _subscription["updated_at"] = At(time.GetUtcNow().AddSeconds(1));
            _subscription["scheduled_change"] = new JsonObject { ["action"] = "cancel", ["effective_at"] = _subscription["current_billing_period"]!["ends_at"]!.DeepClone() };
            return _subscription;
        }

        private static string Money(long amount) => amount.ToString(System.Globalization.CultureInfo.InvariantCulture);

        private static string At(DateTimeOffset instant) => instant.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }
}
