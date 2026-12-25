using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Invoices;
using Tahsil.Application.Subscriptions;
using Tahsil.Contracts;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;
using Model = Tahsil.Domain.Subscriptions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// The changes of subscriptions that merchants of record run (SUB-41 to SUB-47), as the API, the panel and the portal
/// ask for them. The handlers of ordinary subscriptions check the caller's permission and hand managed ones over here.
/// </summary>
public sealed class ManagedRequests(
    ITahsilDbContext context,
    IAuthorizer authorizer,
    IAuditLog audit,
    IBillingLocks locks,
    ProviderAccess providers,
    ManagedChanges changes,
    ManagedSync sync,
    Sales sales,
    SubscriptionLines lines,
    SubscriptionChanges prices,
    SubscriptionMapper mapper,
    Kimlik.KimlikPlanRule kimlikPlans,
    IOptions<BillingOptions> billing,
    BillingClock clock,
    TimeProvider time)
{
    private static readonly string[] MetadataChanged = ["metadata"];

    public Task<bool> RunsAsync(Guid subscriptionId, CancellationToken cancellationToken) =>
        context.Subscriptions.AnyAsync(row => row.Id == subscriptionId && row.ManagedByConnectionId != null, cancellationToken);

    /// <summary>Cancels at the period end or now, with the refunds decided under the lock and made once it is confirmed (SUB-41).</summary>
    public async Task<Result<Versioned<SubscriptionResponse>>> CancelAsync(
        Guid id,
        CancelSubscriptionRequest request,
        Func<Subscription, DateTimeOffset, Task<IReadOnlyList<PaymentShare>>> refunds,
        IReadOnlyCollection<uint>? expectedVersions,
        CancellationToken cancellationToken)
    {
        var immediately = request.At == "now";
        if (!immediately && request.At != "period_end")
        {
            return SubscriptionErrors.NotSupportedByProvider("at", "The provider that runs the subscription cancels now or at the period end, not at another time.");
        }

        if (await CatchUpAsync(id, cancellationToken) is { IsFailure: true } behind)
        {
            return behind.Error;
        }

        var reason = request.Reason.Map<Model.CancellationReason>();
        var feedback = request.Feedback?.Map<Model.CancellationFeedback>();
        if (!immediately)
        {
            // The provider would renew into the scheduled plan; a cancellation and a scheduled change exclude each other (SUB-43).
            var taken = await TakeBackAsync(
                id, expectedVersions, subscription => subscription.ScheduleCancellation(subscription.CurrentPeriodEnd, reason, feedback, request.Comment, time.GetUtcNow()), cancellationToken);
            if (taken.IsFailure)
            {
                return taken.Error;
            }

            expectedVersions = taken.Value ? null : expectedVersions;
        }

        var canceled = await changes.MakeAsync(
            id,
            async subscription =>
            {
                if (Check(subscription, expectedVersions) is { IsFailure: true } refused)
                {
                    return refused.Error;
                }

                var now = time.GetUtcNow();
                var trial = await CopyAsync(id, cancellationToken);
                var allowed = immediately
                    ? trial.Cancel(now, reason, feedback, request.Comment, now)
                    : trial.ScheduleCancellation(trial.CurrentPeriodEnd, reason, feedback, request.Comment, now);
                if (allowed.IsFailure)
                {
                    return allowed.Error;
                }

                return changes.New(immediately ? ProviderChangeKind.CancelNow : ProviderChangeKind.CancelAtPeriodEnd) with
                {
                    Reason = reason,
                    Feedback = feedback,
                    Comment = request.Comment,
                    Refunds = immediately && request.Refund != CancellationRefund.None ? await refunds(subscription, now) : null,
                };
            },
            (call, reference) => call.Provider.CancelAsync(call.Context, reference, atPeriodEnd: !immediately, CancellationToken.None),
            cancellationToken);
        return await AnswerAsync(id, canceled, cancellationToken);
    }

    /// <summary>Takes back a planned cancellation.</summary>
    public async Task<Result<Versioned<SubscriptionResponse>>> KeepAsync(Guid id, IReadOnlyCollection<uint>? expectedVersions, CancellationToken cancellationToken)
    {
        if (await CatchUpAsync(id, cancellationToken) is { IsFailure: true } behind)
        {
            return behind.Error;
        }

        var kept = await changes.MakeAsync(
            id,
            async subscription =>
            {
                if (Check(subscription, expectedVersions) is { IsFailure: true } refused)
                {
                    return refused.Error;
                }

                return (await CopyAsync(id, cancellationToken)).Resume(time.GetUtcNow()) is { IsFailure: true } invalid ? invalid.Error : changes.New(ProviderChangeKind.Keep);
            },
            (call, reference) => call.Provider.KeepAsync(call.Context, reference, CancellationToken.None),
            cancellationToken);
        return await AnswerAsync(id, kept, cancellationToken);
    }

    /// <summary>Changes the items, the trial's end or the metadata (SUB-42, SUB-43, SUB-45).</summary>
    public async Task<Result<Versioned<SubscriptionResponse>>> UpdateAsync(
        Guid id, UpdateSubscriptionRequest request, IReadOnlyDictionary<string, string>? metadata, IReadOnlyCollection<uint>? expectedVersions, CancellationToken cancellationToken)
    {
        if (Unsupported(request) is { } unsupported)
        {
            return unsupported;
        }

        if ((request.Items is not null || request.HasScheduledChange || request.TrialEnd is not null) && await CatchUpAsync(id, cancellationToken) is { IsFailure: true } behind)
        {
            return behind.Error;
        }

        var changed = Result.Success();
        if (request.Items is { } items)
        {
            changed = await ChangeItemsAsync(id, items, request, expectedVersions, cancellationToken);
        }
        else if (request.HasScheduledChange)
        {
            var taken = await TakeBackAsync(id, expectedVersions, null, cancellationToken);
            changed = taken.IsFailure ? taken.Error : Result.Success();
        }
        else if (request.TrialEnd is { } trialEnd)
        {
            changed = await ChangeTrialEndAsync(id, trialEnd, expectedVersions, cancellationToken);
        }
        else if (metadata is null && Check(await CopyAsync(id, cancellationToken), expectedVersions) is { IsFailure: true } refused)
        {
            changed = refused;
        }

        if (changed.IsSuccess && metadata is not null)
        {
            // Tahsil's own, so the provider is not asked.
            var alone = request.Items is null && !request.HasScheduledChange && request.TrialEnd is null;
            changed = await UpdateMetadataAsync(id, metadata, alone ? expectedVersions : null, cancellationToken);
        }

        return await AnswerAsync(id, changed, cancellationToken);
    }

    /// <summary>What a change of items would charge, as the provider calculates it (SUB-44).</summary>
    public async Task<Result<SubscriptionPreviewResponse>> PreviewAsync(Guid id, UpdateSubscriptionRequest request, IReadOnlyList<SubscriptionItemSpec> items, CancellationToken cancellationToken)
    {
        if (Unsupported(request) is { } unsupported)
        {
            return unsupported;
        }

        if (await CatchUpAsync(id, cancellationToken) is { IsFailure: true } behind)
        {
            return behind.Error;
        }

        var subscription = await CopyAsync(id, cancellationToken);
        var scheduled = request.Effective == ChangeTiming.PeriodEnd || request.EffectiveAt is not null;
        if (CheckItems(subscription, items, request, scheduled) is { } invalid)
        {
            return invalid;
        }

        if (await CallAsync(subscription, cancellationToken) is not var (call, reference))
        {
            return SubscriptionErrors.ProviderUnavailable;
        }

        // The preview starts from what the provider has: with a scheduled change waiting, its items (SUB-43).
        var preview = await call.Provider.PreviewChangeAsync(
            call.Context, await ChangeAsync(subscription, reference, items, scheduled ? ManagedProration.None : ProrationOf(subscription, request), cancellationToken), cancellationToken);
        if (!preview.IsOk)
        {
            return ManagedChanges.ErrorOf(preview);
        }

        var next = preview.Value.NextBilledAt ?? subscription.CurrentPeriodEnd;
        return new SubscriptionPreviewResponse
        {
            Invoice = !scheduled && preview.Value.Immediate is { } immediate ? Previewed(immediate) : null,
            PendingLines = [],
            NextRenewal = preview.Value.Next is { } renewal ? new UpcomingRenewalResponse(scheduled ? subscription.CurrentPeriodEnd : next, renewal.Total) : null,
        };
    }

    /// <summary>What the next renewal will charge, as the provider calculates it (SUB-44); none when there is no next one.</summary>
    public async Task<Result<InvoicePreviewResponse?>> UpcomingAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        if (subscription.IsTerminal || subscription.CancelAt is not null)
        {
            return Result.Success<InvoicePreviewResponse?>(null);
        }

        if (await CallAsync(subscription, cancellationToken) is not var (call, reference))
        {
            return SubscriptionErrors.ProviderUnavailable;
        }

        var preview = await call.Provider.PreviewRenewalAsync(call.Context, reference, cancellationToken);
        return preview.IsOk
            ? Result.Success(preview.Value.Next is { } next ? Previewed(next) : null)
            : ManagedChanges.ErrorOf(preview);
    }

    /// <summary>Reads the subscription at the provider now and applies what it says (SUB-49).</summary>
    public async Task<Result<Versioned<SubscriptionResponse>>> SyncAsync(Guid id, CancellationToken cancellationToken)
    {
        if (authorizer.Require(TahsilPermissions.SubscriptionsWrite) is { IsFailure: true } denied)
        {
            return denied.Error;
        }

        if (!await RunsAsync(id, cancellationToken))
        {
            return await context.Subscriptions.AnyAsync(row => row.Id == id, cancellationToken)
                ? SubscriptionErrors.Invalid("id", "Tahsil runs this subscription itself, so there is no provider to ask.")
                : SubscriptionErrors.NotFound;
        }

        return await AnswerAsync(id, await sync.SyncAsync(id, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Asks the provider first when the period is over and nothing was heard of the renewal: the customer may already
    /// have paid for a new period, which a downgrade must wait for and a refund must count from.
    /// </summary>
    private async Task<Result> CatchUpAsync(Guid id, CancellationToken cancellationToken)
    {
        var current = await CopyAsync(id, cancellationToken);
        return current.IsTerminal || current.CurrentPeriodEnd > time.GetUtcNow() || !authorizer.Owns(current.CustomerId)
            ? Result.Success()
            : await sync.SyncAsync(id, cancellationToken);
    }

    private async Task<Result> ChangeItemsAsync(
        Guid id, IReadOnlyList<SubscriptionItemRequest> requested, UpdateSubscriptionRequest request, IReadOnlyCollection<uint>? expectedVersions, CancellationToken cancellationToken)
    {
        var resolved = await SubscriptionItemRequests.ResolveAsync(context, requested, cancellationToken);
        if (resolved.IsFailure)
        {
            return resolved.Error;
        }

        var items = resolved.Value;
        var scheduled = request.Effective == ChangeTiming.PeriodEnd || request.EffectiveAt is not null;
        var customer = await context.Customers.AsNoTracking()
            .SingleAsync(row => context.Subscriptions.Any(subscription => subscription.Id == id && subscription.CustomerId == row.Id), cancellationToken);
        if (await kimlikPlans.CheckAsync(customer.Id, customer.KimlikSubscriber, items, id, cancellationToken) is { } conflict)
        {
            return conflict;
        }

        var current = await CopyAsync(id, cancellationToken);
        if (Check(current, expectedVersions) is { IsFailure: true } stale)
        {
            return stale;
        }

        // SUB-47: the provider is the seller, so the thirty days do not bind; the rise still waits for a renewal.
        var raises = !authorizer.IsCustomer && await prices.RaisesPriceForIndividualAsync(current, customer, items, time.GetUtcNow(), cancellationToken);
        if (request.SkipNotice ? customer.Type != Domain.Customers.CustomerType.Company && !authorizer.IsCustomer : raises && !scheduled)
        {
            return SubscriptionErrors.PriceIncreaseNoticeRequired;
        }

        if (CheckItems(current, items, request, scheduled) is { } invalid)
        {
            return invalid;
        }

        var gone = false;
        if (!scheduled)
        {
            // The provider prorates from the items it has, which are the scheduled ones until they are taken back (SUB-43).
            var taken = await TakeBackAsync(id, expectedVersions, null, cancellationToken);
            if (taken.IsFailure)
            {
                return taken.Error;
            }

            gone = taken.Value;
        }

        ManagedChange? change = null;
        var made = await changes.MakeAsync(
            id,
            async subscription =>
            {
                if (Check(subscription, gone ? null : expectedVersions) is { IsFailure: true } refused)
                {
                    return refused.Error;
                }

                if (CheckItems(await CopyAsync(id, cancellationToken), items, request, scheduled) is { } nowInvalid)
                {
                    return nowInvalid;
                }

                var reference = await context.ProviderSubscriptions.Where(row => row.SubscriptionId == id).Select(row => row.Reference).SingleAsync(cancellationToken);
                change = await ChangeAsync(subscription, reference, items, scheduled ? ManagedProration.None : ProrationOf(subscription, request), cancellationToken);
                return changes.New(scheduled ? ProviderChangeKind.ScheduleItems : ProviderChangeKind.ChangeItems) with
                {
                    Items = [.. items.Select(item => new ScheduledChangeItem(item.Price.Id, item.Quantity ?? 1))],
                    AnnouncesPrice = scheduled && raises,
                };
            },
            (call, _) => call.Provider.ChangeAsync(call.Context, change!, CancellationToken.None),
            cancellationToken);
        return made.IsFailure && gone
            ? made.Error with { Message = $"{made.Error.Message} The change that was scheduled for the period end has been taken back." }
            : made;
    }

    /// <summary>
    /// Sends the current items to the provider again when others wait for the period end there (SUB-43); returns whether
    /// a scheduled change was taken back. <paramref name="reason"/> is checked first, so that nothing is taken back for
    /// a request that cannot go on.
    /// </summary>
    private async Task<Result<bool>> TakeBackAsync(Guid id, IReadOnlyCollection<uint>? expectedVersions, Func<Subscription, Result>? reason, CancellationToken cancellationToken)
    {
        var current = await CopyAsync(id, cancellationToken);
        if (Check(current, expectedVersions) is { IsFailure: true } stale)
        {
            return stale.Error;
        }

        if (current.ScheduledChange is null)
        {
            return false;
        }

        if (reason?.Invoke(current) is { IsFailure: true } pointless)
        {
            return pointless.Error;
        }

        ManagedChange? change = null;
        var taken = await changes.MakeAsync(
            id,
            async subscription =>
            {
                if (Check(subscription, expectedVersions) is { IsFailure: true } refused)
                {
                    return refused.Error;
                }

                var kept = await lines.PricedAsync(subscription.Items.Select(item => (item.PriceId, item.Quantity)), cancellationToken);
                var reference = await context.ProviderSubscriptions.Where(row => row.SubscriptionId == id).Select(row => row.Reference).SingleAsync(cancellationToken);
                change = await ChangeAsync(subscription, reference, kept, ManagedProration.None, cancellationToken);
                return changes.New(ProviderChangeKind.UnscheduleItems) with { Items = [.. kept.Select(item => new ScheduledChangeItem(item.Price.Id, item.Quantity ?? 1))] };
            },
            (call, _) => call.Provider.ChangeAsync(call.Context, change!, CancellationToken.None),
            cancellationToken);
        return taken.IsFailure ? taken.Error : true;
    }

    private async Task<Result> ChangeTrialEndAsync(Guid id, string text, IReadOnlyCollection<uint>? expectedVersions, CancellationToken cancellationToken)
    {
        DateTimeOffset? end = null;
        if (text != "now")
        {
            if (!DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
            {
                return SubscriptionErrors.Invalid("trialEnd", "The trial end is now or an RFC 3339 timestamp.");
            }

            if (parsed > time.GetUtcNow().AddDays(CreateSubscriptionHandler.MaxTrialDays))
            {
                return SubscriptionErrors.Invalid("trialEnd", $"A trial lasts at most {CreateSubscriptionHandler.MaxTrialDays} days.");
            }

            end = parsed;
        }

        return await changes.MakeAsync(
            id,
            async subscription =>
            {
                if (Check(subscription, expectedVersions) is { IsFailure: true } refused)
                {
                    return refused.Error;
                }

                var now = time.GetUtcNow();
                return (await CopyAsync(id, cancellationToken)).ChangeTrialEnd(end ?? now, now) is { IsFailure: true } invalid
                    ? invalid.Error
                    : changes.New(ProviderChangeKind.ChangeTrialEnd) with { TrialEnd = end };
            },
            (call, reference) => call.Provider.ChangeTrialEndAsync(call.Context, reference, end, CancellationToken.None),
            cancellationToken);
    }

    private async Task<Result> UpdateMetadataAsync(Guid id, IReadOnlyDictionary<string, string> metadata, IReadOnlyCollection<uint>? expectedVersions, CancellationToken cancellationToken)
    {
        await using var unit = await context.BeginTransactionAsync(cancellationToken);
        await locks.LockSubscriptionAsync(id, cancellationToken);
        var subscription = await context.Subscriptions.Include(row => row.Items).SingleAsync(row => row.Id == id, cancellationToken);
        if (Check(subscription, expectedVersions) is { IsFailure: true } refused)
        {
            return refused;
        }

        subscription.UpdateMetadata(metadata, clock.GetUtcNow());
        audit.Record(AuditActions.SubscriptionUpdated, AuditSubject.Of(AuditSubjects.Subscription, id), new Dictionary<string, object?>
        {
            ["changed"] = MetadataChanged,
            ["status"] = SubscriptionMapper.Wire(subscription.Status),
            ["previousStatus"] = null,
            ["managedBy"] = await context.ProviderConnections.Where(row => row.Id == subscription.ManagedByConnectionId).Select(row => row.Key).SingleAsync(cancellationToken),
        }, customerId: subscription.CustomerId);
        await context.SaveChangesAsync(cancellationToken);
        await unit.CommitAsync(cancellationToken);
        return Result.Success();
    }

    /// <summary>What the provider, and not Tahsil, decides about a managed subscription (SUB-46).</summary>
    private static Error? Unsupported(UpdateSubscriptionRequest request)
    {
        static Error Because(string field, string message) => SubscriptionErrors.NotSupportedByProvider(field, message);
        return request switch
        {
            { HasCoupon: true } => Because("coupon", "Tahsil's coupons do not apply to a subscription that a provider bills."),
            { PromotionCode: not null } => Because("promotionCode", "Tahsil's promotion codes do not apply to a subscription that a provider bills."),
            { HasDefaultPaymentMethod: true } => Because("defaultPaymentMethod", "The provider keeps the card; the customer changes it in the customer portal."),
            { CollectionMethod: not null } => Because("collectionMethod", "The provider collects the subscription's invoices itself."),
            { DaysUntilDue: not null } => Because("daysUntilDue", "The provider collects the subscription's invoices itself."),
            { TrialEnd: not null, Items: not null } => Because("trialEnd", "The provider changes the items and the trial's end one at a time."),
            { TrialEnd: not null, HasScheduledChange: true } => Because("trialEnd", "The provider changes the items and the trial's end one at a time."),
            _ => null,
        };
    }

    /// <summary>The rules of a change of items, tried on a copy that is never saved.</summary>
    private Error? CheckItems(Subscription copy, IReadOnlyList<SubscriptionItemSpec> items, UpdateSubscriptionRequest request, bool scheduled)
    {
        if (copy.Status is not (Model.SubscriptionStatus.Trialing or Model.SubscriptionStatus.Active))
        {
            // The provider does not change a subscription whose last charge is unpaid (SUB-42).
            return SubscriptionErrors.InvalidState(copy.Status, "changed");
        }

        if (items.FirstOrDefault(item => item.Price.UsageType == Domain.Catalog.UsageType.Metered) is { } metered)
        {
            return SubscriptionErrors.NotSupportedByProvider("items", $"The price {metered.Price.Key ?? metered.Price.Id.ToString()} bills usage, which the provider that runs the subscription cannot.");
        }

        var sameInterval = items.Count > 0 && items[0].Price.Interval == copy.Interval && items[0].Price.IntervalCount == copy.IntervalCount;
        if (scheduled && items.Count > 0 && !sameInterval)
        {
            return SubscriptionErrors.IntervalChangeRequiresNow;
        }

        if (scheduled && ((request.EffectiveAt is { } at && at != copy.CurrentPeriodEnd) || copy.CancelAt is not null))
        {
            return request.EffectiveAt is not null && copy.CancelAt is null
                ? SubscriptionErrors.NotSupportedByProvider("effectiveAt", "The provider that runs the subscription changes it now or at the end of the current period.")
                : SubscriptionErrors.InvalidEffectiveAt;
        }

        if (!scheduled && !sameInterval && copy.Status != Model.SubscriptionStatus.Trialing && request.ProrationBehavior == ProrationBehavior.CreateProrations)
        {
            return SubscriptionErrors.NotSupportedByProvider("prorationBehavior", "Another interval starts a new period at once, so its proration cannot wait for the next renewal.");
        }

        return copy.ReplaceItems(items, billing.Value.Zone, time.GetUtcNow()) is { IsFailure: true } refused ? refused.Error : null;
    }

    private async Task<ManagedChange> ChangeAsync(
        Subscription subscription, string reference, IReadOnlyList<SubscriptionItemSpec> items, ManagedProration proration, CancellationToken cancellationToken) => new()
        {
            Subscription = reference,
            Currency = subscription.Currency,
            Lines = await sales.LinesAsync(
                items, await context.Customers.Where(row => row.Id == subscription.CustomerId).Select(row => row.Locale).SingleAsync(cancellationToken), cancellationToken),
            Proration = proration,
        };

    /// <summary>During a trial nothing is charged for a change (SUB-22).</summary>
    private static ManagedProration ProrationOf(Subscription subscription, UpdateSubscriptionRequest request) =>
        subscription.Status == Model.SubscriptionStatus.Trialing ? ManagedProration.None : request.ProrationBehavior.Map<ManagedProration>();

    private Result Check(Subscription subscription, IReadOnlyCollection<uint>? expectedVersions) =>
        authorizer.Owns(subscription.CustomerId) ? Concurrency.Check(subscription, expectedVersions) : SubscriptionErrors.NotFound;

    private Task<Subscription> CopyAsync(Guid id, CancellationToken cancellationToken) =>
        context.Subscriptions.AsNoTracking().Include(row => row.Items).SingleAsync(row => row.Id == id, cancellationToken);

    private async Task<(ManagedCall Call, string Reference)?> CallAsync(Subscription subscription, CancellationToken cancellationToken)
    {
        var provider = await context.ProviderSubscriptions.AsNoTracking().SingleAsync(row => row.SubscriptionId == subscription.Id, cancellationToken);
        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == provider.ConnectionId, cancellationToken);
        return providers.ManagedFor(connection) is { } call ? (call, provider.Reference) : null;
    }

    private async Task<Result<Versioned<SubscriptionResponse>>> AnswerAsync(Guid id, Result result, CancellationToken cancellationToken)
    {
        if (result.IsFailure)
        {
            return result.Error;
        }

        var subscription = await CopyAsync(id, cancellationToken);
        return new Versioned<SubscriptionResponse>(await mapper.ToResponseAsync(subscription, cancellationToken), subscription.Version);
    }

    private static InvoicePreviewResponse Previewed(ManagedTransaction transaction) => new()
    {
        BillingReason = transaction.Reason.Map<BillingReason>(),
        Currency = transaction.Currency,
        PeriodStart = transaction.PeriodStart,
        PeriodEnd = transaction.PeriodEnd,
        Lines = [.. transaction.Lines.Select(line => new InvoiceLineResponse(
            Guid.Empty,
            line.Proration ? InvoiceLineType.Proration : line.Recurring ? InvoiceLineType.Subscription : InvoiceLineType.OneTime,
            line.Name,
            line.Quantity,
            null,
            line.Subtotal,
            line.Discount,
            line.Tax,
            line.Total,
            line.PriceId,
            null,
            null,
            line.TaxPercentage,
            null,
            transaction.PeriodStart,
            transaction.PeriodEnd))],
        Subtotal = transaction.Subtotal,
        DiscountTotal = transaction.Discount,
        TaxTotal = transaction.Tax,
        TotalExcludingTax = transaction.Total - transaction.Tax,
        Total = transaction.Total,
        AppliedBalance = transaction.Credit,
        AmountDue = transaction.Charged,
    };
}
