using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Domain.Common;
using Tahsil.Domain.Invoices;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>The public page that a merchant of record's own links open (CHK-38).</summary>
public sealed record PaymentLinkView(SellerInfo Seller, Presentation Page, ContentSecuritySources ContentSecurity);

/// <summary>Where the pages of a merchant of record are: its invoices, and the page its payment links open.</summary>
public sealed class ProviderPages(ITahsilDbContext context, ProviderAccess providers, ProviderSources sources, IPublicUrls urls)
{
    /// <summary>
    /// Where the address of a provider's invoice leads (INV-33): a paid one to the provider's document, through a link
    /// asked for now because it lives shortly; an open one to the page where it can be paid.
    /// </summary>
    public async Task<Result<Uri>> AddressOfAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice is not { ConnectionId: { } connectionId, ProviderTransactionId: { } transaction, Status: InvoiceStatus.Open or InvoiceStatus.Paid })
        {
            return InvoiceErrors.NotFound;
        }

        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == connectionId, cancellationToken);
        if (providers.ManagedFor(connection) is not { } call)
        {
            return Unavailable;
        }

        if (invoice.Status == InvoiceStatus.Open)
        {
            return urls.Build($"pay/{connection.Id}?{call.Provider.PaymentLinkQuery(transaction)}");
        }

        var document = await call.Provider.GetInvoiceDocumentAsync(call.Context, transaction, cancellationToken);
        return document switch
        {
            { IsOk: true } => document.Value,
            { Refusal: ManagedRefusal.NotFound } => InvoiceErrors.NotFound,
            _ => Unavailable,
        };
    }

    /// <summary>The payment link page of a connection; none for connections that are not merchants of record.</summary>
    public async Task<PaymentLinkView?> PaymentLinkPageAsync(Guid connectionId, string locale, CancellationToken cancellationToken) =>
        await context.ProviderConnections.AsNoTracking().SingleOrDefaultAsync(row => row.Id == connectionId, cancellationToken) is { } connection
        && providers.ManagedFor(connection) is { } call
            ? new PaymentLinkView(call.Seller, call.Provider.PaymentLinkPage(call.Context, locale), sources.Of(connection))
            : null;

    private static readonly Error Unavailable = Error.Unavailable("invoice.provider_unavailable", "The payment provider that issued the invoice does not answer now; try again later.");
}
