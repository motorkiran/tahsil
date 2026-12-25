using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Checkout;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.MerchantsOfRecord;
using Tahsil.Domain.Common;
using Tahsil.Domain.Portal;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.Portal;

/// <summary>What the portal shows of a subscription that a merchant of record sold and runs (PRT-13, PRT-14).</summary>
/// <param name="Seller">Who sells it; none while its provider is not installed.</param>
/// <param name="Plan">The names of its products.</param>
/// <param name="CardBrand">The brand of the card its last payment used, when the provider told.</param>
/// <param name="CardLast4">That card's last digits.</param>
public sealed record PortalManaged(SellerInfo? Seller, string Plan, string? CardBrand, string? CardLast4);

/// <summary>The provider's form for a new card, with its sources for the page's content security policy.</summary>
public sealed record PortalCardUpdate(Presentation Page, ContentSecuritySources ContentSecurity);

/// <summary>
/// The part of the portal that a merchant of record serves (PRT-14): it keeps the card, so a new one goes into its own
/// form. Tahsil writes no payment and saves no card.
/// </summary>
public sealed class PortalManagedSubscriptions(
    ITahsilDbContext context,
    IPageCaller caller,
    ProviderRegistry registry,
    ProviderAccess providers,
    ProviderSources sources,
    ManagedSync sync,
    IPublicUrls urls)
{
    /// <summary>The customer's running subscriptions that merchants of record sold, by ID.</summary>
    public async Task<IReadOnlyDictionary<Guid, PortalManaged>> OfCustomerAsync(Guid customerId, CancellationToken cancellationToken)
    {
        var found = await context.Subscriptions.AsNoTracking()
            .Where(row => row.CustomerId == customerId && row.ManagedByConnectionId != null && row.Status != SubscriptionStatus.Canceled)
            .OrderBy(row => row.CreatedAt).ThenBy(row => row.Id)
            .Select(row => new
            {
                row.Id,
                row.CheckoutSessionId,
                Provider = context.ProviderConnections.Where(connection => connection.Id == row.ManagedByConnectionId).Select(connection => connection.Provider).First(),
                Products = row.Items.OrderBy(item => item.Id)
                    .Select(item => context.Prices.Where(price => price.Id == item.PriceId).Select(price => context.Products.First(product => product.Id == price.ProductId).Name).First()).ToList(),
            })
            .ToListAsync(cancellationToken);
        var managed = new Dictionary<Guid, PortalManaged>();
        foreach (var row in found)
        {
            // The first payment of a trial has no invoice, only the checkout.
            var paidWith = await context.Payments.AsNoTracking()
                .Where(payment => payment.CustomerId == customerId && payment.Status == Domain.Payments.PaymentStatus.Succeeded
                    && ((payment.CheckoutSessionId != null && payment.CheckoutSessionId == row.CheckoutSessionId)
                        || context.Invoices.Any(invoice => invoice.Id == payment.InvoiceId && invoice.SubscriptionId == row.Id)))
                .OrderByDescending(payment => payment.SucceededAt).ThenByDescending(payment => payment.Id)
                .Select(payment => payment.ProviderData)
                .FirstOrDefaultAsync(cancellationToken);
            managed[row.Id] = new PortalManaged(
                registry.Find(row.Provider)?.Descriptor.Seller,
                string.Join(", ", row.Products),
                paidWith?.GetValueOrDefault(ProviderDataKeys.CardBrand),
                paidWith?.GetValueOrDefault(ProviderDataKeys.CardLast4));
        }

        return managed;
    }

    /// <summary>The provider's form for a new card, for a running subscription of the session's customer.</summary>
    public async Task<Result<PortalCardUpdate>> StartCardUpdateAsync(PortalSession session, string token, Guid subscriptionId, string locale, CancellationToken cancellationToken)
    {
        if (await FindAsync(session, subscriptionId, cancellationToken) is not var (connection, reference))
        {
            return SubscriptionErrors.NotFound;
        }

        if (providers.ManagedFor(connection) is not { } call)
        {
            return SubscriptionErrors.ProviderUnavailable;
        }

        var started = await call.Provider.StartCardUpdateAsync(
            call.Context, reference, urls.Build($"portal/{token}/subscriptions/{subscriptionId}/card?handler=Return"), locale, cancellationToken);
        return started.IsOk ? new PortalCardUpdate(started.Value, sources.Of(connection)) : ManagedChanges.ErrorOf(started);
    }

    /// <summary>
    /// The customer came back from the provider's form: the subscription is read at once, because the new card may also
    /// have paid what was overdue (SUB-49). The provider's notification tells the same if it cannot be read now.
    /// </summary>
    public async Task<bool> ReturnAsync(PortalSession session, Guid subscriptionId, CancellationToken cancellationToken)
    {
        if (await FindAsync(session, subscriptionId, cancellationToken) is null)
        {
            return false;
        }

        _ = await sync.SyncAsync(subscriptionId, cancellationToken);
        return true;
    }

    private async Task<(Domain.Payments.ProviderConnection Connection, string Reference)?> FindAsync(PortalSession session, Guid subscriptionId, CancellationToken cancellationToken)
    {
        caller.Use(new CustomerCaller(session.CustomerId, CustomerSessionKind.Portal, session.Id));
        var found = await context.ProviderSubscriptions.AsNoTracking()
            .Where(row => row.SubscriptionId == subscriptionId && context.Subscriptions.Any(subscription =>
                subscription.Id == subscriptionId && subscription.CustomerId == session.CustomerId && subscription.Status != SubscriptionStatus.Canceled))
            .Select(row => new { row.ConnectionId, row.Reference })
            .SingleOrDefaultAsync(cancellationToken);
        return found is null
            ? null
            : (await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == found.ConnectionId, cancellationToken), found.Reference);
    }
}
