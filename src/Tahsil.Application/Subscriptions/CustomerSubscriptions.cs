using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Invoices;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Invoices;
using Tahsil.Domain.Subscriptions;

namespace Tahsil.Application.Subscriptions;

/// <summary>
/// Ends the subscriptions of a customer who is gone, deleted in Tahsil (CUS-8) or in Kimlik (KML-23): at once, without
/// a refund or a final invoice. One that a merchant of record runs is over in Tahsil whether or not the provider
/// answers; the sync worker cancels it there and keeps trying until it is confirmed (SUB-48).
/// </summary>
public sealed class CustomerSubscriptions(
    ITahsilDbContext context, IBillingLocks locks, InvoiceVoiding voiding, IAuditLog audit, BillingClock clock, TimeProvider time)
{
    public async Task EndAllAsync(Guid customerId, CancellationReason reason, CancellationToken cancellationToken)
    {
        await using var transaction = await context.BeginTransactionAsync(cancellationToken);
        var running = await context.Subscriptions.AsNoTracking()
            .Where(row => row.CustomerId == customerId && row.Status != SubscriptionStatus.Canceled && row.Status != SubscriptionStatus.IncompleteExpired)
            .OrderBy(row => row.Id)
            .Select(row => new { row.Id, FirstInvoice = row.Status == SubscriptionStatus.Incomplete ? row.LatestInvoiceId : null })
            .ToListAsync(cancellationToken);
        foreach (var row in running)
        {
            if (row.FirstInvoice is { } invoiceId)
            {
                await locks.LockInvoiceAsync(invoiceId, cancellationToken);
            }

            await locks.LockSubscriptionAsync(row.Id, cancellationToken);
            await EndAsync(await context.Subscriptions.Include(subscription => subscription.Items).SingleAsync(subscription => subscription.Id == row.Id, cancellationToken), reason, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task EndAsync(Subscription subscription, CancellationReason reason, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (subscription.Status == SubscriptionStatus.Incomplete && subscription.LatestInvoiceId is { } invoiceId
            && await context.FindInvoiceAsync(invoiceId, cancellationToken) is { Status: InvoiceStatus.Open } invoice)
        {
            // Nothing was delivered for the first invoice, as when it is not paid in time (SUB-8).
            _ = await voiding.VoidAsync(invoice, Actor.System, now, cancellationToken);
        }

        if (subscription.End(reason, now).IsFailure)
        {
            // It ended while its lock was waited for.
            return;
        }

        context.PendingInvoiceItems.RemoveRange(
            await context.PendingInvoiceItems.Where(item => item.SubscriptionId == subscription.Id && item.InvoiceId == null).ToListAsync(cancellationToken));
        var details = new Dictionary<string, object?> { ["reason"] = SubscriptionMapper.Wire(reason), ["endedAt"] = subscription.EndedAt };
        if (subscription.ManagedByConnectionId is { } connectionId)
        {
            details["managedBy"] = await context.ProviderConnections.Where(connection => connection.Id == connectionId).Select(connection => connection.Key).SingleAsync(cancellationToken);
            (await context.ProviderSubscriptions.SingleAsync(provider => provider.SubscriptionId == subscription.Id, cancellationToken)).Schedule(time.GetUtcNow(), time.GetUtcNow());
        }

        audit.Record(AuditActions.SubscriptionCanceled, AuditSubject.Of(AuditSubjects.Subscription, subscription.Id), details, customerId: subscription.CustomerId);
    }
}
