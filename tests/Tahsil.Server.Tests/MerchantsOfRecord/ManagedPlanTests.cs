using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>What is planned for the period end, cancellations with their refunds, and trials of managed subscriptions (SUB-41, SUB-43, SUB-45, SUB-47).</summary>
public sealed class ManagedPlanTests(TahsilServerFixture server)
{
    private static readonly DateTimeOffset Renewal = FakeBillingClock.Start.AddMonths(1);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "SUB-43")]
    public async Task ADowngrade_WaitsForTheNextPeriod_InTahsilOnly()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-plus-monthly-usd");

        var planned = await shop.ChangeAsync(sale.Subscription, Later("team-monthly-usd"));
        await shop.DeliverAsync();

        // The provider has the new plan already, with nothing charged; the customer keeps what they paid for.
        shop.Provider.Calls.ShouldContain($"change {sale.Reference} None to team-monthly-usd×1");
        var waiting = await shop.SubscriptionAsync(sale.Subscription);
        waiting.Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd");
        (waiting.ScheduledChange!.EffectiveAt, waiting.ScheduledChange.Items.Single().Price.Key).ShouldBe((Renewal, "team-monthly-usd"));
        planned.ScheduledChange!.EffectiveAt.ShouldBe(Renewal);
        shop.Email.Sent.ShouldBeEmpty("a lower price needs no notice");

        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();

        var renewed = await shop.SubscriptionAsync(sale.Subscription);
        (renewed.Items.Single().Price.Key, renewed.ScheduledChange, renewed.CurrentPeriodStart).ShouldBe(("team-monthly-usd", null, Renewal));
        (await shop.InvoicesAsync(sale.Subscription))[^1].Total.ShouldBe(3_600);
    }

    [Fact]
    [Trait("Requirement", "SUB-43")]
    public async Task APlannedChange_IsTakenBack_OrGivesWay()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-plus-monthly-usd");
        await shop.ChangeAsync(sale.Subscription, Later("team-monthly-usd"));

        (await shop.ChangeAsync(sale.Subscription, new Dictionary<string, object?> { ["scheduledChange"] = null })).ScheduledChange.ShouldBeNull();
        ItemsThere(shop, sale).ShouldBe(["team-plus-monthly-usd"]);

        // An upgrade now is prorated from the plan the customer has, not from the one that waited.
        await shop.ChangeAsync(sale.Subscription, Later("team-monthly-usd"));
        shop.Provider.Calls.Clear();
        var upgraded = await shop.ChangeAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 2 } } });
        (upgraded.ScheduledChange, upgraded.Items.Single().Quantity).ShouldBe((null, 2));
        shop.Provider.Calls.ShouldBe([$"change {sale.Reference} None to team-plus-monthly-usd×1", $"change {sale.Reference} AlwaysInvoice to team-plus-monthly-usd×2"]);
        shop.Provider.Transactions(sale.Reference)[^1].Total.ShouldBe(7_200);

        // When the second step is refused, the customer stays on the plan they have, and the answer says what is gone.
        await shop.ChangeAsync(sale.Subscription, Later("team-monthly-usd"));
        shop.Provider.Declines = true;
        using var refused = await shop.SendAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 5 } } });
        var body = await refused.Content.ReadAsStringAsync(CancellationToken);
        body.ShouldContain("subscription.change_payment_failed");
        body.ShouldContain("has been taken back");
        var current = await shop.SubscriptionAsync(sale.Subscription);
        (current.ScheduledChange, current.Items.Single().Quantity).ShouldBe((null, 2));

        // A cancellation at the period end and a planned change exclude each other.
        shop.Provider.Declines = false;
        await shop.ChangeAsync(sale.Subscription, Later("team-monthly-usd"));
        var canceled = await shop.ChangeAsync(sale.Subscription, new { }, "cancel");
        (canceled.CancelAt, canceled.ScheduledChange).ShouldBe((Renewal, null));
        ItemsThere(shop, sale).ShouldBe(["team-plus-monthly-usd"]);
        (await shop.RefusedAsync(sale.Subscription, Later("team-monthly-usd"))).ShouldBe("subscription.invalid", "it would never take effect");
    }

    [Fact]
    [Trait("Requirement", "SUB-47")]
    [Trait("Requirement", "NTF-16")]
    public async Task APriceIncrease_ForAPerson_WaitsForThePeriodEnd_AndIsAnnounced()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        (await shop.RefusedAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } } })).ShouldBe("subscription.price_increase_notice_required");
        await shop.ChangeAsync(sale.Subscription, Later("team-plus-monthly-usd"));
        await shop.Host.RunWorkersUntilIdleAsync();

        var email = shop.Email.Sent.ShouldHaveSingleItem();
        email.To.ShouldBe("ada@example.com");
        email.Text.ShouldContain("60");
        (await shop.SubscriptionAsync(sale.Subscription)).ScheduledChange!.EffectiveAt.ShouldBe(Renewal, "thirty days bind the seller, which is the provider");
    }

    [Fact]
    [Trait("Requirement", "SUB-41")]
    [Trait("Requirement", "NTF-16")]
    public async Task ACancellation_AtThePeriodEnd_IsConfirmedByEmail_AndTakenBack()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        var planned = await shop.ChangeAsync(sale.Subscription, new { reason = "requested_by_customer", feedback = "too_expensive", comment = "Next year maybe." }, "cancel");
        await shop.DeliverAsync();
        (planned.Status, planned.CancelAtPeriodEnd, planned.CancelAt, planned.CancellationComment).ShouldBe((SubscriptionStatus.Active, true, Renewal, "Next year maybe."));
        shop.Email.Sent.ShouldHaveSingleItem().To.ShouldBe("ada@example.com");

        (await shop.ChangeAsync(sale.Subscription, new { }, "resume")).CancelAt.ShouldBeNull();
        shop.Provider.Subscription(sale.Reference).CancelAt.ShouldBeNull();
        (await shop.RefusedAsync(sale.Subscription, new { }, "resume")).ShouldBe("subscription.not_resumable");

        await shop.ChangeAsync(sale.Subscription, new { reason = "requested_by_customer" }, "cancel");
        await shop.DeliverAsync();
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        var ended = await shop.SubscriptionAsync(sale.Subscription);
        (ended.Status, ended.CancellationReason).ShouldBe((SubscriptionStatus.Canceled, CancellationReason.RequestedByCustomer), "the reason given when it was planned stays");
    }

    [Fact]
    [Trait("Requirement", "SUB-43")]
    [Trait("Requirement", "SUB-41")]
    [Trait("Requirement", "SUB-49")]
    public async Task AfterARenewalNobodyToldAbout_AChangeStartsFromTheNewPeriod()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var downgraded = await shop.SellAsync("team-plus-monthly-usd");
        var canceled = await shop.SellToAsync("grace@example.com", null, "team-monthly-usd");
        await shop.Host.RunWorkersUntilIdleAsync();
        shop.Time.SetUtcNow(Renewal.AddMinutes(1));
        shop.Provider.Renew(downgraded.Reference);
        shop.Provider.Renew(canceled.Reference);
        shop.Provider.TakeEvents();

        shop.Provider.Away = true;
        (await shop.RefusedAsync(downgraded.Subscription, Later("team-monthly-usd"))).ShouldBe("subscription.provider_unavailable");
        (await shop.RefusedAsync(canceled.Subscription, new { at = "period_end" }, "cancel")).ShouldBe("subscription.provider_unavailable");
        shop.Provider.Away = false;

        // The new month is paid, so the smaller plan waits for the month after it.
        var planned = await shop.ChangeAsync(downgraded.Subscription, Later("team-monthly-usd"));
        (planned.CurrentPeriodStart, planned.Items.Single().Price.Key, planned.ScheduledChange!.EffectiveAt).ShouldBe((Renewal, "team-plus-monthly-usd", Renewal.AddMonths(1)));
        (await shop.InvoicesAsync(downgraded.Subscription)).Count.ShouldBe(2);

        // The last payment is the new month's, not the one before.
        await shop.ChangeAsync(canceled.Subscription, new { at = "now", refund = "last_payment" }, "cancel");
        await shop.DeliverAsync();
        (await shop.InvoicesAsync(canceled.Subscription)).Select(invoice => (invoice.PeriodStart, invoice.AmountRefunded)).ShouldBe([(FakeBillingClock.Start, 0), (Renewal, 3_600)]);
    }

    [Theory]
    [InlineData("last_payment", 3_600)]
    [InlineData("prorated", 1_800)]
    [Trait("Requirement", "SUB-41")]
    [Trait("Requirement", "PAY-31")]
    [Trait("Requirement", "ENG-27")]
    public async Task ACancellationNow_GivesBackOnceItIsConfirmed(string refund, long expected)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start + ((Renewal - FakeBillingClock.Start) / 2));

        shop.Provider.Next(new Mishap.Refuses(ManagedRefusal.Unavailable));
        (await shop.RefusedAsync(sale.Subscription, new { at = "now", refund }, "cancel")).ShouldBe("subscription.provider_unavailable");
        await shop.Host.RunWorkersUntilIdleAsync();
        shop.Provider.Refunds().ShouldBeEmpty("nothing was canceled");

        (await shop.ChangeAsync(sale.Subscription, new { at = "now", refund }, "cancel")).Status.ShouldBe(SubscriptionStatus.Canceled);
        await shop.DeliverAsync();

        shop.Provider.Refunds().ShouldHaveSingleItem().Amount.MinorUnits.ShouldBe(expected);
        (await shop.InvoicesAsync(sale.Subscription)).ShouldHaveSingleItem().AmountRefunded.ShouldBe(expected);
        (await shop.EventsAsync(prefix: "refund.")).ShouldBe(["refund.created", "refund.succeeded"], ignoreOrder: true);
        shop.Provider.Calls.Count(call => call.StartsWith("cancel", StringComparison.Ordinal)).ShouldBe(2);
    }

    [Fact]
    [Trait("Requirement", "SUB-45")]
    [Trait("Requirement", "SUB-42")]
    public async Task ATrial_IsMoved_ChangedForFree_AndEnded()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("pro-monthly-usd");

        var later = FakeBillingClock.Start.AddDays(20);
        var moved = await shop.ChangeAsync(sale.Subscription, new { trialEnd = later });
        (moved.Status, moved.TrialEnd, moved.CurrentPeriodEnd).ShouldBe((SubscriptionStatus.Trialing, later, later));
        await shop.ChangeAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } } });
        shop.Provider.Calls.ShouldContain($"change {sale.Reference} None to team-plus-monthly-usd×1");
        await shop.DeliverAsync();
        (await shop.InvoicesAsync(sale.Subscription)).ShouldBeEmpty("a trial is free");

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(5));
        var paying = await shop.ChangeAsync(sale.Subscription, new { trialEnd = "now" });
        await shop.DeliverAsync();

        (paying.Status, paying.CurrentPeriodStart, paying.CurrentPeriodEnd).ShouldBe(
            (SubscriptionStatus.Active, FakeBillingClock.Start.AddDays(5), FakeBillingClock.Start.AddDays(5).AddMonths(1)));
        (await shop.InvoicesAsync(sale.Subscription)).ShouldHaveSingleItem().Total.ShouldBe(7_200);
        (await shop.RefusedAsync(sale.Subscription, new { trialEnd = "now" })).ShouldNotBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "SUB-45")]
    public async Task ATrial_ThatRunsOut_IsChargedByTheProvider(bool declined)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("pro-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(14));
        shop.Provider.Declines = declined;

        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();

        var subscription = await shop.SubscriptionAsync(sale.Subscription);
        (subscription.Status, subscription.CurrentPeriodStart).ShouldBe((declined ? SubscriptionStatus.PastDue : SubscriptionStatus.Active, FakeBillingClock.Start.AddDays(14)));
        var invoice = (await shop.InvoicesAsync(sale.Subscription)).ShouldHaveSingleItem();
        (invoice.Total, invoice.Status, invoice.BillingReason).ShouldBe((6_000, declined ? InvoiceStatus.Open : InvoiceStatus.Paid, BillingReason.SubscriptionCycle));
    }

    private static object Later(string price) => new { items = new[] { new { price, quantity = 1 } }, effective = "period_end" };

    private static List<string> ItemsThere(ManagedShop shop, CompletedSale sale)
    {
        var there = shop.Provider.Subscription(sale.Reference).Items.Select(item => item.PriceId).ToList();
        return shop.QueryAsync(context => context.Prices.Where(price => there.Contains(price.Id)).Select(price => price.Key!).ToListAsync(CancellationToken)).GetAwaiter().GetResult();
    }
}
