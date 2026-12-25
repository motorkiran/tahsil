using Tahsil.Domain.Common;

namespace Tahsil.Domain.Subscriptions;

public enum ProviderChangeKind
{
    CancelNow,
    CancelAtPeriodEnd,

    /// <summary>Takes back a planned cancellation.</summary>
    Keep,

    /// <summary>Other items from now on.</summary>
    ChangeItems,

    /// <summary>Other items from the next period on (SUB-43).</summary>
    ScheduleItems,

    /// <summary>Takes back the items of the next period.</summary>
    UnscheduleItems,
    ChangeTrialEnd,
}

/// <summary>
/// A change that is being asked of the provider (SUB-40), recorded before the call: the provider's notification about
/// it often arrives before the answer, and an answer may never arrive.
/// </summary>
public sealed record ProviderChange(ProviderChangeKind Kind, Actor Actor, DateTimeOffset StartedAt, DateTimeOffset LeaseUntil)
{
    /// <summary>The items the provider was asked for.</summary>
    public IReadOnlyList<ScheduledChangeItem>? Items { get; init; }

    /// <summary>The trial's end that was asked for; none to end it at once.</summary>
    public DateTimeOffset? TrialEnd { get; init; }

    public CancellationReason? Reason { get; init; }

    public CancellationFeedback? Feedback { get; init; }

    public string? Comment { get; init; }

    /// <summary>What is given back once a cancellation is confirmed, by payment (SUB-41); decided when it was asked for.</summary>
    public IReadOnlyList<PaymentShare>? Refunds { get; init; }

    /// <summary>Whether the customer is told of the scheduled items' higher price once they are planned (SUB-47).</summary>
    public bool AnnouncesPrice { get; init; }
}

/// <summary>Part or all of a payment, in minor units.</summary>
public sealed record PaymentShare(Guid PaymentId, long Amount);

/// <summary>
/// The subscription of a merchant of record that a Tahsil subscription follows (DOM-21): which it is, which of its
/// versions was applied last, and when it is read next. Kept apart from the subscription, like
/// <see cref="KimlikMirror"/>, so that reading it does not change the subscription's version.
/// </summary>
public sealed class ProviderSubscription
{
    public const int ReferenceMaxLength = 200;

    private ProviderSubscription()
    {
    }

    public Guid SubscriptionId { get; private init; }

    public Guid ConnectionId { get; private init; }

    /// <summary>The provider's ID, such as Paddle's <c>sub_…</c>; unique per connection.</summary>
    public string Reference { get; private init; } = string.Empty;

    /// <summary>The time of the last version applied, on the provider's clock; earlier ones are old news (ADP-23).</summary>
    public DateTimeOffset VersionAt { get; private set; }

    /// <summary>When the sync worker reads it next, in real time (ENG-26, ENG-28).</summary>
    public DateTimeOffset? SyncAt { get; private set; }

    public DateTimeOffset? LastSyncedAt { get; private set; }

    public ProviderChange? Change { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static ProviderSubscription Create(Guid subscriptionId, Guid connectionId, string reference, DateTimeOffset versionAt, DateTimeOffset now) => new()
    {
        SubscriptionId = subscriptionId,
        ConnectionId = connectionId,
        Reference = reference,
        VersionAt = versionAt,
        CreatedAt = now,
        UpdatedAt = now,
    };

    /// <summary>Whether a picture of this version is news; takes it as the last one applied when it is.</summary>
    public bool Take(DateTimeOffset versionAt, DateTimeOffset now)
    {
        if (versionAt <= VersionAt)
        {
            return false;
        }

        VersionAt = versionAt;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Records what is about to be asked; refused while another change waits for its answer.</summary>
    public Result Begin(ProviderChange change)
    {
        if (Change is not null)
        {
            return SubscriptionErrors.ChangeInProgress;
        }

        Change = change;
        UpdatedAt = change.StartedAt;
        return Result.Success();
    }

    /// <summary>The change was made or refused.</summary>
    public void Settle(DateTimeOffset now)
    {
        Change = null;
        UpdatedAt = now;
    }

    public void Schedule(DateTimeOffset? syncAt, DateTimeOffset now)
    {
        SyncAt = syncAt;
        UpdatedAt = now;
    }

    public void Synced(DateTimeOffset now)
    {
        LastSyncedAt = now;
        UpdatedAt = now;
    }
}
