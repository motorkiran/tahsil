using Tahsil.Contracts;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>A year of renewals a merchant of record makes, told as the network allows (SUB-39, SUB-49).</summary>
public sealed class ManagedYearTests(TahsilServerFixture server)
{
    public enum Delivery
    {
        InOrder,
        Repeated,
        Reversed,
        AThirdIsLost,
        NoneArrives,
    }

    [Theory]
    [InlineData(Delivery.InOrder)]
    [InlineData(Delivery.Repeated)]
    [InlineData(Delivery.Reversed)]
    [InlineData(Delivery.AThirdIsLost)]
    [InlineData(Delivery.NoneArrives)]
    [Trait("Requirement", "SUB-39")]
    [Trait("Requirement", "SUB-49")]
    [Trait("Requirement", "INV-30")]
    [Trait("Requirement", "PAY-28")]
    [Trait("Requirement", "EVT-15")]
    [Trait("Requirement", "ENG-25")]
    [Trait("Requirement", "ADP-26")]
    public async Task AYear_EndsInTheSameState_HoweverItIsTold(Delivery delivery)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        for (var month = 1; month <= 12; month++)
        {
            var renewal = FakeBillingClock.Start.AddMonths(month);
            await shop.AdvanceToAsync(renewal);
            shop.Provider.Renew(sale.Reference);
            await TellAsync(shop, delivery, month);

            // Two hours after a period's end, what was not heard of is asked for (ENG-26).
            await shop.AdvanceToAsync(renewal.AddHours(3));
        }

        var invoices = (await shop.InvoicesAsync(sale.Subscription)).OrderBy(invoice => invoice.PeriodStart).ToList();
        invoices.Count.ShouldBe(13);
        invoices.ShouldAllBe(invoice => invoice.Status == InvoiceStatus.Paid && invoice.Total == 3_600 && invoice.IssuedBy == InvoiceIssuer.Provider);
        invoices.Select(invoice => invoice.PeriodStart).ShouldBe(Enumerable.Range(0, 13).Select(month => (DateTimeOffset?)FakeBillingClock.Start.AddMonths(month)));
        invoices.Select(invoice => invoice.Number).Distinct().Count().ShouldBe(13);
        foreach (var invoice in invoices)
        {
            (await shop.PaymentsAsync(invoice.Id)).ShouldHaveSingleItem().Amount.ShouldBe(3_600);
        }

        var subscription = await shop.SubscriptionAsync(sale.Subscription);
        (subscription.Status, subscription.CurrentPeriodStart, subscription.CurrentPeriodEnd).ShouldBe(
            (SubscriptionStatus.Active, FakeBillingClock.Start.AddMonths(12), FakeBillingClock.Start.AddMonths(13)));
        subscription.LatestInvoice!.Id.ShouldBe(invoices[^1].Id);
        (await shop.EventsAsync(sale.Subscription)).ShouldBe(["subscription.created", .. Enumerable.Repeat("subscription.renewed", 12)], ignoreOrder: true);
        (await shop.CountEventsAsync("invoice.")).ShouldBe(new Dictionary<string, int> { ["invoice.finalized"] = 13, ["invoice.paid"] = 13 }, ignoreOrder: true);
        (await shop.CountEventsAsync("payment.")).ShouldBe(new Dictionary<string, int> { ["payment.succeeded"] = 13 }, ignoreOrder: true);
        (await shop.AttentionAsync()).ShouldBeEmpty();
        shop.Email.Sent.ShouldBeEmpty();
    }

    /// <summary>Delivers what the month brought, as the network would have it.</summary>
    private static async Task TellAsync(ManagedShop shop, Delivery delivery, int month)
    {
        var events = shop.Provider.TakeEvents();
        switch (delivery)
        {
            case Delivery.InOrder:
                await shop.DeliverAsync(events);
                break;
            case Delivery.Repeated:
                await shop.DeliverAsync([.. events, .. events, .. events.Reverse()]);
                break;
            case Delivery.Reversed:
                await shop.DeliverAsync(events.Reverse());
                break;
            case Delivery.AThirdIsLost when events.Where((_, index) => (index + month) % 3 != 0).ToList() is { Count: > 0 } arriving:
                await shop.DeliverAsync(arriving);
                break;
        }
    }
}
