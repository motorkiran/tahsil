using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;
using PaymentStatus = Tahsil.Contracts.PaymentStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>
/// What a merchant of record does on its own: it renews, fails to collect, tries again and gives up, and Tahsil follows
/// with the same record whatever the order, number and loss of its notifications (SUB-39, INV-30, PAY-28).
/// </summary>
public sealed class ManagedRenewalTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "PAY-28")]
    [Trait("Requirement", "INV-30")]
    [Trait("Requirement", "DUN-14")]
    public async Task ARenewal_ThatFailsThreeTimesAndIsPaid_IsOneInvoiceWithOnePayment(bool reversed)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        var renewal = FakeBillingClock.Start.AddMonths(1);
        await shop.AdvanceToAsync(renewal);
        shop.Provider.Declines = true;
        var transaction = shop.Provider.Renew(sale.Reference);
        shop.Provider.Retry(transaction);
        shop.Provider.Retry(transaction);
        var failures = shop.Provider.TakeEvents();
        await shop.DeliverAsync(reversed ? failures.Reverse() : failures);

        var unpaid = (await shop.InvoicesAsync(sale.Subscription))[^1];
        (unpaid.Status, unpaid.AmountRemaining, unpaid.AttemptCount).ShouldBe((InvoiceStatus.Open, 3_600, 3));
        (unpaid.NextPaymentAttemptAt, unpaid.DunningStartedAt, unpaid.AutoAdvance).ShouldBe((null, null, false), "Tahsil does not chase it");
        var payment = (await shop.PaymentsAsync(unpaid.Id)).ShouldHaveSingleItem();
        (payment.Status, payment.FailureCode).ShouldBe((PaymentStatus.Failed, "insufficient_funds"));
        var subscription = await shop.SubscriptionAsync(sale.Subscription);
        subscription.Status.ShouldBe(SubscriptionStatus.PastDue);
        subscription.PastDueSince.ShouldBe(renewal);

        // Weeks later Tahsil still did nothing of its own, and then the customer's new card works.
        await shop.AdvanceToAsync(renewal.AddDays(10));
        shop.Provider.Transactions(sale.Reference).Count.ShouldBe(2);
        shop.Provider.Declines = false;
        shop.Provider.Retry(transaction);
        var recovery = shop.Provider.TakeEvents();
        await shop.DeliverAsync(reversed ? recovery.Reverse() : recovery);

        var paid = (await shop.InvoicesAsync(sale.Subscription))[^1];
        (paid.Id, paid.Status, paid.AmountPaid, paid.AmountRemaining).ShouldBe((unpaid.Id, InvoiceStatus.Paid, 3_600, 0));
        paid.Number.ShouldNotBeNull();
        var settled = (await shop.PaymentsAsync(unpaid.Id)).ShouldHaveSingleItem();
        (settled.Id, settled.Status, settled.FailureCode).ShouldBe((payment.Id, PaymentStatus.Succeeded, null));
        var active = await shop.SubscriptionAsync(sale.Subscription);
        (active.Status, active.PastDueSince).ShouldBe((SubscriptionStatus.Active, null));

        (await shop.CountEventsAsync("invoice.")).ShouldBe(new Dictionary<string, int> { ["invoice.finalized"] = 2, ["invoice.paid"] = 2, ["invoice.payment_failed"] = 3 }, ignoreOrder: true);
        (await shop.EventsAsync(sale.Subscription)).Count(action => action == "subscription.past_due").ShouldBe(1);
        (await shop.AttentionAsync()).ShouldBeEmpty("a success after failures is the normal course here");
        shop.Email.Sent.ShouldBeEmpty("the provider writes to the customer about it");
    }

    [Fact]
    [Trait("Requirement", "SUB-39")]
    [Trait("Requirement", "INV-30")]
    [Trait("Requirement", "SUB-38")]
    public async Task ARenewal_ThatIsNeverPaid_EndsTheSubscription_ForThatReason()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1).AddDays(20));
        shop.Provider.CancelThere(sale.Reference);
        await shop.DeliverAsync();

        var subscription = await shop.SubscriptionAsync(sale.Subscription);
        (subscription.Status, subscription.CancellationReason, subscription.EndedAt).ShouldBe(
            (SubscriptionStatus.Canceled, CancellationReason.PaymentFailed, FakeBillingClock.Start.AddMonths(1).AddDays(20)));
        (await shop.InvoicesAsync(sale.Subscription))[^1].Status.ShouldBe(InvoiceStatus.Void);
        (await shop.CountEventsAsync("invoice."))["invoice.voided"].ShouldBe(1);

        // Canceled is final: a picture from before changes nothing, and after a last look nobody asks again.
        shop.Provider.ChangeThere(sale.Reference, running => running.Status = ManagedSubscriptionStatus.Active);
        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Canceled);
    }

    [Fact]
    [Trait("Requirement", "SUB-39")]
    [Trait("Requirement", "ENG-26")]
    public async Task ACancellationAtTheProvider_IsFollowed_AndReadOnceMore()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        // The customer plans it in the provider's own portal, takes it back, and then ends it.
        var end = FakeBillingClock.Start.AddMonths(1);
        shop.Provider.ChangeThere(sale.Reference, running => running.CancelAt = running.PeriodEnd);
        await shop.DeliverAsync();
        var planned = await shop.SubscriptionAsync(sale.Subscription);
        (planned.Status, planned.CancelAtPeriodEnd, planned.CancelAt).ShouldBe((SubscriptionStatus.Active, true, end));
        shop.Provider.ChangeThere(sale.Reference, running => running.CancelAt = null);
        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).CancelAt.ShouldBeNull();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(3));
        shop.Provider.CancelThere(sale.Reference);
        await shop.DeliverAsync();

        var ended = await shop.SubscriptionAsync(sale.Subscription);
        (ended.Status, ended.CancellationReason).ShouldBe((SubscriptionStatus.Canceled, CancellationReason.CanceledAtProvider));
        (await shop.EventsAsync(sale.Subscription)).ShouldBe(["subscription.created", "subscription.updated", "subscription.updated", "subscription.canceled"], ignoreOrder: true);

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(5));
        var asked = shop.Provider.Calls.Count;
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(60));
        shop.Provider.Calls.Count.ShouldBe(asked, "it is over");
    }

    [Fact]
    [Trait("Requirement", "SUB-39")]
    public async Task PausedAndUnknownThings_AskAnOperator()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        shop.Provider.ChangeThere(sale.Reference, running => running.Status = ManagedSubscriptionStatus.Paused);
        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.PastDue);

        shop.Provider.ChangeThere(sale.Reference, running =>
        {
            running.Status = ManagedSubscriptionStatus.Active;
            running.Lines = [running.Lines[0] with { PriceId = Guid.Empty, ProductName = "Sold in the dashboard" }];
        });
        await shop.DeliverAsync();
        var kept = await shop.SubscriptionAsync(sale.Subscription);
        (kept.Status, kept.Items.Single().Price.Key).ShouldBe((SubscriptionStatus.Active, "team-monthly-usd"));
        (await shop.AttentionAsync()).ShouldBe(["subscription_paused_at_provider", "provider_items_unknown"], ignoreOrder: true);

        // Other items that Tahsil knows are simply followed.
        var plus = await shop.QueryAsync(context => context.Prices.Where(price => price.Key == "team-plus-monthly-usd").Select(price => price.Id).SingleAsync(CancellationToken));
        shop.Provider.ChangeThere(sale.Reference, running => running.Lines = [running.Lines[0] with { PriceId = plus, Quantity = 2 }]);
        await shop.DeliverAsync();
        var changed = (await shop.SubscriptionAsync(sale.Subscription)).Items.Single();
        (changed.Price.Key, changed.Quantity).ShouldBe(("team-plus-monthly-usd", 2));
    }

    [Fact]
    [Trait("Requirement", "PAY-28")]
    [Trait("Requirement", "INV-30")]
    [Trait("Requirement", "DOM-22")]
    public async Task WhatWasNotSoldByTahsil_IsIgnored_AndATransactionHasOneInvoice()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Renew(sale.Reference);
        var transaction = shop.Provider.Transactions(sale.Reference)[^1];
        shop.Provider.TakeEvents();

        await shop.DeliverAsync(Enumerable.Range(0, 5).Select(_ => shop.Provider.Tell(new NotificationUpdate.TransactionChanged(transaction))));
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);

        string[] elsewhere =
        [
            shop.Provider.Tell(new NotificationUpdate.TransactionChanged(transaction with { Id = "txn_elsewhere", SubscriptionId = "sub_elsewhere" })),
            shop.Provider.Tell(new NotificationUpdate.SubscriptionChanged(shop.Provider.Subscription(sale.Reference) with { Id = "sub_elsewhere" })),
        ];
        await shop.DeliverAsync(elsewhere);
        (await shop.QueryAsync(context => context.Invoices.CountAsync(CancellationToken))).ShouldBe(2);
        var ignored = await shop.QueryAsync(context => context.ProviderNotifications.Where(row => elsewhere.Contains(row.ProviderEventId)).Select(row => row.Status.ToString()).ToListAsync(CancellationToken));
        ignored.ShouldBe(["Ignored", "Ignored"]);
        (await shop.AttentionAsync()).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Requirement", "INV-31")]
    [Trait("Requirement", "INV-32")]
    [Trait("Requirement", "INV-36")]
    public async Task ACredit_AndSumsThatAreOff_AreCopiedAsTheyAre()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Renew(sale.Reference);
        var renewal = shop.Provider.Transactions(sale.Reference)[^1];
        shop.Provider.TakeEvents();

        // $6.00 of the total come from the provider's credit; then a transaction whose tax is a cent off.
        await shop.DeliverAsync(shop.Provider.Tell(new NotificationUpdate.TransactionChanged(renewal with { Credit = 600, Charged = 3_000 })));
        await shop.DeliverAsync(shop.Provider.Tell(new NotificationUpdate.TransactionChanged(renewal with { Id = "txn_off", InvoiceNumber = "74-90001", Tax = 599, Total = 3_599, Charged = 3_599 })));
        await shop.DeliverAsync(shop.Provider.Tell(new NotificationUpdate.TransactionChanged(renewal with { Id = "txn_free", InvoiceNumber = "74-90002", Credit = 3_600, Charged = 0 })));

        var invoices = (await shop.InvoicesAsync(sale.Subscription)).ToDictionary(invoice => invoice.Number!, StringComparer.Ordinal);
        var credited = invoices[renewal.InvoiceNumber!];
        (credited.Total, credited.AppliedBalance, credited.AmountDue, credited.AmountPaid, credited.Status).ShouldBe((3_600, 600, 3_000, 3_000, InvoiceStatus.Paid));
        (invoices["74-90001"].TaxTotal, invoices["74-90001"].Total).ShouldBe((599, 3_599));
        (invoices["74-90002"].AmountDue, invoices["74-90002"].Status).ShouldBe((0, InvoiceStatus.Paid));
        (await shop.PaymentsAsync(invoices["74-90002"].Id)).ShouldBeEmpty("the credit paid all of it");
        (await shop.QueryAsync(context => context.BalanceTransactions.CountAsync(CancellationToken))).ShouldBe(0, "Tahsil's own balance has no part in it");

        var payment = await shop.QueryAsync(context => context.Payments.SingleAsync(row => row.Id == sale.Payment, CancellationToken));
        (payment.ProviderData["fee"], payment.ProviderData["earnings"], payment.ProviderData["card_last4"]).ShouldBe(("230", "2770", "4242"));

        // Tahsil's own invoices are numbered as if nothing else existed.
        (await shop.QueryAsync(context => context.Invoices.CountAsync(row => row.Number != null, CancellationToken))).ShouldBe(0);
        using var found = await shop.Api.GetPathAsync($"/api/v1/invoices?number={renewal.InvoiceNumber!.ToString(CultureInfo.InvariantCulture)}");
        (await found.ReadAsync<Page<InvoiceResponse>>()).Items.ShouldHaveSingleItem().Id.ShouldBe(credited.Id);
    }
}
