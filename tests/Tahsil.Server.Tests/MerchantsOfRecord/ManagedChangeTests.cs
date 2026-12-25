using System.Net;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>Changes that take effect now, asked of the merchant of record that runs the subscription (SUB-40, SUB-42, SUB-44, SUB-46).</summary>
public sealed class ManagedChangeTests(TahsilServerFixture server)
{
    private static readonly object Upgrade = new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } } };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "SUB-42")]
    [Trait("Requirement", "SUB-40")]
    [Trait("Requirement", "EVT-15")]
    public async Task AnUpgrade_IsChargedByTheProvider_AndRecorded()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");

        var changed = await shop.ChangeAsync(sale.Subscription, Upgrade);

        (changed.Items.Single().Price.Key, changed.ManagedBy!.Reference).ShouldBe(("team-plus-monthly-usd", sale.Reference));
        shop.Provider.Calls.ShouldContain($"change {sale.Reference} AlwaysInvoice to team-plus-monthly-usd×1");
        await shop.DeliverAsync();

        var invoice = (await shop.InvoicesAsync(sale.Subscription)).Single(row => row.BillingReason == BillingReason.SubscriptionUpdate);
        (invoice.Total, invoice.Status).ShouldBe((3_600, InvoiceStatus.Paid));
        invoice.Lines.Select(line => (line.Type, line.Total)).ShouldBe([(InvoiceLineType.Proration, 7_200), (InvoiceLineType.Proration, -3_600)]);
        var update = await shop.QueryAsync(context => context.AuditEvents.SingleAsync(row => row.Action == "subscription.updated", CancellationToken));
        update.ActorType.ShouldBe(Domain.Common.ActorType.ApiKey, "whoever asked did it, although the provider told");
        update.Data.ShouldNotBeNull().ShouldContain("mor-main");
        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(ManagedRefusal.PaymentDeclined, HttpStatusCode.Conflict, "subscription.change_payment_failed")]
    [InlineData(ManagedRefusal.Locked, HttpStatusCode.Conflict, "subscription.provider_locked")]
    [InlineData(ManagedRefusal.InvalidState, HttpStatusCode.Conflict, "subscription.provider_refused")]
    [InlineData(ManagedRefusal.Unavailable, HttpStatusCode.ServiceUnavailable, "subscription.provider_unavailable")]
    [Trait("Requirement", "SUB-40")]
    [Trait("Requirement", "SUB-42")]
    public async Task ARefusal_LeavesEverythingAsItWas(ManagedRefusal refusal, HttpStatusCode status, string code)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        shop.Provider.Next(new Mishap.Refuses(refusal));

        using var refused = await shop.SendAsync(sale.Subscription, Upgrade);

        (refused.StatusCode, await refused.ProblemCodeAsync()).ShouldBe((status, code));
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-monthly-usd");
        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeFalse();
        (await shop.EventsAsync(sale.Subscription)).ShouldBe(["subscription.created"]);
        (await shop.ChangeAsync(sale.Subscription, Upgrade)).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd", "it can be asked again at once");
    }

    [Fact]
    [Trait("Requirement", "SUB-40")]
    [Trait("Requirement", "ADP-23")]
    public async Task ALostAnswer_IsFoundOut_ByReadingTheSubscription()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");

        shop.Provider.Next(new Mishap.LosesTheRequest());
        (await shop.RefusedAsync(sale.Subscription, Upgrade)).ShouldBe("subscription.provider_unavailable", "it never got there");
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-monthly-usd");

        shop.Provider.Next(new Mishap.LosesTheAnswer());
        (await shop.ChangeAsync(sale.Subscription, Upgrade)).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd", "it happened, although nobody said so");
        shop.Provider.Calls.Count(call => call.StartsWith("change", StringComparison.Ordinal)).ShouldBe(2, "nothing is sent twice on its own");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Requirement", "SUB-40")]
    [Trait("Requirement", "ENG-25")]
    [Trait("Requirement", "ENG-26")]
    public async Task AnUnconfirmedChange_IsSettledByTheWorker(bool happened)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        shop.Provider.Next(happened ? new Mishap.LosesTheAnswer() : new Mishap.LosesTheRequest(), new Mishap.LosesTheRequest());

        using (var unconfirmed = await shop.SendAsync(sale.Subscription, Upgrade))
        {
            (unconfirmed.StatusCode, await unconfirmed.ProblemCodeAsync()).ShouldBe((HttpStatusCode.ServiceUnavailable, "subscription.change_unconfirmed"));
        }

        (await shop.RefusedAsync(sale.Subscription, Upgrade)).ShouldBe("subscription.change_in_progress");
        (await shop.RefusedAsync(sale.Subscription, new { }, "cancel")).ShouldBe("subscription.change_in_progress");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(3));

        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeFalse();
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe(happened ? "team-plus-monthly-usd" : "team-monthly-usd");
        var updates = await shop.QueryAsync(context => context.AuditEvents.Where(row => row.Action == "subscription.updated").Select(row => row.ActorType).ToListAsync(CancellationToken));
        updates.ShouldBe(happened ? [Domain.Common.ActorType.ApiKey] : [], "the record says who asked, not who found out");
    }

    [Fact]
    [Trait("Requirement", "SUB-40")]
    public async Task ANotification_ThatOvertakesTheAnswer_IsTheSameChange()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        string? meanwhile = null;
        shop.Provider.BeforeAnswering = async () =>
        {
            meanwhile = await shop.RefusedAsync(sale.Subscription, new { trialEnd = "now" });
            await shop.DeliverAsync();
        };

        await shop.ChangeAsync(sale.Subscription, Upgrade);

        meanwhile.ShouldNotBeNull();
        var updates = await shop.QueryAsync(context => context.AuditEvents.Where(row => row.Action == "subscription.updated").Select(row => row.ActorType).ToListAsync(CancellationToken));
        updates.ShouldBe([Domain.Common.ActorType.ApiKey]);
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd");
        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeFalse();
    }

    [Fact]
    [Trait("Requirement", "SUB-39")]
    [Trait("Requirement", "SUB-40")]
    public async Task LateNewsOfAnEarlierState_SaysNothingAboutAChangeAskedForSince()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        var late = shop.Provider.Tell(new NotificationUpdate.SubscriptionChanged(shop.Provider.Subscription(sale.Reference)));
        await shop.ChangeAsync(sale.Subscription, Upgrade);

        // Back to where it was, but the request got lost and nobody can tell; the news still on its way looks like it worked.
        shop.Provider.Next(new Mishap.LosesTheRequest(), new Mishap.LosesTheRequest());
        (await shop.RefusedAsync(sale.Subscription, new { items = new[] { new { price = "team-monthly-usd", quantity = 1 } }, effective = "now" })).ShouldBe("subscription.change_unconfirmed");
        await shop.DeliverAsync(late);

        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeTrue();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(3));
        (await ChangeInProgressAsync(shop, sale.Subscription)).ShouldBeFalse();
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd");
    }

    [Fact]
    [Trait("Requirement", "SUB-40")]
    public async Task TwoChangesAtOnce_AreMadeOneAtATime()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        string? second = null;
        shop.Provider.BeforeAnswering = async () => second = await shop.RefusedAsync(sale.Subscription, new { at = "now" }, "cancel");

        await shop.ChangeAsync(sale.Subscription, Upgrade);

        second.ShouldBe("subscription.change_in_progress");
        shop.Provider.Calls.ShouldNotContain(call => call.StartsWith("cancel", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Requirement", "SUB-42")]
    [Trait("Requirement", "SUB-43")]
    public async Task AnotherInterval_StartsANewPeriod_AtOnceOnly()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        var yearly = new[] { new { price = "team-yearly-usd", quantity = 1 } };

        (await shop.RefusedAsync(sale.Subscription, new { items = yearly, effective = "period_end" })).ShouldBe("subscription.interval_change_requires_now");
        (await shop.RefusedAsync(sale.Subscription, new { items = yearly, prorationBehavior = "create_prorations" })).ShouldBe("subscription.not_supported_by_provider");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(10));
        var changed = await shop.ChangeAsync(sale.Subscription, new { items = yearly });

        (changed.CurrentPeriodStart, changed.CurrentPeriodEnd).ShouldBe((FakeBillingClock.Start.AddDays(10), FakeBillingClock.Start.AddDays(10).AddYears(1)));
        changed.Items.Single().Price.Key.ShouldBe("team-yearly-usd");
    }

    [Fact]
    [Trait("Requirement", "SUB-46")]
    [Trait("Requirement", "SUB-41")]
    [Trait("Requirement", "SUB-42")]
    public async Task WhatTheProviderCannotDo_IsRefused_WithoutAskingIt()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        var asked = shop.Provider.Calls.Count;

        foreach (var change in new object[]
        {
            new { coupon = "welcome" },
            new { promotionCode = "WELCOME10" },
            new { defaultPaymentMethod = Guid.NewGuid() },
            new { collectionMethod = "send_invoice" },
            new { daysUntilDue = 10 },
            new { items = new[] { new { price = "calls-monthly-usd" } } },
            new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } }, trialEnd = "now" },
            new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } }, effective = "period_end", effectiveAt = FakeBillingClock.Start.AddMonths(3) },
        })
        {
            (await shop.RefusedAsync(sale.Subscription, change)).ShouldBe("subscription.not_supported_by_provider", change.ToString());
        }

        (await shop.RefusedAsync(sale.Subscription, new { at = FakeBillingClock.Start.AddDays(3) }, "cancel")).ShouldBe("subscription.not_supported_by_provider");
        shop.Provider.Calls.Count.ShouldBe(asked);

        // What is Tahsil's own changes without it, and a stale version is refused before it is asked.
        (await shop.ChangeAsync(sale.Subscription, new { metadata = new { seats = "3" } })).Metadata["seats"].ShouldBe("3");
        using var stale = await shop.Api.PatchJsonAsync($"/api/v1/subscriptions/{sale.Subscription}", Upgrade, "\"1\"");
        stale.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        shop.Provider.Calls.Count.ShouldBe(asked);
    }

    [Fact]
    [Trait("Requirement", "SUB-42")]
    [Trait("Requirement", "SUB-41")]
    public async Task AnUnpaidSubscription_CanBeCanceled_ButNotChanged()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();

        (await shop.RefusedAsync(sale.Subscription, Upgrade)).ShouldBe("subscription.invalid_state");
        var canceled = await shop.ChangeAsync(sale.Subscription, new { at = "now", reason = "requested_by_customer" }, "cancel");
        await shop.DeliverAsync();

        (canceled.Status, canceled.CancellationReason).ShouldBe((SubscriptionStatus.Canceled, CancellationReason.RequestedByCustomer));
        (await shop.InvoicesAsync(sale.Subscription))[^1].Status.ShouldBe(InvoiceStatus.Void, "the provider gave it up");
    }

    [Fact]
    [Trait("Requirement", "SUB-44")]
    [Trait("Requirement", "SUB-34")]
    public async Task Previews_ComeFromTheProvider()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");

        using (var response = await shop.SendAsync(sale.Subscription, Upgrade, "preview"))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(CancellationToken));
            var preview = await response.ReadAsync<SubscriptionPreviewResponse>();
            (preview.Invoice!.Total, preview.Invoice.TaxTotal, preview.NextRenewal).ShouldBe((3_600, 600, new UpcomingRenewalResponse(FakeBillingClock.Start.AddMonths(1), 7_200)));
        }

        using (var response = await shop.SendAsync(sale.Subscription, new { items = new[] { new { price = "team-plus-monthly-usd", quantity = 1 } }, effective = "period_end" }, "preview"))
        {
            var preview = await response.ReadAsync<SubscriptionPreviewResponse>();
            (preview.Invoice, preview.NextRenewal).ShouldBe((null, new UpcomingRenewalResponse(FakeBillingClock.Start.AddMonths(1), 7_200)));
        }

        var upcoming = await Subscriptions.SubscriptionScenarios.GetAsync<InvoicePreviewResponse>(shop.Api, $"/api/v1/invoices/upcoming?subscription={sale.Subscription}");
        (upcoming.Total, upcoming.Lines.Single().Description).ShouldBe((3_600, "Team"));
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-monthly-usd", "nothing changed");

        shop.Provider.Away = true;
        (await shop.RefusedAsync(sale.Subscription, Upgrade, "preview")).ShouldBe("subscription.provider_unavailable");
    }

    [Fact]
    [Trait("Requirement", "SUB-37")]
    [Trait("Requirement", "INV-34")]
    public async Task InSuchACurrency_OnlyInvoicesAreSold_WithoutACheckout()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var customer = await Subscriptions.SubscriptionScenarios.CompanyAsync(shop.Api);
        var items = new[] { new SubscriptionItemRequest { Price = "team-monthly-usd", Quantity = 1 } };

        using var automatic = await shop.Api.PostJsonAsync("/api/v1/subscriptions", new CreateSubscriptionRequest { Customer = customer, Items = items });
        (await automatic.ProblemCodeAsync()).ShouldBe("subscription.checkout_required");

        var own = await Subscriptions.SubscriptionScenarios.CreateAsync(shop.Api, new CreateSubscriptionRequest
        {
            Customer = customer,
            Items = items,
            CollectionMethod = CollectionMethod.SendInvoice,
            DaysUntilDue = 30,
        });
        await shop.Host.RunWorkersUntilIdleAsync();
        var invoice = (await shop.InvoicesAsync(own.Id)).ShouldHaveSingleItem();
        (own.ManagedBy, invoice.IssuedBy, invoice.Status).ShouldBe((null, InvoiceIssuer.Tahsil, InvoiceStatus.Open));
        invoice.Number.ShouldNotBeNull();
        (await Subscriptions.SubscriptionScenarios.GetAsync<Page<SubscriptionResponse>>(shop.Api, "/api/v1/subscriptions")).Items.ShouldHaveSingleItem();
        shop.Provider.Calls.ShouldBeEmpty();
    }

    private static Task<bool> ChangeInProgressAsync(ManagedShop shop, Guid subscription) =>
        shop.QueryAsync(context => context.ProviderSubscriptions.AnyAsync(row => row.SubscriptionId == subscription && row.Change != null, CancellationToken));
}
