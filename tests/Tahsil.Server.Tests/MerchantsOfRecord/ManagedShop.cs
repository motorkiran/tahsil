using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Tahsil.Application.Notifications;
using Tahsil.Contracts;
using Tahsil.Infrastructure.Persistence;
using Tahsil.Infrastructure.Workers;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Tests.Checkout;
using Tahsil.Server.Tests.Notifications;
using PaymentStatus = Tahsil.Domain.Payments.PaymentStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>A sale that completed: the session, the customer, and the subscription with its provider's ID, if any.</summary>
internal sealed record CompletedSale(Guid Session, Guid Customer, Guid? Invoice, Guid Payment, Guid Subscription, string Reference);

/// <summary>
/// A shop that sells in dollars through <see cref="FakeMerchantOfRecord"/> and in lira through the simulator, from
/// October 1, 2026 at 09:00 UTC, with both clocks in the test's hands. Dollar prices are before tax: Team is $30.00
/// monthly, Plus $60.00, Team yearly $300.00, Pro $50.00 with a trial of 14 days, and the setup fee $10.00.
/// </summary>
internal sealed class ManagedShop : IAsyncDisposable
{
    public static readonly string[] Permissions =
    [
        .. Subscriptions.SubscriptionScenarios.Permissions, TahsilPermissions.AuditRead, TahsilPermissions.ConnectionsRead,
    ];

    private ManagedShop(WebApplicationFactory<Program> host, HttpClient api, FakeMerchantOfRecord provider, FakeTimeProvider time, CapturingEmailSender email, Guid connection)
    {
        (Host, Api, Provider, Time, Email, Connection) = (host, api, provider, time, email, connection);
        Browser = CheckoutBrowser.Open(host);
    }

    public WebApplicationFactory<Program> Host { get; }

    public HttpClient Api { get; }

    /// <summary>The customer's browser, which follows no redirects.</summary>
    public HttpClient Browser { get; }

    public FakeMerchantOfRecord Provider { get; }

    public FakeTimeProvider Time { get; }

    public CapturingEmailSender Email { get; }

    public Guid Connection { get; }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    public static async Task<ManagedShop> OpenAsync(
        TahsilServerFixture server, IReadOnlyDictionary<string, string?>? settings = null, Action<IServiceCollection>? services = null, string? database = null)
    {
        var time = new FakeTimeProvider(FakeBillingClock.Start);
        var provider = new FakeMerchantOfRecord(time);
        var email = new CapturingEmailSender();
        var host = IsolatedHosts.Create(
            server,
            database ?? server.NewDatabase("managed"),
            time,
            collection =>
            {
                collection.AddSingleton<TimeProvider>(time);
                collection.AddSingleton<IPaymentProvider>(provider);
                collection.AddSingleton<IEmailSender>(email);
                services?.Invoke(collection);
            },
            settings);
        var api = await host.CreateClientWithAsync(Permissions);
        await ProvisionAsync(api);
        return new ManagedShop(host, api, provider, time, email, await ConnectAsync(api));
    }

    public async ValueTask DisposeAsync()
    {
        Browser.Dispose();
        Api.Dispose();
        await Host.DisposeAsync();
    }

    /// <summary>A checkout session for prices that one customer buys, alone or several.</summary>
    public async Task<CheckoutSessionResponse> SessionAsync(IReadOnlyList<string> prices, Func<CreateCheckoutSessionRequest, CreateCheckoutSessionRequest>? with = null)
    {
        using var created = await Api.PostJsonAsync("/api/v1/checkout-sessions", Request(prices, with));
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(CancellationToken));
        return await created.ReadAsync<CheckoutSessionResponse>();
    }

    public static CreateCheckoutSessionRequest Request(IReadOnlyList<string> prices, Func<CreateCheckoutSessionRequest, CreateCheckoutSessionRequest>? with = null)
    {
        var request = new CreateCheckoutSessionRequest
        {
            Mode = prices.All(price => price.StartsWith("setup", StringComparison.Ordinal)) ? CheckoutMode.Payment : CheckoutMode.Subscription,
            Items = [.. prices.Select(price => new CheckoutItemRequest { Price = price })],
            CustomerDetails = new CheckoutCustomerDetails { Locale = "en" },
            SuccessUrl = "https://shop.example.com/done",
        };
        return with?.Invoke(request) ?? request;
    }

    /// <summary>The customer submits Tahsil's form, which opens the provider's overlay; returns the payment's reference.</summary>
    public async Task<string> OpenOverlayAsync(CheckoutSessionResponse session, string email = "ada@example.com", string name = "Ada Lovelace")
    {
        using var submitted = await CheckoutBrowser.SubmitAsync(Browser, session.Url!, CheckoutBrowser.Form(email, name, []));
        var page = await CheckoutBrowser.ParseAsync(submitted);
        submitted.StatusCode.ShouldBe(HttpStatusCode.OK, page.QuerySelector("#checkout-error")?.TextContent);
        return Provider.ReferenceOf(page.QuerySelector("#overlay").ShouldNotBeNull(page.Body!.TextContent).GetAttribute("data-transaction")!);
    }

    /// <summary>The provider sends the customer back to Tahsil.</summary>
    public async Task<HttpResponseMessage> ReturnAsync(Uri checkout, string reference)
    {
        var payment = await QueryAsync(context => context.Payments.SingleAsync(row => row.Reference == reference, CancellationToken));
        return await Browser.GetAsync(new Uri($"{checkout}/return/{payment.Id}"), CancellationToken);
    }

    /// <summary>A customer buys: the form, the overlay, the payment there and its notification.</summary>
    public async Task<CompletedSale> SellAsync(params string[] prices) => await SellToAsync("ada@example.com", null, prices);

    public async Task<CompletedSale> SellToAsync(string email, Guid? customer, params string[] prices)
    {
        var session = await SessionAsync(prices, request => customer is null ? request : request with { Customer = customer, CustomerDetails = null });
        Provider.Pay(await OpenOverlayAsync(session, email));
        await DeliverAsync();
        var stored = await QueryAsync(context => context.CheckoutSessions.SingleAsync(row => row.Id == session.Id, CancellationToken));
        stored.Status.ShouldBe(Domain.Checkout.CheckoutStatus.Complete);
        var reference = stored.SubscriptionId is { } id
            ? await QueryAsync(context => context.ProviderSubscriptions.Where(row => row.SubscriptionId == id).Select(row => row.Reference).SingleAsync(CancellationToken))
            : string.Empty;
        return new CompletedSale(session.Id, stored.CustomerId!.Value, stored.InvoiceId, stored.PaymentId!.Value, stored.SubscriptionId ?? Guid.Empty, reference);
    }

    /// <summary>Delivers events as the provider would and lets the workers apply them; every waiting one when none is named.</summary>
    public async Task DeliverAsync(params IEnumerable<string>? events)
    {
        var named = events?.ToList();
        foreach (var id in named is { Count: > 0 } ? named : Provider.TakeEvents())
        {
            using var delivered = await NotifyAsync(id);
            delivered.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await Host.RunWorkersUntilIdleAsync();
    }

    public async Task<HttpResponseMessage> NotifyAsync(string id, string? signature = FakeMerchantOfRecord.Signature)
    {
        using var client = Host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/provider-notifications/{Connection}", UriKind.Relative)) { Content = JsonContent.Create(new { id }) };
        if (signature is not null)
        {
            request.Headers.Add("X-Signature", signature);
        }

        return await client.SendAsync(request, CancellationToken);
    }

    /// <summary>Moves both clocks and lets the workers do what is due, as one step.</summary>
    public async Task AdvanceToAsync(DateTimeOffset instant)
    {
        Time.SetUtcNow(instant);
        await Host.RunWorkersUntilIdleAsync();
    }

    public Task<int> SyncDueAsync() => Worker("provider-sync").RunBatchAsync(CancellationToken);

    public IRunnableWorker Worker(string name) => Host.Services.GetServices<IHostedService>().OfType<IRunnableWorker>().Single(worker => worker.Name == name);

    public Task<SubscriptionResponse> SubscriptionAsync(Guid id) => Subscriptions.SubscriptionScenarios.GetSubscriptionAsync(Api, id);

    /// <summary>A change that succeeds: a patch of the subscription, or an action such as <c>cancel</c>.</summary>
    public async Task<SubscriptionResponse> ChangeAsync(Guid id, object change, string? action = null)
    {
        using var response = await SendAsync(id, change, action);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
        return await response.ReadAsync<SubscriptionResponse>();
    }

    /// <summary>A change that is refused, with the problem's code.</summary>
    public async Task<string?> RefusedAsync(Guid id, object change, string? action = null)
    {
        using var response = await SendAsync(id, change, action);
        response.IsSuccessStatusCode.ShouldBeFalse(await response.Content.ReadAsStringAsync(CancellationToken));
        return await response.ProblemCodeAsync();
    }

    public Task<HttpResponseMessage> SendAsync(Guid id, object change, string? action = null) =>
        action is null ? Api.PatchJsonAsync($"/api/v1/subscriptions/{id}", change) : Api.PostJsonAsync($"/api/v1/subscriptions/{id}/{action}", change);

    /// <summary>A company, whose prices may go up at once (SUB-34), buys.</summary>
    public async Task<CompletedSale> SellToACompanyAsync(params string[] prices) =>
        await SellToAsync("billing@acme.example", await Subscriptions.SubscriptionScenarios.CompanyAsync(Api), prices);

    public async Task<IReadOnlyList<InvoiceResponse>> InvoicesAsync(Guid subscription) =>
        [.. (await Subscriptions.SubscriptionScenarios.GetAsync<Page<InvoiceResponse>>(Api, $"/api/v1/invoices?subscription={subscription}&limit=200")).Items.Reverse()];

    public async Task<IReadOnlyList<PaymentResponse>> PaymentsAsync(Guid invoice) =>
        (await Subscriptions.SubscriptionScenarios.GetAsync<Page<PaymentResponse>>(Api, $"/api/v1/payments?invoice={invoice}")).Items;

    /// <summary>Asks for a refund; the answer says whether it is done.</summary>
    public Task<HttpResponseMessage> RefundAsync(Guid payment, long? amount = null) =>
        Api.PostJsonAsync("/api/v1/refunds", new CreateRefundRequest { Payment = payment, Amount = amount });

    public async Task<IReadOnlyList<RefundResponse>> RefundsAsync(Guid payment) =>
        (await Subscriptions.SubscriptionScenarios.GetAsync<Page<RefundResponse>>(Api, $"/api/v1/refunds?payment={payment}")).Items;

    /// <summary>What was recorded about a subject, oldest first; without a subject, everything.</summary>
    public Task<List<string>> EventsAsync(Guid? subject = null, string prefix = "") =>
        QueryAsync(context => context.AuditEvents.Where(row => (subject == null || row.SubjectId == subject.ToString()) && row.Action.StartsWith(prefix))
            .OrderBy(row => row.OccurredAt).ThenBy(row => row.Id).Select(row => row.Action).ToListAsync(CancellationToken));

    public async Task<Dictionary<string, int>> CountEventsAsync(string prefix) =>
        (await EventsAsync(prefix: prefix)).CountBy(action => action).ToDictionary(StringComparer.Ordinal);

    public Task<List<string>> AttentionAsync() => QueryAsync(async context =>
        (await context.AttentionItems.OrderBy(row => row.Id).Select(row => row.Kind).ToListAsync(CancellationToken))
        .ConvertAll(kind => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(kind.ToString())));

    public Task<PaymentStatus> PaymentStatusAsync(string reference) =>
        QueryAsync(context => context.Payments.Where(row => row.Reference == reference).Select(row => row.Status).SingleAsync(CancellationToken));

    public async Task<T> QueryAsync<T>(Func<TahsilDbContext, Task<T>> action)
    {
        await using var scope = Host.Services.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<TahsilDbContext>());
    }

    private static async Task ProvisionAsync(HttpClient api)
    {
        using var provisioned = await api.PostJsonAsync("/api/v1/provisioning", new ProvisioningDocument
        {
            TaxRates = [new ProvisionedTaxRate { Key = "kdv-20", Name = "KDV", Percentage = 20, Inclusive = true }],
            Meters = [new ProvisionedMeter { Key = "calls", Name = "Calls", Aggregation = MeterAggregation.Sum }],
            Products =
            [
                new ProvisionedProduct
                {
                    Key = "team",
                    Name = "Team",
                    Prices =
                    [
                        Recurring("team-monthly-usd", PriceInterval.Month, 3_000),
                        Recurring("team-plus-monthly-usd", PriceInterval.Month, 6_000),
                        Recurring("team-yearly-usd", PriceInterval.Year, 30_000),
                        Recurring("team-monthly-eur", PriceInterval.Month, 3_600) with { Currency = "EUR", TaxRate = "kdv-20" },
                        Recurring("team-monthly-try", PriceInterval.Month, 30_000) with { Currency = "TRY", TaxRate = "kdv-20" },
                        new ProvisionedPrice { Key = "setup-fee-usd", Currency = "USD", Type = PriceType.OneTime, UnitAmount = 1_000 },
                        new ProvisionedPrice { Key = "setup-tiny-usd", Currency = "USD", Type = PriceType.OneTime, UnitAmount = 50 },
                        new ProvisionedPrice
                        {
                            Key = "calls-monthly-usd", Currency = "USD", Type = PriceType.Recurring, Interval = PriceInterval.Month, IntervalCount = 1, UsageType = UsageType.Metered, Meter = "calls",
                            UnitAmount = 1,
                        },
                    ],
                },
                new ProvisionedProduct { Key = "pro", Name = "Pro", Prices = [Recurring("pro-monthly-usd", PriceInterval.Month, 5_000) with { TrialDays = 14 }] },
            ],
        });
        provisioned.StatusCode.ShouldBe(HttpStatusCode.OK, await provisioned.Content.ReadAsStringAsync(CancellationToken));
    }

    private static async Task<Guid> ConnectAsync(HttpClient api)
    {
        using var created = await api.PostJsonAsync("/api/v1/provider-connections", new CreateConnectionRequest
        {
            Key = "mor-main",
            Provider = FakeMerchantOfRecord.ProviderKey,
            Name = "Mor",
            Environment = ConnectionEnvironment.Sandbox,
            Credentials = new Dictionary<string, string> { ["apiKey"] = FakeMerchantOfRecord.ApiKey },
        });
        created.StatusCode.ShouldBe(HttpStatusCode.Created, await created.Content.ReadAsStringAsync(CancellationToken));
        var connection = (await created.ReadAsync<ConnectionResponse>()).Id;
        using var routed = await api.PutAsJsonAsync("/api/v1/provider-connections/routing", new Dictionary<string, string> { ["TRY"] = "simulator", ["USD"] = "mor-main", ["EUR"] = "mor-main" }, ApiClients.Json, CancellationToken);
        routed.StatusCode.ShouldBe(HttpStatusCode.OK, await routed.Content.ReadAsStringAsync(CancellationToken));
        return connection;
    }

    private static ProvisionedPrice Recurring(string key, PriceInterval interval, long amount) => new()
    {
        Key = key,
        Currency = "USD",
        Type = PriceType.Recurring,
        Interval = interval,
        IntervalCount = 1,
        UsageType = UsageType.Licensed,
        UnitAmount = amount,
    };
}
