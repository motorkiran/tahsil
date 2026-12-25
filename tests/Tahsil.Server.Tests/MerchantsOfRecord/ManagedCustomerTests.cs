using System.Net;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Providers.Abstractions;
using Tahsil.Server.Tests.Kimlik;
using static Tahsil.Server.Tests.Subscriptions.SubscriptionScenarios;
using PaymentMethodStatus = Tahsil.Contracts.PaymentMethodStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>
/// The customers behind managed subscriptions: when they leave, everything of theirs ends, at the provider too (CUS-8,
/// CUS-21, SUB-48, KML-23); their new address is passed on (CUS-22); and those who share one never mix (DOM-24).
/// </summary>
public sealed class ManagedCustomerTests(TahsilServerFixture server)
{
    private static readonly DateTimeOffset Renewal = FakeBillingClock.Start.AddMonths(1);

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "SUB-48")]
    [Trait("Requirement", "CUS-21")]
    [Trait("Requirement", "ENG-27")]
    public async Task ADeletedCustomer_IsNotChargedAgain_EvenIfTheProviderWasAway()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        shop.Provider.Away = true;

        using (var deleted = await DeleteAsync(shop, sale.Customer))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync(CancellationToken));
            (await deleted.ReadAsync<CustomerResponse>()).Email.ShouldBeNull();
        }

        await shop.Host.RunWorkersUntilIdleAsync();
        var ended = await shop.SubscriptionAsync(sale.Subscription);
        (ended.Status, ended.CancellationReason).ShouldBe((SubscriptionStatus.Canceled, CancellationReason.CustomerDeleted), "it is over for Tahsil at once");
        shop.Provider.Subscription(sale.Reference).Status.ShouldBe(ManagedSubscriptionStatus.Active);
        for (var hours = 6; hours <= 48; hours += 6)
        {
            await shop.AdvanceToAsync(FakeBillingClock.Start.AddHours(hours));
        }

        (await shop.AttentionAsync()).ShouldBe(["provider_cancel_failed"], "someone has to know that the customer would be charged");

        shop.Provider.Away = false;
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(4));
        shop.Provider.Subscription(sale.Reference).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        await shop.DeliverAsync();
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(6));
        var asked = shop.Provider.Calls.Count;
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddDays(60));

        shop.Provider.Calls.Count.ShouldBe(asked, "it is over there too");
        (await shop.SubscriptionAsync(sale.Subscription)).CancellationReason.ShouldBe(CancellationReason.CustomerDeleted);
        (await shop.EventsAsync(sale.Subscription, "subscription.")).ShouldBe(["subscription.created", "subscription.canceled"], ignoreOrder: true);
        (await shop.EventsAsync(prefix: "refund.")).ShouldBeEmpty();
        shop.Email.Sent.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("change")]
    [InlineData("notification")]
    [Trait("Requirement", "SUB-48")]
    [Trait("Requirement", "ENG-27")]
    public async Task ACustomerDeletedWhileTheProviderIsHeard_IsEndedThereAtOnce(string heard)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(15));
        async Task DeleteItAsync()
        {
            using var deleted = await DeleteAsync(shop, sale.Customer);
            deleted.StatusCode.ShouldBe(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync(CancellationToken));
        }

        if (heard == "notification")
        {
            // It says that the subscription runs, which Tahsil just ended.
            shop.Provider.ChangeThere(sale.Reference, _ => { });
            var news = shop.Provider.TakeEvents().ShouldHaveSingleItem();
            await DeleteItAsync();
            using var told = await shop.NotifyAsync(news);
            told.StatusCode.ShouldBe(HttpStatusCode.OK);
        }
        else
        {
            shop.Provider.BeforeAnswering = DeleteItAsync;
            using var answered = heard == "sync"
                ? await shop.Api.PostPathAsync($"/api/v1/subscriptions/{sale.Subscription}/sync")
                : await shop.SendAsync(sale.Subscription, new { at = "period_end" }, "cancel");
            ((int)answered.StatusCode).ShouldBeLessThan(500);
        }

        await shop.Host.RunWorkersUntilIdleAsync();

        shop.Provider.Subscription(sale.Reference).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        (await shop.SubscriptionAsync(sale.Subscription)).CancellationReason.ShouldBe(CancellationReason.CustomerDeleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Requirement", "CUS-8")]
    [Trait("Requirement", "CUS-21")]
    public async Task EverythingOfADeletedCustomer_Ends_AndDebtIsForgivenOnlyOnRequest(bool voidOpenInvoices)
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();

        // The same customer pays a lira subscription with a saved card, and owes the first invoice of a third one.
        var card = await SaveCardAsync(shop.Api, sale.Customer, "4242424242424242");
        var own = await CreateAsync(shop.Api, new CreateSubscriptionRequest { Customer = sale.Customer, Items = [new() { Price = "team-monthly-try" }] });
        var owed = await SendingAsync(shop, sale.Customer);
        own.Status.ShouldBe(SubscriptionStatus.Active);

        using (var deleted = await DeleteAsync(shop, sale.Customer, voidOpenInvoices))
        {
            deleted.StatusCode.ShouldBe(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync(CancellationToken));
        }

        foreach (var id in new[] { sale.Subscription, own.Id, owed.Id })
        {
            var ended = await shop.SubscriptionAsync(id);
            (ended.Status, ended.CancellationReason).ShouldBe((SubscriptionStatus.Canceled, CancellationReason.CustomerDeleted));
        }

        (await shop.InvoicesAsync(own.Id)).ShouldHaveSingleItem().Status.ShouldBe(InvoiceStatus.Paid);
        (await shop.InvoicesAsync(owed.Id)).ShouldHaveSingleItem().Status.ShouldBe(voidOpenInvoices ? InvoiceStatus.Void : InvoiceStatus.Open);
        (await shop.InvoicesAsync(sale.Subscription))[^1].Status.ShouldBe(InvoiceStatus.Open, "the provider's invoices follow the provider");
        (await shop.QueryAsync(context => context.PaymentMethods.Where(row => row.Id == card).Select(row => row.Status.ToString()).SingleAsync(CancellationToken)))
            .ShouldBe(nameof(PaymentMethodStatus.Removed));

        // Nothing renews any more, here or there, and the provider then voids what it could not collect.
        shop.Provider.Declines = false;
        await shop.AdvanceToAsync(Renewal.AddMinutes(1));
        await shop.DeliverAsync();
        await shop.AdvanceToAsync(Renewal.AddMonths(2));
        (await shop.InvoicesAsync(own.Id)).Count.ShouldBe(1);
        (await shop.InvoicesAsync(sale.Subscription))[^1].Status.ShouldBe(InvoiceStatus.Void);
        shop.Provider.Transactions(sale.Reference).Count.ShouldBe(2);
    }

    [Fact]
    [Trait("Requirement", "CUS-22")]
    public async Task ANewAddress_IsPassedOn_UntilTheProviderTakesIt()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        await PatchAsync(shop, sale.Customer, new { phone = "+905321234567" });
        Updates(shop).ShouldBeEmpty("the provider writes to the email address");

        shop.Provider.Next(new Mishap.Refuses(ManagedRefusal.Unavailable));
        await PatchAsync(shop, sale.Customer, new { email = "ada@lovelace.example" });
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMinutes(10));
        Updates(shop).ShouldBe(["customer ctm_ada@example.com ada@lovelace.example", "customer ctm_ada@example.com ada@lovelace.example"]);
        (await shop.AttentionAsync()).ShouldBeEmpty();

        // Another of the provider's customers has the address: a person has to sort it out there.
        shop.Provider.Next(new Mishap.Refuses(ManagedRefusal.Conflict));
        await PatchAsync(shop, sale.Customer, new { email = "taken@example.com" });
        (await shop.AttentionAsync()).ShouldBe(["provider_customer_conflict"]);
    }

    [Fact]
    [Trait("Requirement", "DOM-24")]
    [Trait("Requirement", "CUS-22")]
    [Trait("Requirement", "PDL-24")]
    public async Task TwoCustomers_WithOneAddress_ShareTheProvidersCustomer_AndNothingElse()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var first = await shop.SellAsync("team-monthly-usd");
        var second = await shop.SellAsync("team-plus-monthly-usd");
        second.Customer.ShouldNotBe(first.Customer);
        var shared = await shop.QueryAsync(context => context.ProviderCustomers.Select(row => new { row.CustomerId, row.Reference, row.IsShared }).ToListAsync(CancellationToken));
        shared.Select(row => (row.Reference, row.IsShared)).ShouldBe([("ctm_ada@example.com", true), ("ctm_ada@example.com", true)]);

        // Whose address it is now, the provider cannot know.
        await PatchAsync(shop, first.Customer, new { email = "ada@lovelace.example" });
        Updates(shop).ShouldBeEmpty();
        (await shop.AttentionAsync()).ShouldBe(["provider_customer_conflict"]);

        // One leaves; the other goes on as before.
        using (await DeleteAsync(shop, first.Customer))
        {
        }

        await shop.DeliverAsync();
        await shop.AdvanceToAsync(Renewal);
        shop.Provider.Subscription(first.Reference).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
        shop.Provider.Renew(second.Reference);
        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(second.Subscription)).Status.ShouldBe(SubscriptionStatus.Active);
        (await shop.InvoicesAsync(second.Subscription)).Select(invoice => (invoice.CustomerId, invoice.Total)).ShouldBe([(second.Customer, 7_200), (second.Customer, 7_200)]);
    }

    [Fact]
    [Trait("Requirement", "KML-27")]
    [Trait("Requirement", "KML-23")]
    [Trait("Requirement", "SUB-43")]
    public async Task Kimlik_FollowsTheProvider_AndADowngradeOnlyFromTheNewPeriod()
    {
        KimlikStub? kimlik = null;
        await using var shop = await ManagedShop.OpenAsync(server, KimlikStub.Settings, services =>
        {
            kimlik = new KimlikStub(services.Select(service => service.ImplementationInstance).OfType<TimeProvider>().Last());
            kimlik.AddPlan("team");
            kimlik.AddPlan("pro");
            kimlik.Register(services);
        });
        using var stub = kimlik.ShouldNotBeNull();
        foreach (var plan in new[] { "team", "pro" })
        {
            using var linked = await shop.Api.PatchJsonAsync($"/api/v1/products/{plan}", new UpdateProductRequest { KimlikPlan = plan });
            linked.StatusCode.ShouldBe(HttpStatusCode.OK, await linked.Content.ReadAsStringAsync(CancellationToken));
        }

        var user = stub.AddUser();
        using var created = await shop.Api.PostJsonAsync("/api/v1/customers", new CreateCustomerRequest
        {
            Name = "Ada Lovelace",
            Email = "ada@example.com",
            Locale = "en",
            KimlikSubscriber = new KimlikSubscriber(KimlikSubscriberType.User, user),
        });
        var customer = (await created.ReadAsync<CustomerResponse>()).Id;
        var sale = await shop.SellToAsync("ada@example.com", customer, "pro-monthly-usd");
        var mirrored = stub.Subscriptions.ShouldHaveSingleItem();
        (mirrored.Plan, mirrored.Status, mirrored.TrialEndsAt).ShouldBe(("pro", "trialing", FakeBillingClock.Start.AddDays(15)));

        // The trial becomes a paid month, and a downgrade waits for its end.
        var paid = FakeBillingClock.Start.AddDays(14);
        await shop.AdvanceToAsync(paid);
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        await shop.ChangeAsync(sale.Subscription, new { items = new[] { new { price = "team-monthly-usd" } }, effective = "period_end" });
        await shop.DeliverAsync();
        (mirrored.Plan, mirrored.Status, mirrored.CurrentPeriodEnd).ShouldBe(("pro", "active", paid.AddMonths(1).AddDays(1)));

        // The new month is not paid at first: access lasts as long as the provider keeps trying.
        await shop.AdvanceToAsync(paid.AddMonths(1));
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).Status.ShouldBe(SubscriptionStatus.PastDue);
        var current = stub.Subscriptions.Single(subscription => subscription.IsInEffectAt(shop.Time.GetUtcNow()));
        (current.Plan, current.CurrentPeriodEnd).ShouldBe(("team", paid.AddMonths(2).AddDays(1)));

        // The person deletes their Kimlik account: it ends everywhere.
        stub.DeleteUser(user);
        using (var told = await shop.Api.SendAsync(KimlikStub.Webhook("user.deleted", "user", user, "user", null, shop.Time.GetUtcNow()), CancellationToken))
        {
            told.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        await shop.DeliverAsync();
        (await shop.SubscriptionAsync(sale.Subscription)).CancellationReason.ShouldBe(CancellationReason.KimlikSubscriberDeleted);
        shop.Provider.Subscription(sale.Reference).Status.ShouldBe(ManagedSubscriptionStatus.Canceled);
    }

    private static Task<HttpResponseMessage> DeleteAsync(ManagedShop shop, Guid customer, bool voidOpenInvoices = false) =>
        shop.Api.DeleteAsync(new Uri($"/api/v1/customers/{customer}{(voidOpenInvoices ? "?voidOpenInvoices=true" : string.Empty)}", UriKind.Relative), CancellationToken);

    private static async Task PatchAsync(ManagedShop shop, Guid customer, object change)
    {
        using var updated = await shop.Api.PatchJsonAsync($"/api/v1/customers/{customer}", change);
        updated.StatusCode.ShouldBe(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync(CancellationToken));
        await shop.Host.RunWorkersUntilIdleAsync();
    }

    private static List<string> Updates(ManagedShop shop) => [.. shop.Provider.Calls.Where(call => call.StartsWith("customer ", StringComparison.Ordinal))];

    private static Task<SubscriptionResponse> SendingAsync(ManagedShop shop, Guid customer) => CreateAsync(shop.Api, new CreateSubscriptionRequest
    {
        Customer = customer,
        Items = [new SubscriptionItemRequest { Price = "team-plus-monthly-usd" }],
        CollectionMethod = CollectionMethod.SendInvoice,
        DaysUntilDue = 30,
    });
}
