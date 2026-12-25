using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Payments;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Payments;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// Asks the provider about a managed subscription (SUB-49, ENG-25), since notifications can be lost: its transactions,
/// its refunds and the subscription itself, applied like notifications, each in its own transaction. It also finds out
/// what became of a change without an answer (SUB-40), and ends at the provider what ended in Tahsil (SUB-48).
/// </summary>
public sealed class ManagedSync(
    ITahsilDbContext context,
    ProviderAccess providers,
    ManagedSubscriptions subscriptions,
    ManagedInvoices invoices,
    ManagedRefunds refunds,
    Attention attention,
    BillingClock clock,
    TimeProvider time)
{
    /// <summary>What was asked about before is asked again, for clocks that differ and news that crossed.</summary>
    private static readonly TimeSpan Overlap = TimeSpan.FromHours(1);

    /// <summary>How long a cancellation may fail before an operator is told that the customer is still charged.</summary>
    private static readonly TimeSpan CancelAttentionAfter = TimeSpan.FromDays(1);

    public async Task<Result> SyncAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        if (await context.ProviderSubscriptions.AsNoTracking().SingleOrDefaultAsync(row => row.SubscriptionId == subscriptionId, cancellationToken) is not { } known)
        {
            return SubscriptionErrors.NotFound;
        }

        var before = await context.Subscriptions.AsNoTracking().SingleAsync(row => row.Id == subscriptionId, cancellationToken);
        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == known.ConnectionId, cancellationToken);
        if (providers.ManagedFor(connection) is not { } call)
        {
            await WatchAsync(before, known, connection, cancellationToken);
            return SubscriptionErrors.ProviderUnavailable;
        }

        // The history first: an unpaid renewal is then known when the subscription turns past due.
        var history = await call.Provider.GetHistoryAsync(call.Context, known.Reference, (known.LastSyncedAt ?? known.CreatedAt - TimeSpan.FromDays(1)) - Overlap, cancellationToken);
        if (!history.IsOk)
        {
            await WatchAsync(before, known, connection, cancellationToken);
            return ManagedChanges.ErrorOf(history);
        }

        var current = await call.Provider.GetSubscriptionAsync(call.Context, known.Reference, cancellationToken);
        if (!current.IsOk)
        {
            await WatchAsync(before, known, connection, cancellationToken);
            return ManagedChanges.ErrorOf(current);
        }

        var ended = false;
        if (before.IsTerminal && current.Value.Status != ManagedSubscriptionStatus.Canceled)
        {
            // Tahsil ended it on its own, such as with its customer; the provider would go on charging.
            current = await call.Provider.CancelAsync(call.Context, known.Reference, atPeriodEnd: false, CancellationToken.None);
            if (!current.IsOk)
            {
                await WatchAsync(before, known, connection, cancellationToken);
                return ManagedChanges.ErrorOf(current);
            }

            ended = true;
        }

        foreach (var transaction in history.Value.Transactions)
        {
            await invoices.ApplyAsync(connection, transaction, cancellationToken);
            context.DiscardChanges();
        }

        foreach (var refund in history.Value.Refunds)
        {
            await refunds.ApplyAsync(connection, refund, cancellationToken);
            context.DiscardChanges();
        }

        var after = await FinishAsync(subscriptionId, connection, current.Value, stop: before.IsTerminal && !ended, cancellationToken);
        await WatchAsync(after, null, connection, cancellationToken);
        return Result.Success();
    }

    private async Task<Subscription> FinishAsync(Guid subscriptionId, ProviderConnection connection, ManagedSubscription snapshot, bool stop, CancellationToken cancellationToken)
    {
        await using var unit = await context.BeginTransactionAsync(cancellationToken);
        var pair = await subscriptions.LockAsync(subscriptionId, cancellationToken) ?? throw new InvalidOperationException($"The subscription {subscriptionId} is not managed.");
        await subscriptions.TakeAsync(pair, connection.Key, snapshot, answers: false, cancellationToken);
        var now = time.GetUtcNow();
        if (pair.Provider.Change is { } change && change.LeaseUntil <= now)
        {
            // The provider does not show it, so it was never made (SUB-40).
            pair.Provider.Settle(now);
        }

        pair.Provider.Synced(now);
        if (stop)
        {
            pair.Provider.Schedule(null, now);
        }
        else
        {
            subscriptions.PlanSync(pair, snapshot);
        }

        await context.SaveChangesAsync(cancellationToken);
        await unit.CommitAsync(cancellationToken);
        context.DiscardChanges();
        return pair.Subscription;
    }

    /// <summary>
    /// Tells an operator when a renewal has not been heard of for days (ENG-26), or when a subscription that ended in
    /// Tahsil still runs at the provider after a day of trying (SUB-48); <paramref name="unreached"/> says that this
    /// attempt failed too.
    /// </summary>
    private async Task WatchAsync(Subscription subscription, ProviderSubscription? unreached, ProviderConnection connection, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var endedHere = subscription is { IsTerminal: true, CancellationReason: CancellationReason.CustomerDeleted or CancellationReason.KimlikSubscriberDeleted };
        AttentionKind? kind = subscription.IsTerminal
            ? endedHere && unreached is not null && !(unreached.LastSyncedAt > subscription.EndedAt) && subscription.EndedAt + CancelAttentionAfter < now ? AttentionKind.ProviderCancelFailed : null
            : subscription.Status != SubscriptionStatus.PastDue && subscription.CurrentPeriodEnd + ManagedSchedule.OverdueAfter < now ? AttentionKind.ProviderSyncOverdue : null;
        if (kind is not { } raised)
        {
            return;
        }

        await attention.RaiseAsync(raised, AuditSubjects.Subscription, subscription.Id, subscription.CustomerId, new Dictionary<string, string>
        {
            ["connection"] = connection.Key,
            ["currentPeriodEnd"] = subscription.CurrentPeriodEnd.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        }, clock.GetUtcNow(), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        context.DiscardChanges();
    }
}
