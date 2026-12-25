using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tahsil.Application.Common;
using Tahsil.Application.Invoices;
using Tahsil.Application.Notifications;
using Tahsil.Application.Payments;
using Tahsil.Application.Subscriptions;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Catalog;
using Tahsil.Domain.Checkout;
using Tahsil.Domain.Common;
using Tahsil.Domain.Invoices;
using Tahsil.Domain.Money;
using Tahsil.Domain.Payments;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>A managed subscription with what Tahsil keeps about it at the provider, loaded under the subscription's lock.</summary>
public sealed record ManagedPair(Subscription Subscription, ProviderSubscription Provider);

/// <summary>
/// Follows the subscriptions merchants of record run (SUB-37 to SUB-39): whichever path brings a snapshot (the answer to
/// a change, a notification, a sync), it is compared with Tahsil's record under the subscription's lock, and the
/// difference becomes the same events other subscriptions have (EVT-15). An older or repeated snapshot changes nothing.
/// </summary>
public sealed partial class ManagedSubscriptions(
    ITahsilDbContext context,
    IBillingLocks locks,
    SubscriptionLines lines,
    IAuditLog audit,
    IOutbox outbox,
    Attention attention,
    IOptions<BillingOptions> billing,
    BillingClock clock,
    TimeProvider time,
    ILogger<ManagedSubscriptions> logger)
{
    /// <summary>The Tahsil subscription that follows a provider's, if Tahsil sold it (PAY-24).</summary>
    public async Task<Guid?> FindAsync(Guid connectionId, string reference, CancellationToken cancellationToken) =>
        await context.ProviderSubscriptions.AsNoTracking()
            .Where(row => row.ConnectionId == connectionId && row.Reference == reference)
            .Select(row => (Guid?)row.SubscriptionId)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>Locks a managed subscription in the caller's transaction and loads it; none when Tahsil runs it or does not know it.</summary>
    public async Task<ManagedPair?> LockAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        await locks.LockSubscriptionAsync(subscriptionId, cancellationToken);
        return await context.Subscriptions.Include(row => row.Items).SingleOrDefaultAsync(row => row.Id == subscriptionId, cancellationToken) is { IsManaged: true } subscription
            ? new ManagedPair(subscription, await context.ProviderSubscriptions.SingleAsync(row => row.SubscriptionId == subscriptionId, cancellationToken))
            : null;
    }

    /// <summary>
    /// The subscription a checkout started (CHK-36), as the provider's snapshot says it is, with its
    /// <c>subscription.created</c>. Runs in the transaction that completes the session.
    /// </summary>
    public async Task<Subscription> CreateAsync(
        CheckoutSession session, Guid customerId, ProviderConnection connection, ManagedSubscription snapshot, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var terms = session.Subscription ?? throw new InvalidOperationException("A subscription session describes its subscription.");
        var items = await lines.PricedAsync(session.Items.Select(item => (item.PriceId, item.Quantity)), cancellationToken);
        var recurring = items.Where(item => item.Price.Type == PriceType.Recurring).ToList();
        var subscription = Subscription.CreateManaged(
            customerId, recurring, connection.Id, StateOf(snapshot, items: null), session.Id, terms.Metadata, billing.Value.Zone, now);
        var provider = ProviderSubscription.Create(subscription.Id, connection.Id, snapshot.Id, snapshot.VersionAt, time.GetUtcNow());
        provider.Schedule(ManagedSchedule.Next(subscription, provider, time.GetUtcNow()), time.GetUtcNow());
        context.Subscriptions.Add(subscription);
        context.ProviderSubscriptions.Add(provider);
        audit.Record(AuditActions.SubscriptionCreated, AuditSubject.Of(AuditSubjects.Subscription, subscription.Id), new Dictionary<string, object?>
        {
            ["status"] = SubscriptionMapper.Wire(subscription.Status),
            ["items"] = subscription.Items.Select(item => new Dictionary<string, object?> { ["price"] = item.PriceId, ["quantity"] = item.Quantity }).ToList(),
            ["currentPeriodEnd"] = subscription.CurrentPeriodEnd,
            ["trialEnd"] = subscription.TrialEnd,
            ["checkoutSessionId"] = session.Id,
            ["managedBy"] = connection.Key,
        }, customerId: customerId);
        return subscription;
    }

    /// <summary>Applies a snapshot a notification brought; returns whether the subscription is one of Tahsil's.</summary>
    public async Task<bool> ApplyAsync(ProviderConnection connection, ManagedSubscription snapshot, CancellationToken cancellationToken)
    {
        if (await FindAsync(connection.Id, snapshot.Id, cancellationToken) is not { } id)
        {
            return false;
        }

        await using var transaction = await context.BeginTransactionAsync(cancellationToken);
        if (await LockAsync(id, cancellationToken) is { } pair)
        {
            await TakeAsync(pair, connection.Key, snapshot, answers: false, cancellationToken);
            PlanSync(pair, snapshot);
            await context.SaveChangesAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>
    /// Plans the next sync after the provider was heard. A subscription that is over in Tahsil only is still to be ended
    /// at the provider (SUB-48), so it is not put off: it may have ended here while the provider was asked.
    /// </summary>
    public void PlanSync(ManagedPair pair, ManagedSubscription? snapshot)
    {
        var now = time.GetUtcNow();
        pair.Provider.Schedule(
            pair.Subscription.IsTerminal && snapshot is not { Status: ManagedSubscriptionStatus.Canceled } ? now : ManagedSchedule.Next(pair.Subscription, pair.Provider, now), now);
    }

    /// <summary>
    /// Takes a snapshot over, with the subscription's lock held (SUB-39). When it shows the change Tahsil is asking for,
    /// or <paramref name="answers"/> that change, the events carry who asked and why, and the change is settled (SUB-40).
    /// </summary>
    public async Task TakeAsync(ManagedPair pair, string connectionKey, ManagedSubscription snapshot, bool answers, CancellationToken cancellationToken)
    {
        var (subscription, provider) = pair;
        if (!answers && snapshot.VersionAt < provider.VersionAt)
        {
            // Late news of an earlier state, which says nothing about a change asked for since.
            return;
        }

        var now = clock.GetUtcNow();
        var change = provider.Change;
        var news = provider.Take(snapshot.VersionAt, time.GetUtcNow());
        if (!news && change is null)
        {
            return;
        }

        var state = StateOf(snapshot, await ItemsAsync(subscription, snapshot, news ? now : null, cancellationToken));
        var asked = change is not null && (answers || Shows(change, state)) ? change : null;
        if (news)
        {
            var difference = subscription.ApplyManaged(state, asked is null ? null : await RequestAsync(asked, cancellationToken), now);
            if (snapshot.Status == ManagedSubscriptionStatus.Paused)
            {
                await attention.RaiseAsync(AttentionKind.SubscriptionPausedAtProvider, AuditSubjects.Subscription, subscription.Id, subscription.CustomerId, new Dictionary<string, string>
                {
                    ["connection"] = connectionKey,
                    ["reference"] = provider.Reference,
                }, now, cancellationToken);
            }

            await AnnounceAsync(subscription, connectionKey, difference, asked, cancellationToken);
        }

        if (asked is null)
        {
            return;
        }

        provider.Settle(time.GetUtcNow());
        foreach (var share in asked.Refunds ?? [])
        {
            // The provider confirmed the cancellation; what it gives back follows once this commits (SUB-41).
            outbox.Enqueue(new RefundCanceledSubscription(subscription.Id, share.PaymentId, share.Amount));
        }

        if (asked.AnnouncesPrice && subscription.ScheduledChange is { } planned)
        {
            CustomerEmails.Enqueue(outbox, EmailTypes.PriceChange, subscription.Id, $"{subscription.Id}:{planned.EffectiveAt.ToUnixTimeSeconds()}");
        }
    }

    /// <summary>Whether a snapshot shows that a change Tahsil asked for was made.</summary>
    public async Task<bool> ShowsAsync(Subscription subscription, ProviderChange change, ManagedSubscription snapshot, CancellationToken cancellationToken) =>
        Shows(change, StateOf(snapshot, await ItemsAsync(subscription, snapshot, raisedAt: null, cancellationToken)));

    private static bool Shows(ProviderChange change, ManagedState state) => change.Kind switch
    {
        ProviderChangeKind.CancelNow => state.Status == SubscriptionStatus.Canceled,
        ProviderChangeKind.CancelAtPeriodEnd => state.CancelAt is not null || state.Status == SubscriptionStatus.Canceled,
        ProviderChangeKind.Keep => state.CancelAt is null && state.Status != SubscriptionStatus.Canceled,
        ProviderChangeKind.ChangeTrialEnd => change.TrialEnd is { } end ? state.TrialEnd == end : state.Status != SubscriptionStatus.Trialing,
        _ => state.Items is { } items && change.Items is { } asked && items.Count == asked.Count
            && items.All(item => asked.Any(other => other.PriceId == item.Price.Id && (other.Quantity ?? 1) == (item.Quantity ?? 1))),
    };

    private async Task<ManagedRequest> RequestAsync(ProviderChange change, CancellationToken cancellationToken) => new(
        change is { Kind: ProviderChangeKind.ScheduleItems, Items: { } scheduled }
            ? await lines.PricedAsync(scheduled.Select(item => (item.PriceId, item.Quantity)), cancellationToken)
            : null,
        change.Reason,
        change.Feedback,
        change.Comment);

    private static ManagedState StateOf(ManagedSubscription snapshot, IReadOnlyList<SubscriptionItemSpec>? items) => new()
    {
        Status = snapshot.Status switch
        {
            ManagedSubscriptionStatus.Trialing => SubscriptionStatus.Trialing,
            ManagedSubscriptionStatus.Active => SubscriptionStatus.Active,
            ManagedSubscriptionStatus.Canceled => SubscriptionStatus.Canceled,
            // Tahsil has no paused status yet, and a paused customer is not paying.
            _ => SubscriptionStatus.PastDue,
        },
        Period = snapshot is { PeriodStart: { } start, PeriodEnd: { } end } && end > start ? new BillingPeriod(start, end) : null,
        TrialStart = snapshot.TrialStart,
        TrialEnd = snapshot.TrialEnd,
        CancelAt = snapshot.CancelAt,
        EndedAt = snapshot.CanceledAt,
        Items = items,
    };

    /// <summary>
    /// The snapshot's items as Tahsil's prices. An item Tahsil has no price for keeps the known items, and with
    /// <paramref name="raisedAt"/> an operator is asked to put it right at the provider.
    /// </summary>
    private async Task<IReadOnlyList<SubscriptionItemSpec>?> ItemsAsync(
        Subscription subscription, ManagedSubscription snapshot, DateTimeOffset? raisedAt, CancellationToken cancellationToken)
    {
        if (snapshot.Items.Count == 0 || snapshot.Status == ManagedSubscriptionStatus.Canceled)
        {
            return null;
        }

        var ids = snapshot.Items.Where(item => item.PriceId is not null).Select(item => item.PriceId!.Value).Distinct().ToList();
        var known = await context.Prices.AsNoTracking()
            .Where(price => ids.Contains(price.Id) && price.Type == PriceType.Recurring && price.Currency == subscription.Currency)
            .Select(price => price.Id)
            .ToListAsync(cancellationToken);
        var unknown = snapshot.Items.Where(item => item.PriceId is not { } id || !known.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            if (raisedAt is { } at)
            {
                await attention.RaiseAsync(AttentionKind.ProviderItemsUnknown, AuditSubjects.Subscription, subscription.Id, subscription.CustomerId, new Dictionary<string, string>
                {
                    ["reference"] = snapshot.Id,
                    ["items"] = string.Join(", ", unknown.Select(item => $"{item.Name ?? "?"} × {item.Quantity}")),
                }, at, cancellationToken);
            }

            return null;
        }

        var items = snapshot.Items.GroupBy(item => item.PriceId!.Value).Select(group => (group.Key, (int?)group.Sum(item => item.Quantity)));
        return await lines.PricedAsync(items, cancellationToken);
    }

    /// <summary>The events and emails of what changed: those of Tahsil's own subscriptions, with <c>managedBy</c> (EVT-15).</summary>
    private async Task AnnounceAsync(
        Subscription subscription, string connectionKey, ManagedDifference difference, ProviderChange? asked, CancellationToken cancellationToken)
    {
        if (!difference.Any)
        {
            return;
        }

        LogFollowed(logger, subscription.Id, subscription.Status, connectionKey);
        var subject = AuditSubject.Of(AuditSubjects.Subscription, subscription.Id);
        void Record(string action, Dictionary<string, object?> details)
        {
            details["managedBy"] = connectionKey;
            audit.Record(action, subject, details, asked?.Actor ?? Actor.System, subscription.CustomerId);
        }

        if (difference.Renewed)
        {
            // The provider's invoice follows on its own.
            Record(AuditActions.SubscriptionRenewed, new Dictionary<string, object?>
            {
                ["periodStart"] = subscription.CurrentPeriodStart,
                ["periodEnd"] = subscription.CurrentPeriodEnd,
                ["invoiceId"] = null,
            });
        }

        if (difference.StatusChanged && subscription.Status == SubscriptionStatus.Canceled)
        {
            var details = new Dictionary<string, object?>
            {
                ["reason"] = SubscriptionMapper.Wire(subscription.CancellationReason!.Value),
                ["endedAt"] = subscription.EndedAt,
            };
            if (asked?.Refunds is { Count: > 0 } refunds)
            {
                details["refund"] = refunds.Sum(share => share.Amount);
            }

            Record(AuditActions.SubscriptionCanceled, details);
            return;
        }

        var changed = new List<string>();
        void Add(bool did, string name)
        {
            if (did)
            {
                changed.Add(name);
            }
        }

        Add(difference.StatusChanged, "status");
        Add(difference.ItemsChanged, "items");
        Add(difference.ScheduleChanged, "scheduledChange");
        Add(difference.TrialChanged, "trialEnd");
        Add(difference.CancellationChanged, "cancelAt");
        Add(difference.PeriodChanged, "currentPeriodEnd");
        if (changed.Count > 0)
        {
            Record(AuditActions.SubscriptionUpdated, new Dictionary<string, object?>
            {
                ["changed"] = changed,
                ["status"] = SubscriptionMapper.Wire(subscription.Status),
                ["previousStatus"] = difference.StatusChanged ? SubscriptionMapper.Wire(difference.Previous) : null,
            });
        }

        if (difference.StatusChanged && subscription.Status == SubscriptionStatus.PastDue)
        {
            var unpaid = await context.Invoices.AsNoTracking()
                .Where(invoice => invoice.SubscriptionId == subscription.Id && invoice.Status == InvoiceStatus.Open)
                .OrderByDescending(invoice => invoice.Id)
                .Select(invoice => new
                {
                    invoice.Id,
                    Code = context.Payments.Where(payment => payment.InvoiceId == invoice.Id).OrderByDescending(payment => payment.Id).Select(payment => payment.FailureCode).FirstOrDefault(),
                })
                .FirstOrDefaultAsync(cancellationToken);
            Record(AuditActions.SubscriptionPastDue, new Dictionary<string, object?> { ["invoiceId"] = unpaid?.Id, ["failureCode"] = unpaid?.Code });
        }

        if (difference.CancellationChanged && subscription.CancelAt is { } cancelAt)
        {
            // Confirmed at once, not only when it takes effect (SUB-35), as for Tahsil's own subscriptions.
            CustomerEmails.Enqueue(
                outbox,
                EmailTypes.SubscriptionCanceled,
                subscription.Id,
                $"{subscription.Id}:scheduled:{cancelAt.ToUnixTimeSeconds()}",
                new Dictionary<string, string> { ["scheduled"] = "true" });
        }
    }

    [LoggerMessage(LogLevel.Debug, "Subscription {SubscriptionId} is {Status} now, as connection {Connection} says")]
    private static partial void LogFollowed(ILogger logger, Guid subscriptionId, SubscriptionStatus status, string connection);
}

/// <summary>When a managed subscription is read next if nothing is heard of it (ENG-26), in real time (ENG-28).</summary>
public static class ManagedSchedule
{
    public static readonly TimeSpan AfterCreation = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan AfterRenewal = TimeSpan.FromHours(2);
    public static readonly TimeSpan WhileOverdue = TimeSpan.FromDays(1);
    public static readonly TimeSpan AtLeast = TimeSpan.FromDays(7);

    /// <summary>How long after a period's end without news an operator is told.</summary>
    public static readonly TimeSpan OverdueAfter = TimeSpan.FromDays(3);

    public static DateTimeOffset? Next(Subscription subscription, ProviderSubscription provider, DateTimeOffset now)
    {
        if (subscription.IsTerminal)
        {
            // Read once more after a day, for late refunds and credits; a sync that found it over stops there.
            return now + WhileOverdue;
        }

        var next = now + AtLeast;
        void Before(DateTimeOffset at)
        {
            if (at < next)
            {
                next = at;
            }
        }

        if (provider.LastSyncedAt is null)
        {
            var first = provider.CreatedAt + AfterCreation;
            Before(first > now ? first : now + AfterCreation);
        }

        var renewal = subscription.CurrentPeriodEnd + AfterRenewal;
        if (renewal > now)
        {
            Before(renewal);
        }

        if (renewal <= now || subscription.Status == SubscriptionStatus.PastDue)
        {
            Before(now + WhileOverdue);
        }

        if (provider.Change is { } change)
        {
            Before(change.LeaseUntil > now ? change.LeaseUntil : now);
        }

        return next;
    }
}
