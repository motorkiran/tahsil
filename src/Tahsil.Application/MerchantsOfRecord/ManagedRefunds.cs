using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Tahsil.Application.Common;
using Tahsil.Application.Invoices;
using Tahsil.Application.Payments;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Payments;
using Tahsil.Providers.Abstractions;
using ModelRefundStatus = Tahsil.Domain.Payments.RefundStatus;
using ModelStatus = Tahsil.Domain.Payments.PaymentStatus;
using ProviderRefundStatus = Tahsil.Providers.Abstractions.RefundStatus;

namespace Tahsil.Application.MerchantsOfRecord;

public enum ManagedRefundNews
{
    /// <summary>The payment is not one of Tahsil's.</summary>
    Unknown,

    /// <summary>Tahsil does not know yet that the payment succeeded; the news is worth telling again.</summary>
    TooEarly,
    Applied,
}

/// <summary>
/// Records money that merchants of record gave back (PAY-30): what Tahsil asked for settles that refund, and what the
/// provider or the customer's bank decided becomes one of its own, once per provider ID and never above what is left.
/// </summary>
public sealed partial class ManagedRefunds(
    ITahsilDbContext context, IBillingLocks locks, RefundOutcomes outcomes, Attention attention, IAuditLog audit, BillingClock clock, ILogger<ManagedRefunds> logger)
{
    private const string ReferenceDetail = "reference";

    public async Task<ManagedRefundNews> ApplyAsync(ProviderConnection connection, ManagedRefund news, CancellationToken cancellationToken)
    {
        var payment = await context.Payments.AsNoTracking()
            .SingleOrDefaultAsync(row => row.ConnectionId == connection.Id && row.ProviderPaymentId == news.TransactionId, cancellationToken);
        if (payment is null)
        {
            return ManagedRefundNews.Unknown;
        }

        if (await context.Refunds.AsNoTracking()
            .Where(row => row.PaymentId == payment.Id && (row.ProviderRefundId == news.Id || (news.Reference != null && row.Reference == news.Reference)))
            .Select(row => new { row.Id, row.Status, row.Reason })
            .FirstOrDefaultAsync(cancellationToken) is { } known && news.Kind != ProviderRefundKind.ChargebackReversed)
        {
            if (known.Status == ModelRefundStatus.Processing)
            {
                await outcomes.ApplyAsync(known.Id, new RefundOutcome { Status = news.Status, ProviderRefundId = news.Id }, cancellationToken);
            }

            return ManagedRefundNews.Applied;
        }

        if (news.Status != ProviderRefundStatus.Succeeded)
        {
            // Nothing moved yet, or nothing will.
            return ManagedRefundNews.Applied;
        }

        if (payment.Status != ModelStatus.Succeeded)
        {
            return ManagedRefundNews.TooEarly;
        }

        await using var unit = await context.BeginTransactionAsync(cancellationToken);
        await RecordAsync(payment.Id, news, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await unit.CommitAsync(cancellationToken);
        return ManagedRefundNews.Applied;
    }

    private async Task RecordAsync(Guid paymentId, ManagedRefund news, CancellationToken cancellationToken)
    {
        await locks.LockPaymentAsync(paymentId, cancellationToken);
        var payment = await context.Payments.SingleAsync(row => row.Id == paymentId, cancellationToken);
        var now = clock.GetUtcNow();
        if (await WasRaisedAsync(news.Kind == ProviderRefundKind.ChargebackReversed ? AttentionKind.ChargebackReversed : AttentionKind.AmountMismatch, paymentId, news.Id, cancellationToken))
        {
            return;
        }

        if (news.Kind == ProviderRefundKind.ChargebackReversed)
        {
            // The money came back as a new movement at the provider; the refund stays as it was.
            await RaiseAsync(AttentionKind.ChargebackReversed, payment, news, now, cancellationToken);
            return;
        }

        var refunds = await context.Refunds.AsNoTracking().Where(row => row.PaymentId == paymentId).ToListAsync(cancellationToken);
        if (refunds.Any(row => row.ProviderRefundId == news.Id))
        {
            return;
        }

        var left = payment.Amount - refunds.Where(row => row.Status != ModelRefundStatus.Failed).Sum(row => row.Amount);
        var amount = news.Amount.Currency == payment.Currency ? Math.Min(left, news.Amount.MinorUnits) : 0;
        if (amount != news.Amount.MinorUnits)
        {
            LogTooMuch(logger, news.Id, payment.Id);
            await attention.RaiseAsync(AttentionKind.AmountMismatch, AuditSubjects.Payment, payment.Id, payment.CustomerId, new Dictionary<string, string>
            {
                [ReferenceDetail] = news.Id,
                ["expected"] = $"{left.ToString(CultureInfo.InvariantCulture)} {payment.Currency}",
                ["refunded"] = $"{news.Amount.MinorUnits.ToString(CultureInfo.InvariantCulture)} {news.Amount.Currency}",
            }, now, cancellationToken);
        }

        if (news.Kind == ProviderRefundKind.Chargeback)
        {
            await RaiseAsync(AttentionKind.Chargeback, payment, news, now, cancellationToken);
        }

        if (amount <= 0)
        {
            return;
        }

        var refund = Refund.ByProvider(
            payment.Id, amount, payment.Currency, news.Kind == ProviderRefundKind.Chargeback ? RefundReason.Chargeback : RefundReason.ProviderDecision, news.Id, now);
        context.Refunds.Add(refund);
        payment.AddRefunded(amount, now);
        if (payment.InvoiceId is { } invoiceId)
        {
            await locks.LockInvoiceAsync(invoiceId, cancellationToken);
            (await context.Invoices.SingleAsync(row => row.Id == invoiceId, cancellationToken)).AddRefunded(amount, now);
        }

        var subject = AuditSubject.Of(AuditSubjects.Refund, refund.Id);
        audit.Record(AuditActions.RefundCreated, subject, new Dictionary<string, object?>
        {
            ["paymentId"] = payment.Id,
            ["amount"] = refund.Amount,
            ["currency"] = refund.Currency,
            ["reason"] = System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(refund.Reason.ToString()),
        }, Actor.System, payment.CustomerId);
        audit.Record(AuditActions.RefundSucceeded, subject, RefundOutcomes.Details(refund, payment), Actor.System, payment.CustomerId);
    }

    /// <summary>
    /// Whether an operator was told about this one already, resolved or not: every sync tells of all of a subscription's
    /// refunds again, and one that leaves no refund in Tahsil is not known by it.
    /// </summary>
    private async Task<bool> WasRaisedAsync(AttentionKind kind, Guid paymentId, string refund, CancellationToken cancellationToken) =>
        (await context.AttentionItems.AsNoTracking().Where(item => item.Kind == kind && item.SubjectId == paymentId).ToListAsync(cancellationToken))
        .Any(item => item.Details.GetValueOrDefault(ReferenceDetail) == refund);

    private Task RaiseAsync(AttentionKind kind, Payment payment, ManagedRefund news, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var details = new Dictionary<string, string>
        {
            ["amount"] = $"{news.Amount.MinorUnits.ToString(CultureInfo.InvariantCulture)} {news.Amount.Currency}",
            [ReferenceDetail] = news.Id,
        };
        if (news.Reason is { } reason)
        {
            details["reason"] = reason;
        }

        return attention.RaiseAsync(kind, AuditSubjects.Payment, payment.Id, payment.CustomerId, details, now, cancellationToken);
    }

    [LoggerMessage(LogLevel.Warning, "The provider's refund {Refund} is not what is left of payment {PaymentId}")]
    private static partial void LogTooMuch(ILogger logger, string refund, Guid paymentId);
}

/// <summary>What a confirmed cancellation of a managed subscription gives back from one of its payments (SUB-41).</summary>
[OutboxMessage("provider.refund_canceled_subscription")]
public sealed record RefundCanceledSubscription(Guid SubscriptionId, Guid PaymentId, long Amount);

public sealed class CanceledSubscriptionRefunder(ITahsilDbContext context, Refunds refunds, Attention attention, BillingClock clock)
    : IOutboxMessageHandler<RefundCanceledSubscription>
{
    public async Task HandleAsync(RefundCanceledSubscription message, CancellationToken cancellationToken)
    {
        // Delivery is at least once: the cancellation's refund of the payment that exists ends here.
        if (await context.Refunds.AnyAsync(row => row.PaymentId == message.PaymentId && row.Reason == RefundReason.SubscriptionCanceled && row.Status != ModelRefundStatus.Failed, cancellationToken))
        {
            return;
        }

        var refunded = await refunds.CreateAsync(message.PaymentId, message.Amount, RefundReason.SubscriptionCanceled, $"Subscription {message.SubscriptionId} canceled", cancellationToken);
        if (refunded.IsFailure)
        {
            var customerId = await context.Payments.Where(payment => payment.Id == message.PaymentId).Select(payment => payment.CustomerId).SingleAsync(cancellationToken);
            await attention.RefundRefusedAsync(message.PaymentId, customerId, message.Amount, message.SubscriptionId, refunded.Error.Code, clock.GetUtcNow(), cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
