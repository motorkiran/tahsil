using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Domain.Common;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// Asks merchants of record for changes of the subscriptions they run (SUB-40), always in the same three steps: record
/// under the subscription's lock what is about to be asked, ask outside any transaction, then apply the snapshot the
/// provider answered with. A refusal leaves the subscription as it was, and nothing is asked twice on its own.
/// </summary>
public sealed class ManagedChanges(
    ITahsilDbContext context, IRequestContext request, ProviderAccess providers, ManagedSubscriptions subscriptions, TimeProvider time)
{
    /// <summary>How long the answer may take before the sync worker finds out what became of a change.</summary>
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    /// <summary>A change by the current caller, for <see cref="MakeAsync"/>'s plan to complete.</summary>
    public ProviderChange New(ProviderChangeKind kind)
    {
        var now = time.GetUtcNow();
        return new ProviderChange(kind, request.Caller.ToActor(), now, now + Lease);
    }

    /// <summary>Makes one change.</summary>
    /// <param name="subscriptionId">A managed subscription.</param>
    /// <param name="plan">Checks the subscription, loaded under its lock, and says what to ask, or why not.</param>
    /// <param name="ask">Asks the provider about its subscription.</param>
    /// <param name="cancellationToken">Cancels the change until the provider is asked.</param>
    public async Task<Result> MakeAsync(
        Guid subscriptionId,
        Func<Subscription, Task<Result<ProviderChange>>> plan,
        Func<ManagedCall, string, Task<ManagedResult<ManagedSubscription>>> ask,
        CancellationToken cancellationToken)
    {
        ProviderChange change;
        ManagedCall call;
        string reference;
        await using (var unit = await context.BeginTransactionAsync(cancellationToken))
        {
            if (await subscriptions.LockAsync(subscriptionId, cancellationToken) is not var (subscription, provider))
            {
                return SubscriptionErrors.NotFound;
            }

            var planned = await plan(subscription);
            if (planned.IsFailure)
            {
                return planned.Error;
            }

            change = planned.Value;
            reference = provider.Reference;
            var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == provider.ConnectionId, cancellationToken);
            if (providers.ManagedFor(connection) is not { } usable)
            {
                return SubscriptionErrors.ProviderUnavailable;
            }

            call = usable;
            if (provider.Begin(change) is { IsFailure: true } busy)
            {
                return busy;
            }

            if (provider.SyncAt is null || provider.SyncAt > change.LeaseUntil)
            {
                // Should this instance die before the answer, the sync worker finds out.
                provider.Schedule(change.LeaseUntil, change.StartedAt);
            }

            await context.SaveChangesAsync(cancellationToken);
            await unit.CommitAsync(cancellationToken);
        }

        context.DiscardChanges();
        var answer = await ask(call, reference);
        if (answer.IsOk)
        {
            await SettleAsync(subscriptionId, change, call, answer.Value);
            return Result.Success();
        }

        if (answer.Refusal == ManagedRefusal.Unknown)
        {
            // It may have happened (ADP-4): the subscription itself tells.
            var read = await call.Provider.GetSubscriptionAsync(call.Context, reference, CancellationToken.None);
            if (!read.IsOk)
            {
                return SubscriptionErrors.ChangeUnconfirmed;
            }

            var current = await context.Subscriptions.AsNoTracking().Include(row => row.Items).SingleAsync(row => row.Id == subscriptionId, CancellationToken.None);
            if (await subscriptions.ShowsAsync(current, change, read.Value, CancellationToken.None))
            {
                await SettleAsync(subscriptionId, change, call, read.Value);
                return Result.Success();
            }
        }

        await SettleAsync(subscriptionId, change, call, null);
        return ErrorOf(answer);
    }

    /// <summary>What a refusal means to whoever asked (SUB-40).</summary>
    public static Error ErrorOf<T>(ManagedResult<T> refused)
        where T : class => refused.Refusal switch
        {
            ManagedRefusal.PaymentDeclined => SubscriptionErrors.ChangePaymentFailed,
            ManagedRefusal.Locked => SubscriptionErrors.ProviderLocked,
            ManagedRefusal.Unavailable or ManagedRefusal.Unknown => SubscriptionErrors.ProviderUnavailable,
            _ => SubscriptionErrors.ProviderRefused(refused.Code, refused.Message),
        };

    /// <summary>Ends the change: with the snapshot that shows it, or without one when the provider refused.</summary>
    private async Task SettleAsync(Guid subscriptionId, ProviderChange change, ManagedCall call, ManagedSubscription? snapshot)
    {
        await using var unit = await context.BeginTransactionAsync(CancellationToken.None);
        if (await subscriptions.LockAsync(subscriptionId, CancellationToken.None) is { } pair)
        {
            // The provider's notification may have settled it already.
            var waits = pair.Provider.Change?.StartedAt == change.StartedAt;
            if (snapshot is not null)
            {
                await subscriptions.TakeAsync(pair, call.Connection.Key, snapshot, answers: waits, CancellationToken.None);
            }
            else if (waits)
            {
                pair.Provider.Settle(time.GetUtcNow());
            }

            subscriptions.PlanSync(pair, snapshot);
            await context.SaveChangesAsync(CancellationToken.None);
        }

        await unit.CommitAsync(CancellationToken.None);
        context.DiscardChanges();
    }
}
