using System.Net;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;
using RefundStatus = Tahsil.Contracts.RefundStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>
/// Money that goes back to customers of a merchant of record: what Tahsil asks for waits for the provider's decision
/// (PAY-31), and what the provider or a bank decides is recorded once (PAY-30). A Team month is $30.00 and $6.00 tax.
/// </summary>
public sealed class ManagedRefundTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "PAY-31")]
    public async Task ARefund_WaitsForTheProvidersDecision_OneAtATime(bool approves)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        shop.Provider.RefundsWait = true;

        using var asked = await shop.RefundAsync(sale.Payment, 1_000);
        asked.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await asked.ReadAsync<RefundResponse>()).Status.ShouldBe(RefundStatus.Processing);
        using (var second = await shop.RefundAsync(sale.Payment, 500))
        {
            (second.StatusCode, await second.ProblemCodeAsync()).ShouldBe((HttpStatusCode.Conflict, "refund.in_progress"));
        }

        shop.Provider.Refunds().Count.ShouldBe(1, "the second one was refused before any call");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(3));
        shop.Provider.Decide(shop.Provider.Transactions(sale.Reference)[0].Id, approves);
        await shop.DeliverAsync();

        var refund = (await shop.RefundsAsync(sale.Payment)).ShouldHaveSingleItem();
        (refund.Status, refund.FailureCode).ShouldBe(approves ? (RefundStatus.Succeeded, null) : (RefundStatus.Failed, "rejected"));
        (await shop.InvoicesAsync(sale.Subscription)).Single().AmountRefunded.ShouldBe(approves ? 1_000 : 0);
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Active);

        // With the decision made, the rest can be asked for.
        shop.Provider.RefundsWait = false;
        using var rest = await shop.RefundAsync(sale.Payment);
        (await rest.ReadAsync<RefundResponse>()).ShouldSatisfyAllConditions(
            next => next.Status.ShouldBe(RefundStatus.Succeeded),
            next => next.Amount.ShouldBe(approves ? 2_600 : 3_600));
    }

    [Fact]
    [Trait("Requirement", "PAY-31")]
    [Trait("Requirement", "ENG-15")]
    public async Task ADecision_NobodyToldAbout_IsFoundByAsking_AndWorriesNobodyForTwoWeeks()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        shop.Provider.RefundsWait = true;
        using (await shop.RefundAsync(sale.Payment))
        {
        }

        for (var day = 1; day <= 13; day++)
        {
            await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(day));
        }

        (await shop.AttentionAsync()).ShouldBeEmpty("a merchant of record may take days");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(15));
        (await shop.AttentionAsync()).ShouldBe(["reconciliation_overdue"]);

        shop.Provider.Decide(shop.Provider.Transactions(sale.Reference)[0].Id, approves: true);
        shop.Provider.TakeEvents();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(17));
        (await shop.RefundsAsync(sale.Payment)).Single().Status.ShouldBe(RefundStatus.Succeeded);
    }

    [Theory]
    [InlineData(ProviderRefundKind.Refund, RefundReason.ProviderDecision)]
    [InlineData(ProviderRefundKind.Chargeback, RefundReason.Chargeback)]
    [Trait("Requirement", "PAY-30")]
    [Trait("Requirement", "PAY-22")]
    [Trait("Requirement", "DOM-23")]
    public async Task MoneyThatGoesBackThere_IsRecordedOnce_AndChangesNoSubscription(ProviderRefundKind kind, RefundReason reason)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        var transaction = shop.Provider.Transactions(sale.Reference)[0].Id;

        var id = shop.Provider.GiveBack(transaction, 1_200, kind);
        shop.Provider.GiveBack(transaction, 1_200, kind, again: id);
        await shop.DeliverAsync();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(8));

        var refund = (await shop.RefundsAsync(sale.Payment)).ShouldHaveSingleItem();
        (refund.Status, refund.Amount, refund.Reason, refund.ProviderRefundId, refund.Actor.Type).ShouldBe((RefundStatus.Succeeded, 1_200, reason, id, ActorKind.System));
        (await shop.InvoicesAsync(sale.Subscription)).Single().ShouldSatisfyAllConditions(
            invoice => invoice.AmountRefunded.ShouldBe(1_200),
            invoice => invoice.Status.ShouldBe(InvoiceStatus.Paid));
        (await shop.CountEventsAsync("refund.")).ShouldBe(new Dictionary<string, int> { ["refund.created"] = 1, ["refund.succeeded"] = 1 }, ignoreOrder: true);
        (await shop.AttentionAsync()).ShouldBe(kind == ProviderRefundKind.Chargeback ? ["chargeback"] : []);
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Active, "the provider ends it if it wants to");

        // Nobody can ask for a refund and claim that the provider decided it.
        using var pretended = await shop.Api.PostJsonAsync("/api/v1/refunds", new CreateRefundRequest { Payment = sale.Payment, Reason = reason });
        (await pretended.ProblemCodeAsync()).ShouldBe("refund.reason_not_allowed");
    }

    [Fact]
    [Trait("Requirement", "PAY-30")]
    public async Task AChargeback_ThatIsReversed_AsksAnOperator_AndKeepsTheRefund()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        var transaction = shop.Provider.Transactions(sale.Reference)[0].Id;

        shop.Provider.GiveBack(transaction, 3_600, ProviderRefundKind.Chargeback);
        await shop.DeliverAsync();
        shop.Provider.GiveBack(transaction, 3_600, ProviderRefundKind.ChargebackReversed);
        await shop.DeliverAsync();

        (await shop.RefundsAsync(sale.Payment)).ShouldHaveSingleItem().Status.ShouldBe(RefundStatus.Succeeded);
        (await shop.AttentionAsync()).ShouldBe(["chargeback", "chargeback_reversed"], ignoreOrder: true);
    }

    [Fact]
    [Trait("Requirement", "PAY-30")]
    [Trait("Requirement", "DOM-19")]
    public async Task MoreThanWhatIsLeft_IsRecordedUpToIt_AndShownToAnOperator()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        using (await shop.RefundAsync(sale.Payment, 3_000))
        {
        }

        shop.Provider.GiveBack(shop.Provider.Transactions(sale.Reference)[0].Id, 1_000);
        await shop.DeliverAsync();

        (await shop.RefundsAsync(sale.Payment)).Select(refund => refund.Amount).ShouldBe([3_000, 600], ignoreOrder: true);
        (await shop.InvoicesAsync(sale.Subscription)).Single().AmountRefunded.ShouldBe(3_600);
        (await shop.AttentionAsync()).ShouldBe(["amount_mismatch"]);
    }

    [Fact]
    [Trait("Requirement", "PAY-30")]
    [Trait("Requirement", "SUB-49")]
    public async Task WhatAnOperatorResolved_IsNotRaisedAgainByEverySync()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        var transaction = shop.Provider.Transactions(sale.Reference)[0].Id;
        shop.Provider.GiveBack(transaction, 3_600, ProviderRefundKind.Chargeback);
        shop.Provider.GiveBack(transaction, 3_600, ProviderRefundKind.ChargebackReversed);
        shop.Provider.GiveBack(transaction, 1_000);
        await shop.DeliverAsync();
        string[] raised = ["amount_mismatch", "chargeback", "chargeback_reversed"];
        (await shop.AttentionAsync()).ShouldBe(raised, ignoreOrder: true);
        await shop.QueryAsync(async context =>
        {
            foreach (var item in await context.AttentionItems.ToListAsync(CancellationToken))
            {
                item.Resolve("Seen", Domain.Common.Actor.System, shop.Time.GetUtcNow());
            }

            return await context.SaveChangesAsync(CancellationToken);
        });

        using (var synced = await shop.Api.PostPathAsync($"/api/v1/subscriptions/{sale.Subscription}/sync"))
        {
            synced.StatusCode.ShouldBe(HttpStatusCode.OK, await synced.Content.ReadAsStringAsync(CancellationToken));
        }

        (await shop.AttentionAsync()).ShouldBe(raised, ignoreOrder: true);
        (await shop.RefundsAsync(sale.Payment)).ShouldHaveSingleItem().Amount.ShouldBe(3_600);

        // Another one is news.
        shop.Provider.GiveBack(transaction, 500);
        await shop.DeliverAsync();
        (await shop.AttentionAsync()).Count(kind => kind == "amount_mismatch").ShouldBe(2);
    }

    [Fact]
    [Trait("Requirement", "PAY-30")]
    [Trait("Requirement", "SUB-49")]
    public async Task ARefund_OfARenewalTahsilHasNotHeardOf_IsFoundWithIt()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        var renewal = shop.Provider.Renew(sale.Reference);
        shop.Provider.TakeEvents();
        shop.Provider.GiveBack(renewal, 3_600);
        await shop.DeliverAsync();
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(1);

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1).AddHours(2));

        var invoice = (await shop.InvoicesAsync(sale.Subscription))[^1];
        (invoice.Status, invoice.AmountPaid, invoice.AmountRefunded).ShouldBe((InvoiceStatus.Paid, 3_600, 3_600));
        (await shop.RefundsAsync((await shop.PaymentsAsync(invoice.Id)).Single().Id)).ShouldHaveSingleItem().Reason.ShouldBe(RefundReason.ProviderDecision);
    }

    [Fact]
    [Trait("Requirement", "PAY-27")]
    [Trait("Requirement", "PAY-15")]
    public async Task AnotherCurrency_IsNotWhatWasAskedFor()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["setup-fee-usd"]);
        var reference = await shop.OpenOverlayAsync(session);
        shop.Provider.ChargesIn = "EUR";

        shop.Provider.Pay(reference);
        await shop.DeliverAsync();

        (await shop.AttentionAsync()).ShouldBe(["amount_mismatch"]);
        (await shop.PaymentStatusAsync(reference)).ShouldBe(Domain.Payments.PaymentStatus.Succeeded);
        (await shop.QueryAsync(context => context.CheckoutSessions.SingleAsync(row => row.Id == session.Id, CancellationToken))).Status.ShouldNotBe(Domain.Checkout.CheckoutStatus.Complete);
    }

    [Fact]
    [Trait("Requirement", "PAY-33")]
    public async Task ADisabledConnection_SellsNothingNew_AndServesWhatItSold()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        using (var disabled = await shop.Api.PatchJsonAsync("/api/v1/provider-connections/mor-main", new UpdateConnectionRequest { Enabled = false }))
        {
            disabled.StatusCode.ShouldBe(HttpStatusCode.OK, await disabled.Content.ReadAsStringAsync(CancellationToken));
        }

        using (var refused = await shop.Api.PostJsonAsync("/api/v1/checkout-sessions", ManagedShop.Request(["team-monthly-usd"])))
        {
            refused.IsSuccessStatusCode.ShouldBeFalse();
        }

        // Its notifications, changes, syncs, refunds and cancellations go on.
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        (await shop.InvoicesAsync(sale.Subscription)).Count.ShouldBe(2);
        (await shop.ChangeAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd" } } })).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd");
        using (var synced = await shop.Api.PostPathAsync($"/api/v1/subscriptions/{sale.Subscription}/sync"))
        {
            synced.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        using (var refunded = await shop.RefundAsync(sale.Payment))
        {
            (await refunded.ReadAsync<RefundResponse>()).Status.ShouldBe(RefundStatus.Succeeded);
        }

        (await shop.ChangeAsync(sale.Subscription, new CancelSubscriptionRequest { At = "now" }, "cancel")).Status.ShouldBe(SubscriptionStatus.Canceled);

        using var deleted = await shop.Api.DeleteAsync(new Uri("/api/v1/provider-connections/mor-main", UriKind.Relative), CancellationToken);
        deleted.StatusCode.ShouldBe(HttpStatusCode.Conflict, "what it sold is still there");
    }
}
