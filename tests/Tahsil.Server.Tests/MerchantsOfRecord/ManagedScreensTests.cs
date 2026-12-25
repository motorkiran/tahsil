using Bunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tahsil.Admin.Components.Pages.Invoices;
using Tahsil.Admin.Components.Pages.Operations;
using Tahsil.Admin.Components.Pages.Payments;
using Tahsil.Admin.Components.Pages.Subscriptions;
using Tahsil.Admin.Security;
using Tahsil.Application.Dashboard;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Tests.Admin;
using ConnectionsPage = Tahsil.Admin.Components.Pages.Integrations.Connections;
using RefundStatus = Tahsil.Contracts.RefundStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>The admin panel for the sales of a merchant of record (ADM-7): the same actions, and who is in charge.</summary>
[Trait("Requirement", "ADM-7")]
public sealed class ManagedScreensTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => Xunit.TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "SUB-40")]
    [Trait("Requirement", "SUB-49")]
    public async Task ASubscription_ShowsWhoRunsIt_AndIsChangedThere()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellToACompanyAsync("team-monthly-usd");
        await using var admin = new AdminComponents(shop.Host);
        var page = admin.Render<SubscriptionDetail>(parameters => parameters.Add(detail => detail.Id, sale.Subscription));

        page.WaitForElement("#managed-by").TextContent.ShouldContain("Managed by Mor");
        page.Find("#provider-subscription").TextContent.ShouldContain(sale.Reference);
        page.Find("#last-sync").TextContent.ShouldStartWith("never");
        page.Find("#subscription-details").TextContent.ShouldContain("Kept by Mor");
        page.Press("#sync");
        admin.WaitForNotification("The subscription is up to date.");
        page.WaitForAssertion(() => page.Find("#last-sync").TextContent.ShouldNotStartWith("never"));

        // The preview is the provider's, with the tax of the customer's country.
        page.Press("#change-plan");
        admin.Fill("Quantity", "2");
        admin.Confirm("Preview");
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.Find("#preview-due").TextContent.ShouldBe("36.00 USD"));
        admin.Confirm("Change");
        admin.WaitForNotification("The plan was changed.");
        shop.Provider.Subscription(sale.Reference).Items.Single().Quantity.ShouldBe(2);

        // The answer to the cancellation is lost, and so is the one to the question about it.
        shop.Provider.Next(new Mishap.LosesTheRequest(), new Mishap.Refuses(ManagedRefusal.Unavailable));
        page.Press("#cancel-subscription");
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.Markup.ShouldNotContain("pending items"));
        admin.Confirm("Cancel the subscription");
        page.WaitForElement("#waiting-change").TextContent.ShouldContain("cancel_at_period_end");
        shop.Time.Advance(TimeSpan.FromMinutes(5));
        page.Press("#sync");
        page.WaitForAssertion(() => page.FindAll("#waiting-change").ShouldBeEmpty());

        await using var viewer = new AdminComponents(shop.Host, AdminRoles.Viewer);
        var watched = viewer.Render<SubscriptionDetail>(parameters => parameters.Add(detail => detail.Id, sale.Subscription));
        watched.WaitForElement("#managed-by");
        watched.FindAll("#sync, #change-plan, #cancel-subscription").ShouldBeEmpty();
    }

    [Fact]
    [Trait("Requirement", "INV-33")]
    [Trait("Requirement", "INV-36")]
    [Trait("Requirement", "PAY-31")]
    public async Task InvoicesAndPayments_NameTheSeller_AndWhatIsLeftOfThem()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        shop.Provider.RefundsWait = true;
        await using var admin = new AdminComponents(shop.Host);

        var invoice = admin.Render<InvoiceDetail>(parameters => parameters.Add(page => page.Id, sale.Invoice!.Value));
        invoice.WaitForElement("#issued-by-provider").TextContent.ShouldContain("do not issue a legal invoice");
        invoice.Find("h1").TextContent.ShouldStartWith("74-");
        invoice.FindAll("#finalize, #pay, #record-payment, #send, #void, #uncollectible, #add-line").ShouldBeEmpty();
        invoice.Find("#invoice-details").TextContent.ShouldContain("Provider's document");

        var payment = admin.Render<PaymentDetail>(parameters => parameters.Add(page => page.Id, sale.Payment));
        payment.WaitForElement("#sold-by").TextContent.ShouldBe("Mor");
        (payment.Find("#provider-fee").TextContent, payment.Find("#provider-earnings").TextContent).ShouldBe(("2.30 USD", "27.70 USD"));
        payment.Press("#refund");
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.Find("#refund-note").TextContent.ShouldContain("Mor sold this, makes the refund and approves it first"));
        admin.Fill("Amount", "6");
        admin.Confirm("Refund");
        admin.WaitForNotification("Mor has the refund and approves it first; Tahsil follows it.");
        payment.WaitForAssertion(() => payment.Find("#refunds").TextContent.ShouldContain("waits for Mor's approval"));
        (await shop.RefundsAsync(sale.Payment)).ShouldHaveSingleItem().Status.ShouldBe(RefundStatus.Processing);
    }

    [Fact]
    [Trait("Requirement", "PAY-33")]
    [Trait("Requirement", "CHK-38")]
    public async Task AConnection_ShowsItsPaymentLink_AndSaysWhatDisablingDoes()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        await using var admin = new AdminComponents(shop.Host);
        var page = admin.Render<ConnectionsPage>();

        page.WaitForElement(".payment-link-url code").TextContent.ShouldEndWith($"/pay/{shop.Connection}");
        page.FindAll(".payment-link-url").Count.ShouldBe(1, "the simulator has none");
        page.Press(() => page.FindAll("#connections tbody tr").Single(row => row.TextContent.Contains("mor-main", StringComparison.Ordinal)).QuerySelector("button.toggle")!);
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.Markup.ShouldContain("The subscriptions it runs go on"));
        admin.Confirm("Cancel");

        page.Press("#create-connection");
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.FindComponents<MudBlazor.MudSelectItem<string>>().ShouldNotBeEmpty());
        var provider = admin.Dialogs.FindComponents<MudBlazor.MudSelect<string>>().First(select => select.Instance.Label == "Provider");
        await provider.InvokeAsync(() => provider.Instance.ValueChanged.InvokeAsync(FakeMerchantOfRecord.ProviderKey));
        admin.Dialogs.WaitForAssertion(() => admin.Dialogs.Find("#connection-merchant-of-record").TextContent.ShouldContain("Mor is a merchant of record"));
    }

    [Fact]
    [Trait("Requirement", "DUN-14")]
    public async Task ItsSales_CountInTheFigures_ButNotAsRecovered_AndItsTroublesLeadToTheirSubject()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        var renewal = shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        shop.Provider.Declines = false;
        shop.Provider.Retry(renewal);
        shop.Provider.ChangeThere(sale.Reference, running => running.Status = ManagedSubscriptionStatus.Paused);
        await shop.DeliverAsync();
        await using var admin = new AdminComponents(shop.Host);

        var figures = await admin.Services.GetRequiredService<AdminOperations>().RunAsync<GetDashboardHandler, Domain.Common.Result<DashboardFigures>>(handler => handler.HandleAsync(CancellationToken));
        var dollars = figures.Value.Currencies.Single(row => row.Currency == "USD");
        (dollars.Mrr, dollars.Revenue, dollars.DunningStarted, dollars.RecoveryRate).ShouldBe((3_000, 3_600, 0, null), "the provider recovered it, not Tahsil");

        var attention = admin.Render<Attention>();
        attention.WaitForAssertion(() => attention.Find("#attention-items").TextContent.ShouldContain("subscription_paused_at_provider"));
        attention.FindAll("#attention-items a").Select(link => link.GetAttribute("href")).ShouldContain($"/admin/subscriptions/{sale.Subscription}");
        (await shop.QueryAsync(context => context.AttentionItems.CountAsync(CancellationToken))).ShouldBe(1);
    }
}
