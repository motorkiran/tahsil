using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tahsil.Application.Common;
using Tahsil.Application.Invoices;
using Tahsil.Application.Payments;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Checkout;
using Tahsil.Domain.Common;
using Tahsil.Domain.Invoices;
using Tahsil.Domain.Money;
using Tahsil.Domain.Payments;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;
using ModelReason = Tahsil.Domain.Invoices.BillingReason;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// Records what merchants of record charge (INV-29 to INV-32, PAY-28): one invoice for each of their transactions, with
/// their numbers and amounts, and one payment for it whatever the number of attempts. A transaction may be told any
/// number of times, in any order.
/// </summary>
public sealed partial class ManagedInvoices(
    ITahsilDbContext context,
    IBillingLocks locks,
    ManagedSubscriptions subscriptions,
    IAuditLog audit,
    IOptions<BillingOptions> billing,
    BillingClock clock,
    ILogger<ManagedInvoices> logger)
{
    /// <summary>Applies a transaction; returns whether it belongs to something Tahsil sold.</summary>
    public async Task<bool> ApplyAsync(ProviderConnection connection, ManagedTransaction transaction, CancellationToken cancellationToken)
    {
        if (await FindAsync(connection.Id, transaction.Id, cancellationToken) is { } known)
        {
            await FollowAsync(known, transaction, cancellationToken);
            return true;
        }

        if (transaction.SubscriptionId is not { } reference || await subscriptions.FindAsync(connection.Id, reference, cancellationToken) is not { } subscriptionId)
        {
            // Sold outside Tahsil, or a checkout's, which its own payment records.
            return false;
        }

        if (transaction.Total == 0 || transaction.Status is not (ManagedTransactionStatus.Completed or ManagedTransactionStatus.PastDue))
        {
            return true;
        }

        Guid? meanwhile;
        await using (var unit = await context.BeginTransactionAsync(cancellationToken))
        {
            if (await subscriptions.LockAsync(subscriptionId, cancellationToken) is not { } pair)
            {
                return false;
            }

            meanwhile = await FindAsync(connection.Id, transaction.Id, cancellationToken);
            if (meanwhile is null)
            {
                await RecordAsync(connection, pair.Subscription, transaction, cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
            }

            await unit.CommitAsync(cancellationToken);
        }

        if (meanwhile is { } recorded)
        {
            await FollowAsync(recorded, transaction, cancellationToken);
        }

        return true;
    }

    /// <summary>
    /// The paid invoice of what a checkout sold (CHK-36), in the transaction that completes the session; none when
    /// nothing was charged, as for a trial.
    /// </summary>
    public async Task<Guid?> SellAsync(CheckoutSession session, Payment payment, ProviderConnection connection, ManagedTransaction transaction, Subscription? subscription, DateTimeOffset now, CancellationToken cancellationToken)
    {
        payment.KeepProviderData(DataOf(transaction), now);
        if (transaction.Total == 0)
        {
            return null;
        }

        var reason = session.Mode == CheckoutMode.Payment ? ModelReason.Checkout : ModelReason.SubscriptionCreate;
        var invoice = await CreateAsync(
            connection, payment.CustomerId, subscription?.Id, reason, transaction, session.Mode == CheckoutMode.Payment ? session.Metadata : Metadata.Empty, now, cancellationToken);
        payment.AttachInvoice(invoice.Id, now);
        invoice.SettleByProvider(transaction.Charged, now);
        subscription?.SetLatestInvoice(invoice.Id, now);
        var paid = InvoiceFinalizer.Details(invoice);
        paid["checkoutSessionId"] = session.Id;
        audit.Record(AuditActions.InvoicePaid, SubjectOf(invoice), paid, customerId: invoice.CustomerId);
        return invoice.Id;
    }

    private async Task<Guid?> FindAsync(Guid connectionId, string transactionId, CancellationToken cancellationToken) =>
        await context.Invoices.AsNoTracking()
            .Where(invoice => invoice.ConnectionId == connectionId && invoice.ProviderTransactionId == transactionId)
            .Select(invoice => (Guid?)invoice.Id)
            .SingleOrDefaultAsync(cancellationToken);

    /// <summary>The first news of a transaction the provider started: a renewal, or the charge of a change.</summary>
    private async Task RecordAsync(ProviderConnection connection, Subscription subscription, ManagedTransaction transaction, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var reason = transaction.Reason switch
        {
            ManagedTransactionReason.SubscriptionCreate => ModelReason.SubscriptionCreate,
            ManagedTransactionReason.SubscriptionUpdate => ModelReason.SubscriptionUpdate,
            ManagedTransactionReason.Checkout => ModelReason.Checkout,
            _ => ModelReason.SubscriptionCycle,
        };
        var invoice = await CreateAsync(connection, subscription.CustomerId, subscription.Id, reason, transaction, Metadata.Empty, now, cancellationToken);
        if (subscription.LatestInvoiceId is not { } latest
            || await context.Invoices.AsNoTracking().Where(row => row.Id == latest).Select(row => row.PeriodStart).SingleOrDefaultAsync(cancellationToken) is not { } start
            || transaction.PeriodStart is null
            || transaction.PeriodStart >= start)
        {
            subscription.SetLatestInvoice(invoice.Id, now);
        }

        if (transaction.Charged == 0)
        {
            // The provider's credit paid all of it.
            audit.Record(AuditActions.InvoicePaid, SubjectOf(invoice), InvoiceFinalizer.Details(invoice), customerId: invoice.CustomerId);
            return;
        }

        var payment = Payment.ForProvider(subscription.CustomerId, invoice.Id, connection.Id, transaction.Id, transaction.Charged, transaction.Currency, now);
        context.Payments.Add(payment);
        if (transaction.Status == ManagedTransactionStatus.Completed)
        {
            invoice.FollowProvider(transaction.VersionAt, LegalOf(transaction), transaction.FailedAttempts, now);
            Collect(invoice, payment, transaction, now);
        }
        else
        {
            Chase(invoice, payment, transaction, now);
        }
    }

    /// <summary>Later news of a transaction whose invoice exists.</summary>
    private async Task FollowAsync(Guid invoiceId, ManagedTransaction transaction, CancellationToken cancellationToken)
    {
        await using var unit = await context.BeginTransactionAsync(cancellationToken);
        var paymentId = await context.Payments.AsNoTracking()
            .Where(row => row.InvoiceId == invoiceId)
            .Select(row => (Guid?)row.Id)
            .SingleOrDefaultAsync(cancellationToken);
        if (paymentId is { } id)
        {
            await locks.LockPaymentAsync(id, cancellationToken);
        }

        await locks.LockInvoiceAsync(invoiceId, cancellationToken);
        var invoice = await context.Invoices.SingleAsync(row => row.Id == invoiceId, cancellationToken);
        var payment = paymentId is null ? null : await context.Payments.SingleAsync(row => row.Id == paymentId, cancellationToken);
        var now = clock.GetUtcNow();
        if (invoice.Status != InvoiceStatus.Open)
        {
            // Settled; a later version only adds the number, the fee and the card.
            if (transaction.VersionAt >= invoice.ProviderVersionAt)
            {
                invoice.FollowProvider(transaction.VersionAt, LegalOf(transaction), 0, now);
                payment?.KeepProviderData(DataOf(transaction), now);
            }
        }
        else if (transaction.VersionAt >= invoice.ProviderVersionAt)
        {
            switch (transaction.Status)
            {
                case ManagedTransactionStatus.Completed:
                    invoice.FollowProvider(transaction.VersionAt, LegalOf(transaction), transaction.FailedAttempts, now);
                    Collect(invoice, payment, transaction, now);
                    break;
                case ManagedTransactionStatus.PastDue when payment is not null:
                    Chase(invoice, payment, transaction, now);
                    break;
                case ManagedTransactionStatus.Canceled:
                    invoice.FollowProvider(transaction.VersionAt, LegalOf(transaction), transaction.FailedAttempts, now);
                    invoice.VoidByProvider(now);
                    audit.Record(AuditActions.InvoiceVoided, SubjectOf(invoice), InvoiceFinalizer.Details(invoice), customerId: invoice.CustomerId);
                    break;
            }
        }

        await context.SaveChangesAsync(cancellationToken);
        await unit.CommitAsync(cancellationToken);
    }

    /// <summary>The provider collected it: at once, or after attempts that failed, which is the normal course here (PAY-28).</summary>
    private void Collect(Invoice invoice, Payment? payment, ManagedTransaction transaction, DateTimeOffset now)
    {
        if (payment is not null && transaction.Charged > 0)
        {
            payment.ForgetFailure();
            payment.SetChargedAmount(transaction.Charged, now);
            payment.Succeed(transaction.Id, DataOf(transaction), null, now);
            PaymentOutcomes.Count(payment);
            audit.Record(AuditActions.PaymentSucceeded, AuditSubject.Of(AuditSubjects.Payment, payment.Id), PaymentOutcomes.Details(payment, late: false), Actor.System, payment.CustomerId);
        }

        if (invoice.SettleByProvider(transaction.Charged, now))
        {
            audit.Record(AuditActions.InvoicePaid, SubjectOf(invoice), InvoiceFinalizer.Details(invoice), customerId: invoice.CustomerId);
        }
    }

    /// <summary>The provider failed to collect it and goes on trying; Tahsil only tells (DUN-14).</summary>
    private void Chase(Invoice invoice, Payment payment, ManagedTransaction transaction, DateTimeOffset now)
    {
        if (invoice.FollowProvider(transaction.VersionAt, LegalOf(transaction), Math.Max(1, transaction.FailedAttempts), now) is not { } news || news == 0)
        {
            return;
        }

        var attempt = transaction.LastAttempt is { Succeeded: false } last ? last : null;
        var failure = PaymentOutcomes.Failure(attempt?.FailureCode ?? FailureCode.ProviderError) with { ProviderCode = attempt?.ProviderFailureCode };
        if (!payment.RecordProviderAttempt(failure, now))
        {
            return;
        }

        payment.KeepProviderData(DataOf(transaction), now);
        PaymentOutcomes.Count(payment);
        audit.Record(AuditActions.PaymentFailed, AuditSubject.Of(AuditSubjects.Payment, payment.Id), PaymentOutcomes.Details(payment, late: false), Actor.System, payment.CustomerId);
        for (var number = invoice.AttemptCount - news + 1; number <= invoice.AttemptCount; number++)
        {
            // Only the last attempt's reason is known when several are told at once.
            var isLast = number == invoice.AttemptCount;
            audit.Record(AuditActions.InvoicePaymentFailed, SubjectOf(invoice), new Dictionary<string, object?>
            {
                ["number"] = invoice.DisplayNumber,
                ["issuedBy"] = InvoiceFinalizer.Wire(invoice.IssuedBy),
                ["amountDue"] = invoice.AmountDue,
                ["currency"] = invoice.Currency,
                ["failureCode"] = isLast ? payment.FailureCode : null,
                ["failureCategory"] = isLast ? payment.FailureCategory : null,
                ["attempt"] = number,
                ["nextAttemptAt"] = null,
            }, customerId: invoice.CustomerId);
        }
    }

    private async Task<Invoice> CreateAsync(
        ProviderConnection connection, Guid customerId, Guid? subscriptionId, ModelReason reason, ManagedTransaction transaction, IReadOnlyDictionary<string, string> metadata, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (!AddsUp(transaction))
        {
            // The provider's document counts, right or wrong (INV-31).
            LogDoesNotAddUp(logger, transaction.Id, connection.Key);
        }

        var priceIds = transaction.Lines.Where(line => line.PriceId is not null).Select(line => line.PriceId!.Value).Distinct().ToList();
        var products = await context.Prices.AsNoTracking()
            .Where(price => priceIds.Contains(price.Id))
            .ToDictionaryAsync(price => price.Id, price => price.ProductId, cancellationToken);
        var customer = await context.Customers.AsNoTracking().SingleAsync(row => row.Id == customerId, cancellationToken);
        var invoice = Invoice.Record(
            customerId,
            subscriptionId,
            new ProviderInvoice
            {
                ConnectionId = connection.Id,
                TransactionId = transaction.Id,
                Reason = reason,
                Currency = transaction.Currency,
                Lines = [.. transaction.Lines.Select(line => LineOf(line, products))],
                Subtotal = transaction.Subtotal,
                Discount = transaction.Discount,
                Tax = transaction.Tax,
                Total = transaction.Total,
                Credit = transaction.Credit,
                Period = transaction is { PeriodStart: { } start, PeriodEnd: { } end } && end > start ? new BillingPeriod(start, end) : null,
                Legal = LegalOf(transaction),
                VersionAt = transaction.VersionAt,
            },
            new CustomerSnapshot(customer.Name, customer.Email, customer.Type, customer.TaxOffice, customer.Address, customer.Phone, customer.Locale),
            metadata,
            now);
        context.Invoices.Add(invoice);
        audit.Record(AuditActions.InvoiceFinalized, SubjectOf(invoice), InvoiceFinalizer.Details(invoice), customerId: customerId);
        return invoice;
    }

    private static ProviderInvoiceLine LineOf(ManagedTransactionLine line, Dictionary<Guid, Guid> products)
    {
        Guid? product = line.PriceId is { } price && products.TryGetValue(price, out var found) ? found : null;
        return new ProviderInvoiceLine(
            line.Proration ? InvoiceLineType.Proration : line.Recurring ? InvoiceLineType.Subscription : InvoiceLineType.OneTime,
            line.Name,
            line.Quantity,
            line.Subtotal,
            line.Discount,
            line.Tax,
            line.Total,
            line.TaxPercentage,
            product is null ? null : line.PriceId,
            product);
    }

    private static bool AddsUp(ManagedTransaction transaction) =>
        transaction.Total == transaction.Subtotal - transaction.Discount + transaction.Tax
        && transaction.Lines.Sum(line => line.Total) == transaction.Total
        && transaction.Lines.Sum(line => line.Tax) == transaction.Tax;

    private LegalInvoice? LegalOf(ManagedTransaction transaction) => transaction.InvoiceNumber is { } number
        ? new LegalInvoice(number, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(transaction.BilledAt ?? transaction.CreatedAt, billing.Value.Zone).Date), null)
        : null;

    /// <summary>What the payment keeps of a transaction: the fee and the earnings (INV-36), and the card that paid.</summary>
    private static Dictionary<string, string> DataOf(ManagedTransaction transaction)
    {
        var data = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string key, string? value)
        {
            if (value is not null)
            {
                data[key] = value;
            }
        }

        Add(ProviderDataKeys.Fee, transaction.Fee?.ToString(CultureInfo.InvariantCulture));
        Add(ProviderDataKeys.Earnings, transaction.Earnings?.ToString(CultureInfo.InvariantCulture));
        Add(ProviderDataKeys.CardBrand, transaction.LastAttempt?.CardBrand);
        Add(ProviderDataKeys.CardLast4, transaction.LastAttempt?.CardLast4);
        return data;
    }

    private static AuditSubject SubjectOf(Invoice invoice) => AuditSubject.Of(AuditSubjects.Invoice, invoice.Id);

    [LoggerMessage(LogLevel.Warning, "The amounts of transaction {Transaction} of connection {Connection} do not add up; the invoice has them as the provider says")]
    private static partial void LogDoesNotAddUp(ILogger logger, string transaction, string connection);
}

/// <summary>What payments collected by a merchant of record keep in their provider data, in the same words for every provider.</summary>
public static class ProviderDataKeys
{
    public const string Fee = "fee";
    public const string Earnings = "earnings";
    public const string CardBrand = "card_brand";
    public const string CardLast4 = "card_last4";
}
