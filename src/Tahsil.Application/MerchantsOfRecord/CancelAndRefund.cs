using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Payments;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Payments;
using Tahsil.Providers.Abstractions;
using ModelRefundStatus = Tahsil.Domain.Payments.RefundStatus;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// A sale of a merchant of record that Tahsil does not deliver (PAY-29, PAY-32): the subscription it started, which
/// Tahsil keeps no record of, is ended at the provider first, and the payment then goes back in full.
/// </summary>
/// <param name="PaymentId">The payment, recorded as succeeded.</param>
/// <param name="Subscription">The provider's subscription, if one was started.</param>
/// <param name="Reason">Why the money goes back.</param>
/// <param name="Since">When it was first tried.</param>
[OutboxMessage("provider.cancel_and_refund")]
public sealed record CancelAndRefund(Guid PaymentId, string? Subscription, RefundReason Reason, DateTimeOffset Since);

public sealed partial class SaleReverser(
    ITahsilDbContext context, ProviderAccess providers, Refunds refunds, IOutbox outbox, Attention attention, BillingClock clock, ILogger<SaleReverser> logger)
    : IOutboxMessageHandler<CancelAndRefund>
{
    /// <summary>How long a cancellation may fail before an operator is told that the customer would be charged again.</summary>
    private static readonly TimeSpan AttentionAfter = TimeSpan.FromDays(1);
    private static readonly TimeSpan GiveUpAfter = TimeSpan.FromDays(30);
    private static readonly TimeSpan FirstWait = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    public async Task HandleAsync(CancelAndRefund message, CancellationToken cancellationToken)
    {
        var payment = await context.Payments.AsNoTracking().SingleAsync(row => row.Id == message.PaymentId, cancellationToken);
        if (message.Subscription is { } subscription && !await EndAsync(payment, subscription, cancellationToken))
        {
            await PutOffAsync(message, payment, subscription, cancellationToken);
            return;
        }

        // Delivery is at least once: a refund for the reason that exists, or a payment of nothing, ends here.
        if (payment.Amount == 0
            || await context.Refunds.AnyAsync(row => row.PaymentId == payment.Id && row.Reason == message.Reason && row.Status != ModelRefundStatus.Failed, cancellationToken))
        {
            return;
        }

        var refunded = await refunds.CreateAsync(payment.Id, null, message.Reason, "Refunded automatically: what was paid for was not delivered.", cancellationToken);
        if (refunded.IsFailure)
        {
            await attention.RefundRefusedAsync(payment.Id, payment.CustomerId, null, null, refunded.Error.Code, clock.GetUtcNow(), cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>Whether the subscription is over at the provider, ending it if it is not.</summary>
    private async Task<bool> EndAsync(Payment payment, string subscription, CancellationToken cancellationToken)
    {
        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == payment.ConnectionId, cancellationToken);
        if (providers.ManagedFor(connection) is not { } call)
        {
            return false;
        }

        var current = await call.Provider.GetSubscriptionAsync(call.Context, subscription, cancellationToken);
        return current is { IsOk: true, Value.Status: ManagedSubscriptionStatus.Canceled } or { Refusal: ManagedRefusal.NotFound }
            || (current.IsOk && (await call.Provider.CancelAsync(call.Context, subscription, atPeriodEnd: false, CancellationToken.None)).IsOk);
    }

    /// <summary>Tries again later, for longer than the outbox would, since the customer keeps being charged until it works.</summary>
    private async Task PutOffAsync(CancelAndRefund message, Payment payment, string subscription, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var elapsed = now - message.Since;
        LogNotEnded(logger, subscription, payment.Id);
        if (elapsed >= AttentionAfter)
        {
            await attention.RaiseAsync(AttentionKind.ProviderCancelFailed, AuditSubjects.Payment, payment.Id, payment.CustomerId, new Dictionary<string, string>
            {
                ["reference"] = subscription,
            }, now, cancellationToken);
        }

        if (elapsed < GiveUpAfter)
        {
            outbox.Enqueue(message, TimeSpan.FromTicks(Math.Clamp(elapsed.Ticks, FirstWait.Ticks, LongestWait.Ticks)));
        }

        await context.SaveChangesAsync(cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning, "The provider's subscription {Subscription} of payment {PaymentId} could not be ended; it is tried again later")]
    private static partial void LogNotEnded(ILogger logger, string subscription, Guid paymentId);
}
