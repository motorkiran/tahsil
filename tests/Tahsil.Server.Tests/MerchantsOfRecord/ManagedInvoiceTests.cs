using System.Net;
using Microsoft.EntityFrameworkCore;
using Tahsil.Contracts;
using Tahsil.Server.Tests.Checkout;
using PaymentStatus = Tahsil.Contracts.PaymentStatus;

namespace Tahsil.Server.Tests.MerchantsOfRecord;

/// <summary>Invoices that a merchant of record issues: Tahsil keeps them and sends, collects and changes none (INV-29 to INV-35).</summary>
public sealed class ManagedInvoiceTests(TahsilServerFixture server)
{
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "INV-33")]
    [Trait("Requirement", "INV-29")]
    public async Task WhatTheProviderIssued_CannotBeChangedOrCollectedHere()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        var invoices = await shop.InvoicesAsync(sale.Subscription);
        invoices.Select(invoice => (invoice.Status, invoice.IssuedBy)).ShouldBe([(InvoiceStatus.Paid, InvoiceIssuer.Provider), (InvoiceStatus.Open, InvoiceIssuer.Provider)]);

        foreach (var invoice in invoices)
        {
            var path = $"/api/v1/invoices/{invoice.Id}";
            var line = invoice.Lines[0].Id;
            var answers = new Dictionary<string, HttpResponseMessage>
            {
                ["finalize"] = await shop.Api.PostPathAsync($"{path}/finalize"),
                ["pay with a card"] = await shop.Api.PostJsonAsync($"{path}/pay", new PayInvoiceRequest { PaymentMethod = Guid.CreateVersion7() }),
                ["pay by transfer"] = await shop.Api.PostJsonAsync($"{path}/pay", new PayInvoiceRequest { OutOfBand = new OutOfBandPaymentRequest() }),
                ["send"] = await shop.Api.PostPathAsync($"{path}/send"),
                ["void"] = await shop.Api.PostPathAsync($"{path}/void"),
                ["write off"] = await shop.Api.PostPathAsync($"{path}/mark-uncollectible"),
                ["add a line"] = await shop.Api.PostJsonAsync($"{path}/lines", new AddInvoiceLinesRequest { Lines = [new InvoiceLineRequest { Price = "setup-fee-usd" }] }),
                ["remove a line"] = await shop.Api.DeleteAsync(new Uri($"{path}/lines/{line}", UriKind.Relative), CancellationToken),
                ["delete"] = await shop.Api.DeleteAsync(new Uri(path, UriKind.Relative), CancellationToken),
                ["another legal invoice"] = await shop.Api.PatchJsonAsync(path, new { legalInvoice = new LegalInvoiceData("E-1") }),
                ["other terms"] = await shop.Api.PatchJsonAsync(path, new { memo = "Pay us" }),
            };
            foreach (var (action, answer) in answers)
            {
                using (answer)
                {
                    (answer.StatusCode, await answer.ProblemCodeAsync()).ShouldBe((HttpStatusCode.Conflict, "invoice.issued_by_provider"), $"{action}: {invoice.Status}");
                }
            }

            using var noted = await shop.Api.PatchJsonAsync(path, new { metadata = new Dictionary<string, string> { ["project"] = "north" } });
            noted.StatusCode.ShouldBe(HttpStatusCode.OK, await noted.Content.ReadAsStringAsync(CancellationToken));
            (await noted.ReadAsync<InvoiceResponse>()).Metadata["project"].ShouldBe("north");
        }

        (await shop.InvoicesAsync(sale.Subscription)).Select(invoice => invoice.Status).ShouldBe([InvoiceStatus.Paid, InvoiceStatus.Open]);
        shop.Email.Sent.ShouldBeEmpty();
    }

    [Fact]
    [Trait("Requirement", "INV-33")]
    [Trait("Requirement", "CHK-38")]
    public async Task ItsAddress_LeadsToTheProvider_ToReadIt_OrToPayIt()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");
        await shop.AdvanceToAsync(FakeBillingClock.Start.AddMonths(1));
        shop.Provider.Declines = true;
        var renewal = shop.Provider.Renew(sale.Reference);
        await shop.DeliverAsync();
        var (paid, open) = ((await shop.InvoicesAsync(sale.Subscription))[0], (await shop.InvoicesAsync(sale.Subscription))[1]);
        var transaction = shop.Provider.Transactions(sale.Reference)[0].Id;

        using (var document = await shop.Browser.GetAsync(paid.HostedInvoiceUrl, CancellationToken))
        {
            (document.StatusCode, document.Headers.Location!.AbsoluteUri).ShouldBe((HttpStatusCode.Redirect, $"https://documents.seller.example/{transaction}.pdf"));
        }

        using (var payable = await shop.Browser.GetAsync(open.HostedInvoiceUrl, CancellationToken))
        {
            payable.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            payable.Headers.Location!.PathAndQuery.ShouldBe($"/pay/{shop.Connection}?_txn={renewal}");
        }

        // Nothing about the invoice is told while the provider is away, and the address works again afterwards.
        shop.Provider.Away = true;
        using (var away = await shop.Browser.GetAsync(paid.HostedInvoiceUrl, CancellationToken))
        {
            away.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        }

        shop.Provider.Away = false;
        shop.Provider.CancelThere(sale.Reference);
        await shop.DeliverAsync();
        using var voided = await shop.Browser.GetAsync(open.HostedInvoiceUrl, CancellationToken);
        voided.StatusCode.ShouldBe(HttpStatusCode.NotFound, "a void invoice has no document and nothing to pay");
    }

    [Fact]
    [Trait("Requirement", "INV-35")]
    public async Task PendingItems_ForSuchASubscription_AreRefused()
    {
        await using var shop = await ManagedShop.OpenAsync(server);
        var sale = await shop.SellAsync("team-monthly-usd");

        using var refused = await shop.Api.PostJsonAsync(
            "/api/v1/invoice-items", new CreateInvoiceItemRequest { Customer = sale.Customer, Subscription = sale.Subscription, Currency = "USD", Price = "setup-fee-usd" });
        (refused.StatusCode, await refused.ProblemCodeAsync()).ShouldBe((HttpStatusCode.BadRequest, "invoice.not_supported_by_provider"));

        // One that belongs to no subscription waits for an invoice of the merchant's own.
        using var kept = await shop.Api.PostJsonAsync("/api/v1/invoice-items", new CreateInvoiceItemRequest { Customer = sale.Customer, Currency = "USD", Price = "setup-fee-usd" });
        kept.StatusCode.ShouldBe(HttpStatusCode.Created, await kept.Content.ReadAsStringAsync(CancellationToken));
    }

    [Fact]
    [Trait("Requirement", "INV-34")]
    [Trait("Requirement", "INV-32")]
    public async Task TheMerchantsOwnInvoices_InThatCurrency_ArePaidByTransferOnly()
    {
        await using var shop = await ManagedShop.OpenAsync(server, new Dictionary<string, string?>
        {
            ["Tahsil:Invoices:BankTransfer:USD:AccountHolder"] = "Acme",
            ["Tahsil:Invoices:BankTransfer:USD:Iban"] = "GB33BUKB20201555555555",
        });
        var sale = await shop.SellAsync("team-monthly-usd");

        using var charged = await shop.Api.PostJsonAsync("/api/v1/invoices", Own(CollectionMethod.ChargeAutomatically));
        var refused = charged;
        if (charged.IsSuccessStatusCode)
        {
            refused = await shop.Api.PostPathAsync($"/api/v1/invoices/{(await charged.ReadAsync<InvoiceResponse>()).Id}/finalize");
        }

        (await refused.ProblemCodeAsync()).ShouldBe("payment.currency_not_routed");

        using var created = await shop.Api.PostJsonAsync("/api/v1/invoices", Own(CollectionMethod.SendInvoice));
        var draft = await created.ReadAsync<InvoiceResponse>();
        using var finalized = await shop.Api.PostPathAsync($"/api/v1/invoices/{draft.Id}/finalize");
        finalized.StatusCode.ShouldBe(HttpStatusCode.OK, await finalized.Content.ReadAsStringAsync(CancellationToken));
        var own = await finalized.ReadAsync<InvoiceResponse>();
        (own.IssuedBy, own.Number, own.Status).ShouldBe((InvoiceIssuer.Tahsil, "INV-2026-000001", InvoiceStatus.Open), "the provider's invoices took no number");

        using var opened = await shop.Browser.GetAsync(own.HostedInvoiceUrl, CancellationToken);
        var page = await CheckoutBrowser.ParseAsync(opened);
        opened.StatusCode.ShouldBe(HttpStatusCode.OK);
        page.QuerySelector("form").ShouldBeNull("no card can pay it");
        page.Body!.TextContent.ShouldContain("GB33");

        using var paid = await shop.Api.PostJsonAsync($"/api/v1/invoices/{own.Id}/pay", new PayInvoiceRequest { OutOfBand = new OutOfBandPaymentRequest() });
        paid.IsSuccessStatusCode.ShouldBeTrue(await paid.Content.ReadAsStringAsync(CancellationToken));
        (await shop.PaymentsAsync(own.Id)).Single().Status.ShouldBe(PaymentStatus.Succeeded);
        shop.Provider.Transactions().Count.ShouldBe(1);

        CreateInvoiceRequest Own(CollectionMethod method) => new()
        {
            Customer = sale.Customer,
            Currency = "USD",
            CollectionMethod = method,
            Lines = [new InvoiceLineRequest { Price = "setup-fee-usd" }],
        };
    }
}
