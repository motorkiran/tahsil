using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>Who tells what about managed subscriptions: the provider writes to the customer (NTF-16), and applications hear the same events as ever (EVT-15).</summary>
public sealed class ManagedMessageTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "NTF-16")]
    [Trait("Requirement", "ENG-28")]
    [Trait("Requirement", "SUB-37")]
    public async Task WhatTheProviderSays_TahsilDoesNotRepeat()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var yearly = await shop.SellAsync("team-yearly-usd");
        var trial = await shop.SellToAsync("grace@example.com", null, "pro-monthly-usd");

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(12));
        (await shop.EventsAsync(trial.Subscription)).ShouldContain("subscription.trial_will_end");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(14));
        shop.Provider.Declines = true;
        shop.Provider.Renew(trial.Reference);
        await shop.DeliverAsync();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddYears(1).AddDays(-13));
        (await shop.EventsAsync(yearly.Subscription)).ShouldContain("subscription.will_renew");
        shop.Provider.Declines = false;
        using (await shop.RefundAsync(yearly.Payment, 100))
        {
        }

        await shop.Host.RunWorkersUntilIdleAsync();

        shop.Email.Sent.ShouldBeEmpty();
        var skipped = await shop.QueryAsync(context => context.NotificationLogs.Where(row => row.Reason == "sent_by_provider").Select(row => row.Type).Distinct().ToListAsync(CancellationToken));
        skipped.ShouldBe(["trial_ending", "upcoming_renewal", "refund_issued"], ignoreOrder: true, "a failed payment is not even queued: Tahsil does not chase it");
    }

    [Fact]
    [Trait("Requirement", "EVT-15")]
    [Trait("Requirement", "INV-36")]
    public async Task Events_SayWhoRunsTheSubscription_AndWhoIssuedTheInvoice()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        var transaction = shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        shop.Provider.Declines = false;
        shop.Provider.Retry(transaction);
        await shop.DeliverAsync();
        await shop.ChangeAsync(sale.Subscription, new CancelSubscriptionRequest { At = "now" }, "cancel");

        var events = await shop.QueryAsync(context => context.AuditEvents.Where(row => row.Action.StartsWith("subscription.") || row.Action.StartsWith("invoice.")).ToListAsync(CancellationToken));
        var data = events.ConvertAll(row => (row.Action, Data: JsonDocument.Parse(row.Data!).RootElement));
        foreach (var (action, details) in data)
        {
            var (name, value) = action.StartsWith("subscription.", StringComparison.Ordinal) ? ("managedBy", "mor-main") : ("issuedBy", "provider");
            details.GetProperty(name).GetString().ShouldBe(value, action);
        }

        data.Select(row => row.Action).Distinct().ShouldBe(
            ["subscription.created", "invoice.finalized", "invoice.paid", "subscription.renewed", "subscription.past_due", "invoice.payment_failed", "subscription.updated", "subscription.canceled"], ignoreOrder: true);
        var renewed = data.Single(row => row.Action == "subscription.renewed").Data;
        (renewed.TryGetProperty("invoiceId", out var invoice) && invoice.ValueKind != JsonValueKind.Null).ShouldBeFalse("the provider bills on its own; the invoice's events follow");
        data.Where(row => row.Action == "invoice.paid").Select(row => row.Data.GetProperty("number").GetString()).ShouldBe(
            shop.Provider.Transactions(sale.Reference).Select(sold => sold.InvoiceNumber), ignoreOrder: true);
    }
}
