using System.Net;
using AngleSharp.Html.Dom;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Tests.Checkout;
using PaymentStatus = Tahsil.Domain.Payments.PaymentStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>Checkout sessions in a currency that a merchant of record sells in (CHK-34 to CHK-38).</summary>
public sealed class ManagedCheckoutTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "CHK-34")]
    [Trait("Requirement", "ADP-19")]
    public async Task What_TheProviderCannotSell_IsRefusedAtCreation()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        var refused = new (string Field, CreateCheckoutSessionRequest Request)[]
        {
            ("mode", new CreateCheckoutSessionRequest { Mode = CheckoutMode.Setup, Currency = "USD", SuccessUrl = "https://shop.example.com/done" }),
            ("items", ManagedShop.Request(["calls-monthly-usd"])),
            ("items", ManagedShop.Request(["setup-tiny-usd"])),
            ("subscription.paymentMethodCollection", ManagedShop.Request(["pro-monthly-usd"], request => request with
            {
                Subscription = new CheckoutSubscriptionData { PaymentMethodCollection = PaymentMethodCollectionMode.IfRequired },
            })),
        };
        foreach (var (field, request) in refused)
        {
            using var response = await shop.Api.PostJsonAsync("/api/v1/checkout-sessions", request);
            var body = await response.Content.ReadAsStringAsync(CancellationToken);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, body);
            body.ShouldContain("checkout.not_supported_by_connection");
            body.ShouldContain($"\"{field}\"");
        }

        var coupon = await CouponAsync(shop);
        foreach (var with in new Func<CreateCheckoutSessionRequest, CreateCheckoutSessionRequest>[]
        {
            request => request with { Coupon = coupon },
            request => request with { PromotionCode = "WELCOME10" },
        })
        {
            using var response = await shop.Api.PostJsonAsync("/api/v1/checkout-sessions", ManagedShop.Request(["team-monthly-usd"], with));
            (await response.ProblemCodeAsync()).ShouldBe("checkout.not_supported_by_connection");
        }

        // The same prices sell in lira, which the simulator serves; one call can serve several currencies.
        using var lira = await shop.Api.PostJsonAsync("/api/v1/checkout-sessions", ManagedShop.Request(["team-monthly-try"], request => request with { Coupon = coupon }));
        lira.StatusCode.ShouldBe(HttpStatusCode.Created, await lira.Content.ReadAsStringAsync(CancellationToken));
        using var codes = await shop.Api.PostJsonAsync("/api/v1/checkout-sessions", ManagedShop.Request(["team-monthly-usd"], request => request with { AllowPromotionCodes = true }));
        codes.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("en", "This order is sold by Seller.example, which processes the payment and issues your invoice.", "Continue to payment", "Estimated total due now")]
    [InlineData("tr", "Bu siparişin satıcısı Seller.example: ödemeyi o alır, faturanızı o düzenler.", "Ödemeye geç", "Şimdi ödenecek tahmini tutar")]
    [Trait("Requirement", "CHK-35")]
    public async Task ThePage_NamesTheSeller_AndAsksForLittle(string locale, string seller, string button, string total)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd", "setup-fee-usd"], request => request with { Locale = locale, AllowPromotionCodes = true });

        var page = await PageAsync(shop, session.Url!);

        page.QuerySelector(".seller")!.TextContent.ShouldContain(seller);
        page.QuerySelectorAll(".seller a").Select(link => link.GetAttribute("href")).ShouldBe(["https://seller.example/buyer-terms", "https://seller.example/privacy"]);
        page.QuerySelector("#summary tr.total th")!.TextContent.ShouldBe(total);
        page.QuerySelector("#total-due")!.TextContent.ShouldContain("40");
        page.QuerySelectorAll(".excluding-tax").Length.ShouldBe(2);
        page.QuerySelector("#renewal").ShouldNotBeNull("what it costs later is said before paying");
        page.QuerySelector("#checkout-form button[type=submit]")!.TextContent.Trim().ShouldBe(button);

        // The merchant is not the seller and stores no card: none of its contracts, consents or codes belong here.
        page.QuerySelectorAll(".document").Select(document => document.GetAttribute("data-key")).ShouldNotContain(key => key == "pre-information" || key == "distance-sales");
        foreach (var absent in new[] { "#promotion-code", "#immediate-start", "#card-storage", "#company", "#address", "#tax-total" })
        {
            page.QuerySelector(absent).ShouldBeNull(absent);
        }
    }

    [Fact]
    [Trait("Requirement", "CHK-35")]
    [Trait("Requirement", "SUB-45")]
    public async Task ThePage_SaysWhatIsIncluded_AndWhatATrialBecomes()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        var inclusive = await PageAsync(shop, (await shop.SessionAsync(["team-monthly-eur"])).Url!);
        inclusive.QuerySelector("#taxes")!.TextContent.ShouldBe("Prices include taxes.");
        inclusive.QuerySelector("#summary tr.total th")!.TextContent.ShouldBe("Total due now");
        inclusive.QuerySelectorAll(".excluding-tax").ShouldBeEmpty();

        var session = await shop.SessionAsync(["pro-monthly-usd"]);
        session.Subscription!.PaymentMethodCollection.ShouldBe(PaymentMethodCollectionMode.Always, "the provider needs a card for a trial");
        var trial = await PageAsync(shop, session.Url!);
        trial.QuerySelector("#taxes")!.TextContent.ShouldBe("Tax is added at payment, depending on your country.");
        trial.QuerySelector("#trial")!.TextContent.ShouldContain("October 15, 2026");
        trial.QuerySelector("#renewal")!.TextContent.ShouldContain("50");
        trial.QuerySelector("main")!.TextContent.ShouldNotContain("free", Case.Insensitive);
    }

    [Fact]
    [Trait("Requirement", "CHK-36")]
    [Trait("Requirement", "SUB-37")]
    [Trait("Requirement", "SUB-38")]
    [Trait("Requirement", "PAY-27")]
    [Trait("Requirement", "INV-29")]
    public async Task ASubscription_IsRecordedAsTheProviderSoldIt()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        var sale = await shop.SellAsync("team-monthly-usd", "setup-fee-usd");

        var subscription = await shop.SubscriptionAsync(sale.Subscription);
        subscription.Status.ShouldBe(SubscriptionStatus.Active);
        subscription.ManagedBy.ShouldBe(new ManagedByResponse("mor-main", "mor", sale.Reference));
        subscription.Items.ShouldHaveSingleItem().Price.Key.ShouldBe("team-monthly-usd");
        subscription.CurrentPeriodEnd.ShouldBe(FakeBillingClock.Start.AddMonths(1));
        (subscription.DefaultPaymentMethodId, subscription.CheckoutSessionId).ShouldBe((null, sale.Session));
        (await shop.QueryAsync(context => context.Subscriptions.Where(row => row.Id == sale.Subscription).Select(row => row.NextCycleAt).SingleAsync(CancellationToken))).ShouldBeNull("the provider renews it");

        // $30.00 and $10.00, with the 20% the provider added, although the session could only estimate it.
        var invoice = (await shop.InvoicesAsync(sale.Subscription)).ShouldHaveSingleItem();
        (invoice.IssuedBy, invoice.Status, invoice.BillingReason).ShouldBe((InvoiceIssuer.Provider, InvoiceStatus.Paid, BillingReason.SubscriptionCreate));
        (invoice.Subtotal, invoice.TaxTotal, invoice.Total, invoice.AmountPaid, invoice.AmountRemaining).ShouldBe((4_000, 800, 4_800, 4_800, 0));
        invoice.Lines.Select(line => (line.Type, line.Description, line.Total)).ShouldBe([(InvoiceLineType.Subscription, "Team", 3_600), (InvoiceLineType.OneTime, "Team", 1_200)]);
        subscription.LatestInvoice!.Id.ShouldBe(invoice.Id);
        var payment = (await shop.PaymentsAsync(invoice.Id)).ShouldHaveSingleItem();
        (payment.Id, payment.Amount, payment.Status).ShouldBe((sale.Payment, 4_800, Contracts.PaymentStatus.Succeeded));

        (await shop.EventsAsync(sale.Subscription)).ShouldBe(["subscription.created"]);
        (await shop.EventsAsync(invoice.Id)).ShouldBe(["invoice.finalized", "invoice.paid"], ignoreOrder: true);
        (await shop.QueryAsync(context => context.PaymentMethods.CountAsync(CancellationToken))).ShouldBe(0, "the provider keeps the card");
        shop.Email.Sent.ShouldBeEmpty("the provider confirms the order itself (NTF-16)");
        (await shop.AttentionAsync()).ShouldBeEmpty();
    }

    [Fact]
    [Trait("Requirement", "CHK-36")]
    public async Task OneTimeSales_AndTrials_CompleteToo()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        var once = await shop.SellAsync("setup-fee-usd");
        once.Subscription.ShouldBe(Guid.Empty);
        var invoice = await Subscriptions.SubscriptionScenarios.GetAsync<InvoiceResponse>(shop.Api, $"/api/v1/invoices/{once.Invoice}");
        (invoice.BillingReason, invoice.IssuedBy, invoice.Total, invoice.SubscriptionId).ShouldBe((BillingReason.Checkout, InvoiceIssuer.Provider, 1_200, null));

        var trial = await shop.SellToAsync("grace@example.com", null, "pro-monthly-usd");
        trial.Invoice.ShouldBeNull("nothing was charged");
        var subscription = await shop.SubscriptionAsync(trial.Subscription);
        (subscription.Status, subscription.TrialEnd, subscription.CurrentPeriodEnd).ShouldBe(
            (SubscriptionStatus.Trialing, FakeBillingClock.Start.AddDays(14), FakeBillingClock.Start.AddDays(14)));
        var payment = await shop.QueryAsync(context => context.Payments.SingleAsync(row => row.Id == trial.Payment, CancellationToken));
        (payment.Purpose, payment.Amount, payment.Status).ShouldBe((Domain.Payments.PaymentPurpose.Setup, 0, PaymentStatus.Succeeded));
    }

    [Fact]
    [Trait("Requirement", "CHK-36")]
    [Trait("Requirement", "ADP-25")]
    public async Task ThePending_Customer_Waits_UntilTheNotificationArrives()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd"]);
        var reference = await shop.OpenOverlayAsync(session);

        // The provider sends the customer back before it has collected.
        using var waiting = await shop.ReturnAsync(session.Url!, reference);
        waiting.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await shop.PaymentStatusAsync(reference)).ShouldBe(PaymentStatus.RequiresAction);

        shop.Provider.Pay(reference);
        using (var forged = await shop.NotifyAsync(shop.Provider.Outgoing.First(), signature: "forged"))
        {
            forged.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        (await shop.PaymentStatusAsync(reference)).ShouldBe(PaymentStatus.RequiresAction, "what cannot be verified changes nothing");
        await shop.DeliverAsync();
        (await shop.PaymentStatusAsync(reference)).ShouldBe(PaymentStatus.Succeeded);
        using var done = await shop.Browser.GetAsync(session.Url, CancellationToken);
        (await CheckoutBrowser.ParseAsync(done)).QuerySelector("#checkout-form").ShouldBeNull();
        (await shop.QueryAsync(context => context.Subscriptions.CountAsync(CancellationToken))).ShouldBe(1);
    }

    [Fact]
    [Trait("Requirement", "CHK-37")]
    public async Task AnExpiringSession_ClosesTheOverlay_UnlessItWasPaid()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var unpaid = await shop.SessionAsync(["team-monthly-usd"], request => request with { ExpiresIn = "PT30M" });
        var left = await shop.OpenOverlayAsync(unpaid);
        var paid = await shop.SessionAsync(["team-yearly-usd"], request => request with { ExpiresIn = "PT30M" });
        var bought = await shop.OpenOverlayAsync(paid, "grace@example.com");
        shop.Provider.Pay(bought);
        shop.Provider.TakeEvents().ShouldHaveSingleItem("this one is lost");

        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(31));

        (await StatusAsync(shop, unpaid.Id)).ShouldBe(Domain.Checkout.CheckoutStatus.Expired);
        (await shop.PaymentStatusAsync(left)).ShouldBe(PaymentStatus.Canceled);
        shop.Provider.Calls.Count(call => call.StartsWith("close", StringComparison.Ordinal)).ShouldBeGreaterThanOrEqualTo(1);
        (await StatusAsync(shop, paid.Id)).ShouldBe(Domain.Checkout.CheckoutStatus.Complete, "it was paid in time, and nobody had told");
        (await shop.PaymentStatusAsync(bought)).ShouldBe(PaymentStatus.Succeeded);
    }

    [Fact]
    [Trait("Requirement", "CHK-37")]
    public async Task ASecondTab_ClosesTheFirst_OrFindsItPaid()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd"]);
        var first = await shop.OpenOverlayAsync(session);

        var second = await shop.OpenOverlayAsync(session);

        second.ShouldNotBe(first);
        (await shop.PaymentStatusAsync(first)).ShouldBe(PaymentStatus.Canceled, "one sale is open at a time");
        shop.Provider.Pay(second);
        shop.Provider.TakeEvents();

        using var third = await CheckoutBrowser.SubmitAsync(shop.Browser, session.Url!, CheckoutBrowser.Form("ada@example.com", "Ada Lovelace", []));
        third.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        third.Headers.Location.ShouldBe(new Uri("https://shop.example.com/done"));
        (await shop.PaymentStatusAsync(second)).ShouldBe(PaymentStatus.Succeeded);
        shop.Provider.Transactions().Count.ShouldBe(2, "nobody pays twice");
    }

    [Fact]
    [Trait("Requirement", "CHK-37")]
    public async Task ASecondTab_ThatWasFaster_LeavesOnlyItsOwnSaleOpen()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd"]);
        var second = string.Empty;
        shop.Provider.BeforeStarting = async () => second = await shop.OpenOverlayAsync(session);

        // The first tab's sale is on its way to the provider when the second tab takes over, so nobody can close it yet.
        using var first = await CheckoutBrowser.SubmitAsync(shop.Browser, session.Url!, CheckoutBrowser.Form("ada@example.com", "Ada Lovelace", []));

        var page = await CheckoutBrowser.ParseAsync(first);
        page.QuerySelector("#overlay").ShouldBeNull();
        page.QuerySelector("#checkout-error").ShouldNotBeNull(page.Body!.TextContent).TextContent.ShouldNotBeNullOrWhiteSpace();
        shop.Provider.Transactions().Select(transaction => transaction.Status).ShouldBe([ManagedTransactionStatus.Open, ManagedTransactionStatus.Canceled], ignoreOrder: true);
        shop.Provider.Pay(second);
        await shop.DeliverAsync();
        (await StatusAsync(shop, session.Id)).ShouldBe(Domain.Checkout.CheckoutStatus.Complete);
        (await shop.QueryAsync(context => context.Payments.Select(row => row.Status).ToListAsync(CancellationToken))).ShouldBe([PaymentStatus.Failed, PaymentStatus.Succeeded], ignoreOrder: true);
    }

    [Fact]
    [Trait("Requirement", "DOM-24")]
    [Trait("Requirement", "PDL-5")]
    public async Task AMistypedAddress_IsForgotten_WhenItIsCorrectedBeforeBuying()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd"]);
        await shop.OpenOverlayAsync(session, "somebody.else@example.com");

        shop.Provider.Pay(await shop.OpenOverlayAsync(session, "ada@example.com"));
        await shop.DeliverAsync();

        var customer = await shop.QueryAsync(context => context.ProviderCustomers.SingleAsync(CancellationToken));
        customer.Reference.ShouldBe("ctm_ada@example.com", "the provider writes to the address of its customer");
        shop.Provider.Subscription(await shop.QueryAsync(context => context.ProviderSubscriptions.Select(row => row.Reference).SingleAsync(CancellationToken))).ProviderCustomer.ShouldBe("ctm_ada@example.com");

        // Once something was bought, the provider's customer is theirs, whatever the address.
        using (var moved = await shop.Api.PatchJsonAsync($"/api/v1/customers/{customer.CustomerId}", new { email = "ada@lovelace.example" }))
        {
            moved.StatusCode.ShouldBe(HttpStatusCode.OK, await moved.Content.ReadAsStringAsync(CancellationToken));
        }

        var again = await shop.SellToAsync("ada@lovelace.example", customer.CustomerId, "team-plus-monthly-usd");
        shop.Provider.Subscription(again.Reference).ProviderCustomer.ShouldBe("ctm_ada@example.com");
    }

    [Fact]
    [Trait("Requirement", "PAY-32")]
    [Trait("Requirement", "CUS-8")]
    public async Task ACustomerDeletedWhileTheyPay_GetsNothing_AndTheirMoneyBack()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("setup-fee-usd");
        var session = await shop.SessionAsync(["team-monthly-usd"], request => request with { Customer = sale.Customer, CustomerDetails = null });
        var reference = await shop.OpenOverlayAsync(session);
        using (var deleted = await shop.Api.DeleteAsync(new Uri($"/api/v1/customers/{sale.Customer}", UriKind.Relative), CancellationToken))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync(CancellationToken));
        }

        var subscription = shop.Provider.Pay(reference);
        await shop.DeliverAsync();

        (await shop.QueryAsync(context => context.Subscriptions.CountAsync(CancellationToken))).ShouldBe(0);
        shop.Provider.Subscription(subscription).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        shop.Provider.Refunds().ShouldHaveSingleItem().Amount.MinorUnits.ShouldBe(3_600);
        (await shop.AttentionAsync()).ShouldHaveSingleItem();
        using var back = await shop.ReturnAsync(session.Url!, reference);
        ((int)back.StatusCode).ShouldBeLessThan(500);
    }

    [Fact]
    [Trait("Requirement", "PAY-29")]
    [Trait("Requirement", "ENG-27")]
    public async Task ABasketChangedInTheBrowser_IsEndedAndGivenBack()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var plus = await PriceAsync(shop, "team-plus-monthly-usd");
        var session = await shop.SessionAsync(["team-plus-monthly-usd"]);
        var reference = await shop.OpenOverlayAsync(session);

        var subscription = shop.Provider.Pay(reference, (plus, 3));
        await shop.DeliverAsync();

        (await StatusAsync(shop, session.Id)).ShouldBe(Domain.Checkout.CheckoutStatus.Open);
        (await shop.QueryAsync(context => context.Subscriptions.CountAsync(CancellationToken))).ShouldBe(0, "nothing is delivered");
        shop.Provider.Subscription(subscription).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        shop.Provider.Refunds().ShouldHaveSingleItem().Amount.MinorUnits.ShouldBe(21_600);
        var payment = await shop.QueryAsync(context => context.Payments.SingleAsync(row => row.Reference == reference, CancellationToken));
        (payment.Status, payment.Amount, payment.AmountRefunded).ShouldBe((PaymentStatus.Succeeded, 21_600, 21_600));
        (await shop.AttentionAsync()).ShouldBe(["sale_changed"]);
        shop.Provider.Calls.ToList().FindIndex(call => call.StartsWith("cancel", StringComparison.Ordinal))
            .ShouldBeLessThan(shop.Provider.Calls.ToList().FindIndex(call => call.StartsWith("refund", StringComparison.Ordinal)), "the subscription ends before the money goes back");

        using var back = await shop.ReturnAsync(session.Url!, reference);
        back.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var page = await PageAsync(shop, new Uri(session.Url!, back.Headers.Location!));
        page.QuerySelector("#checkout-error")!.TextContent.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    [Trait("Requirement", "PAY-29")]
    public async Task AChangedOneTimeSale_IsGivenBackWithoutASubscription()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["setup-fee-usd"]);
        var reference = await shop.OpenOverlayAsync(session);

        shop.Provider.Pay(reference, (await PriceAsync(shop, "setup-fee-usd"), 2));
        await shop.DeliverAsync();

        shop.Provider.Refunds().ShouldHaveSingleItem().Amount.MinorUnits.ShouldBe(2_400);
        shop.Provider.Calls.ShouldNotContain(call => call.StartsWith("cancel", StringComparison.Ordinal));
        (await shop.QueryAsync(context => context.Invoices.CountAsync(CancellationToken))).ShouldBe(0);
    }

    [Fact]
    [Trait("Requirement", "PAY-32")]
    public async Task ALateSuccess_WithASubscription_EndsItFirst_AndRetriesUntilItCan()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var session = await shop.SessionAsync(["team-monthly-usd"]);
        var first = await shop.OpenOverlayAsync(session);
        var twice = shop.Provider.Pay(first);
        shop.Provider.TakeEvents();

        // The provider cannot tell about the first payment when another tab starts a second, which completes the session.
        shop.Provider.SilentAbout = first;
        var second = await shop.OpenOverlayAsync(session);
        shop.Provider.Pay(second);
        await shop.DeliverAsync();
        (await StatusAsync(shop, session.Id)).ShouldBe(Domain.Checkout.CheckoutStatus.Complete);

        shop.Provider.SilentAbout = null;
        shop.Provider.Next(new Mishap.Refuses(ManagedRefusal.Unavailable));
        await shop.DeliverAsync(shop.Provider.Tell(new NotificationUpdate.CheckPayment(first)));
        (await shop.PaymentStatusAsync(first)).ShouldBe(PaymentStatus.Succeeded);
        shop.Provider.Away = true;
        for (var hour = 1; hour <= 25; hour++)
        {
            await shop.AdvanceToAsync(FakeBillingClock.Start.AddHours(hour));
        }

        shop.Provider.Refunds().ShouldBeEmpty("the money goes back only once nothing is charged again");
        (await shop.AttentionAsync()).ShouldContain("provider_cancel_failed");

        shop.Provider.Away = false;
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddHours(27));

        shop.Provider.Subscription(twice).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        shop.Provider.Refunds().ShouldHaveSingleItem().SubscriptionId.ShouldBe(twice);
        (await shop.QueryAsync(context => context.Payments.Where(row => row.Reference == first).Select(row => row.AmountRefunded).SingleAsync(CancellationToken))).ShouldBe(3_600);
        (await shop.QueryAsync(context => context.Subscriptions.SingleAsync(CancellationToken))).Status.ShouldBe(Domain.Subscriptions.SubscriptionStatus.Active, "the other one goes on");
    }

    [Fact]
    [Trait("Requirement", "CHK-38")]
    [Trait("Requirement", "ADP-24")]
    public async Task ThePaymentLinkPage_IsPublic_AndKnowsNobody()
    {
        await using var shop = await ManagedShop.OpenAsync(server);

        using var response = await shop.Browser.GetAsync(new Uri($"/pay/{shop.Connection}?_txn=txn_1", UriKind.Relative), CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("https://cdn.seller.example");
        policy.ShouldContain("https://buy.seller.example");
        var page = await CheckoutBrowser.ParseAsync(response);
        page.QuerySelector("#link").ShouldNotBeNull();
        page.QuerySelector(".seller")!.TextContent.ShouldContain(FakeMerchantOfRecord.SellerName);
        page.QuerySelector("main")!.TextContent.ShouldNotContain("txn_1");

        var simulator = await shop.QueryAsync(context => context.ProviderConnections.Where(row => row.Provider == "simulator").Select(row => row.Id).FirstAsync(CancellationToken));
        using var ordinary = await shop.Browser.GetAsync(new Uri($"/pay/{simulator}", UriKind.Relative), CancellationToken);
        ordinary.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var unknown = await shop.Browser.GetAsync(new Uri($"/pay/{Guid.NewGuid()}", UriKind.Relative), CancellationToken);
        unknown.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var connection = await Subscriptions.SubscriptionScenarios.GetAsync<ConnectionResponse>(shop.Api, $"/api/v1/provider-connections/{shop.Connection}");
        connection.PaymentLinkUrl!.AbsolutePath.ShouldBe($"/pay/{shop.Connection}");
        (await Subscriptions.SubscriptionScenarios.GetAsync<ConnectionResponse>(shop.Api, $"/api/v1/provider-connections/{simulator}")).PaymentLinkUrl.ShouldBeNull();
    }

    private static Task<Domain.Checkout.CheckoutStatus> StatusAsync(ManagedShop shop, Guid session) =>
        shop.QueryAsync(context => context.CheckoutSessions.Where(row => row.Id == session).Select(row => row.Status).SingleAsync(CancellationToken));

    private static Task<Guid> PriceAsync(ManagedShop shop, string key) =>
        shop.QueryAsync(context => context.Prices.Where(price => price.Key == key).Select(price => price.Id).SingleAsync(CancellationToken));

    private static async Task<IHtmlDocument> PageAsync(ManagedShop shop, Uri url)
    {
        using var response = await shop.Browser.GetAsync(url, CancellationToken);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await CheckoutBrowser.ParseAsync(response);
    }

    private static async Task<string> CouponAsync(ManagedShop shop)
    {
        using var created = await shop.Api.PostJsonAsync("/api/v1/coupons", new CreateCouponRequest { Key = "welcome", Name = "Welcome", PercentOff = 10, Duration = CouponDuration.Once });
        var coupon = await created.ReadAsync<CouponResponse>();
        using var code = await shop.Api.PostJsonAsync("/api/v1/promotion-codes", new CreatePromotionCodeRequest { Coupon = coupon.Id.ToString(), Code = "WELCOME10" });
        code.StatusCode.ShouldBe(HttpStatusCode.Created, await code.Content.ReadAsStringAsync(CancellationToken));
        return coupon.Id.ToString();
    }
}
