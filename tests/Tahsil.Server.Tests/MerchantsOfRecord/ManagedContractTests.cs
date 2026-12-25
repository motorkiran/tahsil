using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>What the engine and a merchant of record's adapter tell each other (ADP-19 to ADP-22), and what is kept of it (DOM-21).</summary>
public sealed class ManagedContractTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "ADP-19")]
    [Trait("Requirement", "ADP-20")]
    public async Task TheCapability_TheInterfaceAndTheSeller_GoTogether()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        var adapters = shop.Host.Services.GetServices<IPaymentProvider>().ToList();

        adapters.Count.ShouldBeGreaterThanOrEqualTo(7);
        foreach (var adapter in adapters)
        {
            var (descriptor, managed) = (adapter.Descriptor, adapter is IMerchantOfRecord);
            (descriptor.Capabilities.MerchantOfRecord, descriptor.Seller is not null).ShouldBe((managed, managed), descriptor.Key);
            if (managed)
            {
                descriptor.Capabilities.ChargesSavedCards.ShouldBeFalse($"{descriptor.Key} charges its customers itself");
                descriptor.Capabilities.SavesCards.ShouldBe(CardSaving.None, descriptor.Key);
            }
        }

        adapters.Where(adapter => adapter is IMerchantOfRecord).Select(adapter => adapter.Descriptor.Key).ShouldBe(["paddle", FakeMerchantOfRecord.ProviderKey], ignoreOrder: true);
    }

    [Fact]
    [Trait("Requirement", "ADP-21")]
    public async Task ASale_IsDescribedLineByLine_InTahsilsTerms()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        using (var described = await shop.Api.PatchJsonAsync(
            "/api/v1/products/team", new UpdateProductRequest { Description = "For the whole team", Metadata = new Dictionary<string, string> { ["paddle_tax_category"] = "saas" } }))
        {
            described.StatusCode.ShouldBe(HttpStatusCode.OK, await described.Content.ReadAsStringAsync(CancellationToken));
        }

        await shop.OpenOverlayAsync(await shop.SessionAsync(
            ["team-monthly-eur"], request => request with { Items = [new CheckoutItemRequest { Price = "team-monthly-eur", Quantity = 3 }] }));
        var euros = shop.Provider.LastSale.ShouldNotBeNull();
        await shop.OpenOverlayAsync(await shop.SessionAsync(["team-monthly-usd", "setup-fee-usd"]), "grace@example.com");
        var withAFee = shop.Provider.LastSale.ShouldNotBeNull();
        await shop.OpenOverlayAsync(await shop.SessionAsync(["pro-monthly-usd"]), "edsger@example.com");
        var trial = shop.Provider.LastSale.ShouldNotBeNull();

        var seats = euros.Lines.ShouldHaveSingleItem();
        (seats.PriceKey, seats.ProductName, seats.ProductDescription, seats.ProductMetadata["paddle_tax_category"]).ShouldBe(("team-monthly-eur", "Team", "For the whole team", "saas"));
        (seats.Quantity, seats.UnitAmount, seats.Amount, seats.Tax, seats.Interval).ShouldBe((3, 3_600, 10_800, TaxBehavior.Inclusive, new SaleInterval(SaleIntervalUnit.Month, 1)));
        euros.TrialDays.ShouldBeNull();
        withAFee.Lines.Select(line => (line.PriceKey, line.Interval is not null)).ShouldBe([("team-monthly-usd", true), ("setup-fee-usd", false)], ignoreOrder: true);
        (trial.TrialDays, trial.Lines.ShouldHaveSingleItem().PriceKey).ShouldBe((14, "pro-monthly-usd"));
    }

    [Fact]
    [Trait("Requirement", "DOM-21")]
    [Trait("Requirement", "ADP-22")]
    [Trait("Requirement", "SUB-37")]
    public async Task AManagedSubscription_HasNothingThatTahsilsOwnEngineWouldActOn()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        var stored = await shop.QueryAsync(context => context.Subscriptions.SingleAsync(row => row.Id == sale.Subscription, CancellationToken));
        (stored.NextCycleAt, stored.DefaultPaymentMethodId, stored.DiscountId, stored.ManagedByConnectionId).ShouldBe((null, null, null, shop.Connection));
        var provider = await shop.QueryAsync(context => context.ProviderSubscriptions.SingleAsync(CancellationToken));
        (provider.Reference, provider.VersionAt.UtcTicks / 10).ShouldBe((sale.Reference, shop.Provider.Subscription(sale.Reference).VersionAt.UtcTicks / 10));

        // The database refuses a card of Tahsil's on it as well.
        await Should.ThrowAsync<Exception>(shop.Host.ExecuteSqlAsync($"UPDATE tahsil.subscriptions SET next_cycle_at = now() WHERE id = {sale.Subscription}"));
    }

    [Theory]
    [InlineData(200, HttpStatusCode.OK)]
    [InlineData(260, HttpStatusCode.RequestEntityTooLarge)]
    [Trait("Requirement", "PAY-23")]
    [Trait("Requirement", "PDL-20")]
    public async Task Notifications_CarryWholeObjects_SoTheyMayBeLarger(int kilobytes, HttpStatusCode expected)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var id = shop.Provider.Tell();
        using var client = shop.Host.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri($"/provider-notifications/{shop.Connection}", UriKind.Relative))
        {
            Content = JsonContent.Create(new { id, padding = new string('x', kilobytes * 1024) }),
        };
        request.Headers.Add("X-Signature", FakeMerchantOfRecord.Signature);

        using var response = await client.SendAsync(request, CancellationToken);

        response.StatusCode.ShouldBe(expected);
    }
}
