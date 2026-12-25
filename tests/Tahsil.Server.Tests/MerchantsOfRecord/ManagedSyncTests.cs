using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tahsil.Application.Common;
using Tahsil.Contracts;
using Tahsil.Infrastructure.Clock;
using Tahsil.Infrastructure.Workers;
using Tahsil.Providers.Abstractions;
using static Tahsil.Server.Tests.Subscriptions.SubscriptionScenarios;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>How Tahsil keeps up with a merchant of record that says nothing: by asking, on schedule and on request (SUB-49, ENG-25 to ENG-28).</summary>
public sealed class ManagedSyncTests(TahsilServerFixture server)
{
    private static readonly DateTimeOffset Renewal = FakeBillingClock.Start.AddMonths(1);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "ENG-26")]
    [Trait("Requirement", "SUB-49")]
    public async Task ARenewal_NobodyToldAbout_IsFoundWithinTwoHours()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        (await SyncAtAsync(shop, sale)).ShouldBe(FakeBillingClock.Start.AddMinutes(15), "a new one is asked about soon");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(15));
        (await SyncAtAsync(shop, sale)).ShouldBe(FakeBillingClock.Start.AddMinutes(15).AddDays(7));

        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Renew(sale.Reference);
        shop.Provider.TakeEvents();
        await shop.AdvanceToAsync(Renewal.AddMinutes(119));
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(1);
        await shop.AdvanceToAsync(Renewal.AddMinutes(120));

        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);
        (await shop.SubscriptionAsync(sale.Subscription)).CurrentPeriodEnd.ShouldBe(Renewal.AddMonths(1));
        (await shop.AttentionAsync()).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Requirement", "ENG-26")]
    [Trait("Requirement", "ENG-6")]
    public async Task AProvider_ThatIsAwayForDays_IsAskedWithGrowingWaits_AndShownToAnOperator()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Renew(sale.Reference);
        shop.Provider.TakeEvents();
        shop.Provider.Away = true;

        var asked = shop.Provider.Calls.Count;
        for (var minutes = 120; minutes <= 24 * 60; minutes += 5)
        {
            await shop.AdvanceToAsync(Renewal.AddMinutes(minutes));
        }

        (shop.Provider.Calls.Count - asked).ShouldBeInRange(8, 40, "it is not asked every five minutes for a day");
        (await shop.AttentionAsync()).ShouldBeEmpty();
        await shop.AdvanceToAsync(Renewal.AddDays(4));
        (await shop.AttentionAsync()).ShouldBe(["provider_sync_overdue"]);
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Active, "nothing is known, so nothing changes");

        shop.Provider.Away = false;
        await shop.AdvanceToAsync(Renewal.AddDays(6));
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);
        (await shop.AttentionAsync()).Count.ShouldBe(1);
    }

    [Fact]
    [Trait("Requirement", "ENG-25")]
    [Trait("Requirement", "ENG-4")]
    public async Task TwoInstances_AskOnce()
    {
        var database = server.NewDatabase("managed-two");
        await using var shop = await ManagedShop.OpenAsync(server, database: database);
        var sale = await shop.SellAsync("team-monthly-usd");
        await using var other = IsolatedHosts.Create(server, database, shop.Time, services =>
        {
            services.AddSingleton<TimeProvider>(shop.Time);
            services.AddSingleton<IPaymentProvider>(shop.Provider);
        });
        var workers = other.Services.GetServices<IHostedService>().OfType<IRunnableWorker>().Single(worker => worker.Name == "provider-sync");
        shop.Time.SetUtcNow(Renewal);
        shop.Provider.Renew(sale.Reference);
        shop.Provider.TakeEvents();
        shop.Time.SetUtcNow(Renewal.AddHours(3));
        var asked = shop.Provider.Calls.Count(call => call.StartsWith("read", StringComparison.Ordinal));

        var processed = await Task.WhenAll(shop.SyncDueAsync(), workers.RunBatchAsync(CancellationToken));

        processed.Sum().ShouldBe(1);
        (shop.Provider.Calls.Count(call => call.StartsWith("read", StringComparison.Ordinal)) - asked).ShouldBe(1);
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);
    }

    [Fact]
    [Trait("Requirement", "SUB-49")]
    [Trait("Requirement", "SUB-37")]
    public async Task AnApplication_CanAskForItNow()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        shop.Provider.ChangeThere(sale.Reference, running => running.CancelAt = running.PeriodEnd);
        shop.Provider.TakeEvents();

        using (var synced = await shop.Api.PostPathAsync($"/api/v1/subscriptions/{sale.Subscription}/sync"))
        {
            synced.StatusCode.ShouldBe(HttpStatusCode.OK, await synced.Content.ReadAsStringAsync(CancellationToken));
            var answer = await synced.ReadAsync<SubscriptionResponse>();
            (answer.CancelAt, answer.ManagedBy!.Provider, answer.ManagedBy.Reference).ShouldBe((Renewal, FakeMerchantOfRecord.ProviderKey, sale.Reference));
        }

        shop.Provider.Away = true;
        using (var away = await shop.Api.PostPathAsync($"/api/v1/subscriptions/{sale.Subscription}/sync"))
        {
            (away.StatusCode, await away.ProblemCodeAsync()).ShouldBe((HttpStatusCode.ServiceUnavailable, "subscription.provider_unavailable"));
        }

        var own = await CreateAsync(shop.Api, new CreateSubscriptionRequest
        {
            Customer = await CompanyAsync(shop.Api),
            Items = [new SubscriptionItemRequest { Price = "team-monthly-usd" }],
            CollectionMethod = CollectionMethod.SendInvoice,
            DaysUntilDue = 14,
        });
        own.ManagedBy.ShouldBeNull();
        using var refused = await shop.Api.PostPathAsync($"/api/v1/subscriptions/{own.Id}/sync");
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest, "Tahsil runs it, so there is nobody to ask");
    }

    [Fact]
    [Trait("Requirement", "ENG-28")]
    [Trait("Requirement", "SUB-37")]
    [Trait("Requirement", "ENG-23")]
    public async Task TimeTravel_MovesWhatTahsilRuns_AndLeavesTheRestWhereItIs()
    {
        await using var shop = await ManagedShop.OpenAsync(server, services: services => services.AddSingleton<BillingClock, OffsetBillingClock>());
        var sale = await shop.SellAsync("team-monthly-usd");
        var own = await CreateAsync(shop.Api, new CreateSubscriptionRequest
        {
            Customer = await CompanyAsync(shop.Api),
            Items = [new SubscriptionItemRequest { Price = "team-monthly-usd" }],
            CollectionMethod = CollectionMethod.SendInvoice,
            DaysUntilDue = 365,
        });
        var before = await shop.SubscriptionAsync(sale.Subscription);
        var asked = shop.Provider.Calls.Count;

        using var travel = await shop.Api.PostAsJsonAsync(new Uri("/api/v1/test/clock", UriKind.Relative), new AdvanceClockRequest { AdvanceBy = "P1Y" }, ApiClients.Json, CancellationToken);
        travel.StatusCode.ShouldBe(HttpStatusCode.OK, await travel.Content.ReadAsStringAsync(CancellationToken));

        (await shop.InvoicesAsync(own.Id)).Count.ShouldBe(13);
        shop.Provider.Calls.Count.ShouldBe(asked);
        (await shop.SubscriptionAsync(sale.Subscription)).ShouldBeEquivalentTo(before);
        (await shop.AttentionAsync()).ShouldBeEmpty("a year has not passed at the provider");

        // Real time goes on, and with it the provider and its worker.
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Renew(sale.Reference);
        shop.Provider.TakeEvents();
        await shop.AdvanceToAsync(Renewal.AddHours(2));
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);
        (await shop.SubscriptionAsync(sale.Subscription)).CurrentPeriodEnd.ShouldBe(Renewal.AddMonths(1));
    }

    private static Task<DateTimeOffset?> SyncAtAsync(ManagedShop shop, CompletedSale sale) =>
        shop.QueryAsync(context => context.ProviderSubscriptions.Where(row => row.SubscriptionId == sale.Subscription).Select(row => row.SyncAt).SingleAsync(CancellationToken));
}
