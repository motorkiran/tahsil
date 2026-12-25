using System.Net;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using static Tahsil.Server.Tests.Checkout.CheckoutBrowser;
using static Tahsil.Server.Tests.Subscriptions.SubscriptionScenarios;
using ConsentType = Tahsil.Domain.Customers.ConsentType;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>The customer portal with subscriptions that a merchant of record runs (PRT-13, PRT-14).</summary>
public sealed class ManagedPortalTests(TahsilServerFixture server)
{
    private static readonly DateTimeOffset Renewal = FakeBillingClock.Start.AddMonths(1);

    private static readonly Dictionary<string, string?> Settings = new()
    {
        ["Tahsil:Portal:Products:0:Product"] = "team",
        ["Tahsil:Portal:Features:withdrawal"] = "true",
        ["Tahsil:Portal:Features:promotion_codes"] = "true",
    };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "PRT-13")]
    [Trait("Requirement", "CHK-35")]
    public async Task BothKinds_AreShownSideBySide_EachWithItsOwnRules()
    {
        await using var shop = await ManagedShop.OpenAsync(server, Settings);
        var sale = await shop.SellAsync("team-monthly-usd");
        await SaveCardAsync(shop.Api, sale.Customer, "4242424242424242");
        var own = await CreateAsync(shop.Api, new CreateSubscriptionRequest { Customer = sale.Customer, Items = [new() { Price = "team-monthly-try" }] });
        var portal = await OpenAsync(shop, sale.Customer);

        var page = await PageAsync(shop, portal);

        var managed = page.QuerySelector($".subscription[data-id='{sale.Subscription}']")!;
        managed.QuerySelector(".seller")!.TextContent.ShouldContain("sold by Seller.example");
        managed.QuerySelector(".paid-with")!.TextContent.ShouldBe("Paid with Visa •••• 4242");
        managed.QuerySelector(".renewal")!.TextContent.ShouldBe("Renews on November 1, 2026 for $36.00, taxes included.");
        managed.QuerySelectorAll(".actions a").Select(link => link.ClassList[link.ClassList.Length - 1]).ShouldBe(["change-plan", "update-card", "cancel"]);
        var ordinary = page.QuerySelector($".subscription[data-id='{own.Id}']")!;
        ordinary.QuerySelector(".seller").ShouldBeNull();
        ordinary.QuerySelector(".update-card").ShouldBeNull();
        ordinary.QuerySelector(".renewal")!.TextContent.ShouldBe("Renews on November 1, 2026 for ₺300.00, taxes included.");
        page.QuerySelectorAll(".card-row").Length.ShouldBe(1, "the provider keeps the other card");

        // The provider's invoice shows its own number and leads to its own document.
        var rows = page.QuerySelectorAll(".invoice-row a").Cast<IHtmlAnchorElement>().ToDictionary(link => link.TextContent, link => link.GetAttribute("href")!, StringComparer.Ordinal);
        rows.Count.ShouldBe(2);
        using var document = await shop.Browser.GetAsync(new Uri(rows.Single(row => row.Key.StartsWith("74-", StringComparison.Ordinal)).Value), CancellationToken);
        document.Headers.Location!.Host.ShouldBe("documents.seller.example");

        // The page does without the amount when the provider does not answer.
        shop.Provider.Away = true;
        (await PageAsync(shop, portal)).QuerySelector($".subscription[data-id='{sale.Subscription}'] .renewal")!.TextContent.ShouldBe("Renews on November 1, 2026.");

        var details = await PageAsync(shop, $"{portal}/billing-details");
        details.QuerySelector("#seller-invoices")!.TextContent.ShouldContain("Seller.example");
    }

    [Fact]
    [Trait("Requirement", "PRT-13")]
    [Trait("Requirement", "PRT-6")]
    [Trait("Requirement", "SUB-44")]
    public async Task AnUpgrade_IsPreviewedByTheProvider_AndADeclineKeepsThePlan()
    {
        await using var shop = await ManagedShop.OpenAsync(server, Settings);
        var sale = await shop.SellAsync("team-monthly-usd");
        var plan = new Uri($"{await OpenAsync(shop, sale.Customer)}/subscriptions/{sale.Subscription}/change");
        var plus = (await GetAsync<PriceResponse>(shop.Api, "/api/v1/prices/team-plus-monthly-usd")).Id.ToString();

        var choices = await PageAsync(shop, plan.AbsoluteUri);
        choices.QuerySelector("#promotion-code").ShouldBeNull("Tahsil's codes do not apply");
        choices.QuerySelectorAll("#offers .offer").Length.ShouldBe(3, "other currencies are not offered");
        var preview = await ParseAsync(await PostHandlerAsync(shop.Browser, plan, "Preview", ("Price", plus), ("Quantity", "1")));
        (preview.QuerySelector("#effective")!.TextContent, preview.QuerySelector("#due-now")!.TextContent, preview.QuerySelector("#next-renewal")!.TextContent).ShouldBe(("Now", "$36.00", "$72.00"));
        preview.QuerySelector(".seller").ShouldNotBeNull();

        shop.Provider.Declines = true;
        using (var declined = await PostHandlerAsync(shop.Browser, plan, "Confirm", ("Price", plus), ("Quantity", "1")))
        {
            declined.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            var page = await ParseAsync(declined);
            page.QuerySelector("#portal-error")!.TextContent.ShouldContain("Your card was declined, so your plan stays as it is.");
            page.QuerySelector("#update-card").ShouldNotBeNull();
        }

        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-monthly-usd");
        shop.Provider.Declines = false;
        using (var confirmed = await PostHandlerAsync(shop.Browser, plan, "Confirm", ("Price", plus), ("Quantity", "1")))
        {
            confirmed.Headers.Location!.OriginalString.ShouldEndWith("?done=plan");
        }

        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).Items.Single().Price.Key.ShouldBe("team-plus-monthly-usd");
        (await shop.InvoicesAsync(sale.Subscription)).Select(invoice => invoice.Total).ShouldBe([3_600, 3_600]);
        var consent = await shop.QueryAsync(context => context.ConsentRecords.Where(record => record.Type == ConsentType.PlanChange).OrderBy(record => record.Id).Select(record => record.TextShown).ToListAsync(CancellationToken));
        consent.ShouldContain("Pay $36.00 and upgrade");

        // The way back waits for the renewal.
        var monthly = (await GetAsync<PriceResponse>(shop.Api, "/api/v1/prices/team-monthly-usd")).Id.ToString();
        using (await PostHandlerAsync(shop.Browser, plan, "Confirm", ("Price", monthly), ("Quantity", "1")))
        {
        }

        (await shop.SubscriptionAsync(sale.Subscription)).ScheduledChange!.EffectiveAt.ShouldBe(Renewal);
    }

    [Fact]
    [Trait("Requirement", "PRT-13")]
    [Trait("Requirement", "PRT-8")]
    public async Task ACancellation_IsOfferedAtThePeriodEnd_OrNowWhenNothingIsPaid()
    {
        await using var shop = await ManagedShop.OpenAsync(server, Settings);
        var sale = await shop.SellAsync("team-monthly-usd");
        var portal = await OpenAsync(shop, sale.Customer);
        var cancel = new Uri($"{portal}/subscriptions/{sale.Subscription}/cancel");

        var page = await PageAsync(shop, cancel.AbsoluteUri);
        page.QuerySelectorAll("#choices .choice").Select(choice => choice.TextContent.Trim()).ShouldBe(["At the end of the period (November 1, 2026)"], "refunds and withdrawals are the seller's");
        page.QuerySelector("#seller-refunds")!.TextContent.ShouldContain("Seller.example sold you this subscription and decides about refunds");
        using (var forged = await PostHandlerAsync(shop.Browser, cancel, string.Empty, ("Choice", "Withdrawal")))
        {
            forged.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        using (var canceled = await PostHandlerAsync(shop.Browser, cancel, string.Empty, ("Choice", "PeriodEnd"), ("Feedback", "TooExpensive")))
        {
            canceled.Headers.Location!.OriginalString.ShouldEndWith("?done=cancel_scheduled");
        }

        shop.Provider.Subscription(sale.Reference).CancelAt.ShouldBe(Renewal);
        using (var resumed = await PostHandlerAsync(shop.Browser, new Uri($"{portal}?done=overview"), "Resume", ("subscription", sale.Subscription.ToString())))
        {
            resumed.Headers.Location!.OriginalString.ShouldEndWith("?done=resumed");
        }

        shop.Provider.Subscription(sale.Reference).CancelAt.ShouldBeNull();

        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        cancel = new Uri($"{await OpenAsync(shop, sale.Customer)}/subscriptions/{sale.Subscription}/cancel");
        var overdue = await PageAsync(shop, cancel.AbsoluteUri);
        var choice = overdue.QuerySelector("#choices .choice").ShouldNotBeNull();
        using var ended = await PostHandlerAsync(shop.Browser, cancel, string.Empty, ("Choice", choice.GetAttribute("data-kind")!));
        ended.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Canceled);
    }

    [Fact]
    [Trait("Requirement", "PRT-14")]
    [Trait("Requirement", "SUB-49")]
    public async Task ANewCard_GoesIntoTheProvidersForm_AndMayPayWhatIsOverdue()
    {
        await using var shop = await ManagedShop.OpenAsync(server, Settings);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Declines = true;
        var renewal = shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        var portal = await OpenAsync(shop, sale.Customer);

        using var opened = await shop.Browser.GetAsync(new Uri($"{portal}/subscriptions/{sale.Subscription}/card"), CancellationToken);
        var form = (await ParseAsync(opened)).QuerySelector("#card-form").ShouldNotBeNull();
        form.GetAttribute("data-subscription").ShouldBe(sale.Reference);
        var policy = opened.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("https://buy.seller.example");
        policy.Split(';').Single(part => part.TrimStart().StartsWith("style-src", StringComparison.Ordinal)).ShouldContain("https://cdn.seller.example");

        // The new card pays what was overdue; the customer is back before any notification.
        shop.Provider.Declines = false;
        shop.Provider.Retry(renewal);
        shop.Provider.TakeEvents();
        using (var returned = await shop.Browser.GetAsync(new Uri(form.GetAttribute("data-return")!), CancellationToken))
        {
            returned.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            returned.Headers.Location!.OriginalString.ShouldEndWith("?done=card");
        }

        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.Active);
        (await shop.QueryAsync(context => context.PaymentMethods.CountAsync(CancellationToken))).ShouldBe(0, "Tahsil keeps no card");
        (await shop.QueryAsync(context => context.Payments.CountAsync(CancellationToken))).ShouldBe(2);

        shop.Provider.Away = true;
        using var away = await shop.Browser.GetAsync(new Uri($"{portal}/subscriptions/{sale.Subscription}/card"), CancellationToken);
        (away.StatusCode, (await ParseAsync(away)).QuerySelector("#portal-error") is not null).ShouldBe((HttpStatusCode.ServiceUnavailable, true));
    }

    [Fact]
    [Trait("Requirement", "PRT-13")]
    [Trait("Requirement", "DOM-24")]
    [Trait("Requirement", "PDL-24")]
    public async Task CustomersWhoShareTheProvidersCustomer_NeverSeeEachOther()
    {
        await using var shop = await ManagedShop.OpenAsync(server, Settings);
        var mine = await shop.SellAsync("team-monthly-usd");
        var theirs = await shop.SellAsync("team-plus-monthly-usd");
        var portal = await OpenAsync(shop, mine.Customer);

        var page = await PageAsync(shop, portal.AbsoluteUri);
        page.QuerySelectorAll(".subscription").Select(row => row.GetAttribute("data-id")).ShouldBe([mine.Subscription.ToString()]);
        page.QuerySelectorAll(".invoice-row").Length.ShouldBe(1);

        var asked = shop.Provider.Calls.Count;
        foreach (var path in new[] { "change", "cancel", "card", "card?handler=Return" })
        {
            using var refused = await shop.Browser.GetAsync(new Uri($"{portal}/subscriptions/{theirs.Subscription}/{path}"), CancellationToken);
            refused.StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }

        using (var forged = await PostHandlerAsync(shop.Browser, new Uri($"{portal}/subscriptions/{mine.Subscription}/cancel"), string.Empty, ("Choice", "PeriodEnd"), ("id", theirs.Subscription.ToString())))
        {
            forged.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        }

        shop.Provider.Subscription(theirs.Reference).CancelAt.ShouldBeNull();
        shop.Provider.Calls.Skip(asked).ShouldAllBe(call => !call.Contains(theirs.Reference, StringComparison.Ordinal));
    }

    private static async Task<Uri> OpenAsync(ManagedShop shop, Guid customer)
    {
        using var response = await shop.Api.PostJsonAsync("/api/v1/portal-sessions", new CreatePortalSessionRequest { Customer = customer, ReturnUrl = "https://app.example.com/billing", Locale = "en" });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync(CancellationToken));
        return (await response.ReadAsync<PortalSessionResponse>()).Url;
    }

    private static Task<IHtmlDocument> PageAsync(ManagedShop shop, Uri url) => PageAsync(shop, url.AbsoluteUri);

    private static async Task<IHtmlDocument> PageAsync(ManagedShop shop, string url)
    {
        using var response = await shop.Browser.GetAsync(new Uri(url), CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url);
        return await ParseAsync(response);
    }
}
