using System.Text.Json;
using System.Text.RegularExpressions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>Paddle's transactions, subscriptions and adjustments as Tahsil reads them (PDL-22, PDL-23).</summary>
internal static partial class PaddleReader
{
    /// <summary>Origins of a customer's own checkout; everything else is Paddle billing a subscription.</summary>
    public static bool IsCheckout(JsonElement transaction) => transaction.TextAt("origin") is "api" or "web";

    public static bool HasRecurringItem(JsonElement transaction) => transaction.ArrayAt("items").Any(item => item.PropertyAt("price", "billing_cycle") is not null);

    /// <summary>
    /// A transaction as a complete picture; none for one that only changed a card, which charges nothing: an overdue
    /// transaction paid with the new card keeps its own origin.
    /// </summary>
    public static ManagedTransaction? Transaction(JsonElement data)
    {
        if (data.TextAt("id") is not { } id || data.TextAt("currency_code") is not { } currency || data.DateTimeAt("created_at") is not { } created
            || data.TextAt("origin") == "subscription_payment_method_change")
        {
            return null;
        }

        var payments = data.ArrayAt("payments").ToList();
        return new ManagedTransaction
        {
            Id = id,
            SubscriptionId = data.TextAt("subscription_id"),
            Status = data.TextAt("status") switch
            {
                "completed" => ManagedTransactionStatus.Completed,
                "past_due" => ManagedTransactionStatus.PastDue,
                "canceled" => ManagedTransactionStatus.Canceled,
                _ => ManagedTransactionStatus.Open,
            },
            Reason = data.TextAt("origin") switch
            {
                "api" or "web" => HasRecurringItem(data) ? ManagedTransactionReason.SubscriptionCreate : ManagedTransactionReason.Checkout,
                "subscription_recurring" => ManagedTransactionReason.SubscriptionCycle,
                _ => ManagedTransactionReason.SubscriptionUpdate,
            },
            VersionAt = data.DateTimeAt("updated_at") ?? created,
            CreatedAt = created,
            Currency = currency,
            InvoiceNumber = data.TextAt("invoice_number"),
            BilledAt = data.DateTimeAt("billed_at"),
            LastAttempt = payments.Count > 0 ? Attempt(payments[0]) : null,
            FailedAttempts = payments.Count(payment => payment.TextAt("status") == "error"),
        }.With(data, Prices(data));
    }

    /// <summary>A charge that a preview describes; it has no ID and no payments.</summary>
    public static ManagedTransaction? Preview(JsonElement subscription, string property, ManagedTransactionReason reason, DateTimeOffset now) =>
        subscription.PropertyAt(property) is { } preview && subscription.TextAt("currency_code") is { } currency
            ? new ManagedTransaction
            {
                Id = string.Empty,
                Status = ManagedTransactionStatus.Open,
                Reason = reason,
                VersionAt = now,
                CreatedAt = now,
                Currency = currency,
            }.With(preview, Prices(subscription))
            : null;

    public static ManagedSubscription? Subscription(JsonElement data)
    {
        if (data.TextAt("id") is not { } id || data.DateTimeAt("updated_at") is not { } version)
        {
            return null;
        }

        ManagedSubscriptionStatus? status = data.TextAt("status") switch
        {
            "trialing" => ManagedSubscriptionStatus.Trialing,
            "active" => ManagedSubscriptionStatus.Active,
            "past_due" => ManagedSubscriptionStatus.PastDue,
            "paused" => ManagedSubscriptionStatus.Paused,
            "canceled" => ManagedSubscriptionStatus.Canceled,
            _ => null,
        };
        if (status is null)
        {
            return null;
        }

        var items = data.ArrayAt("items").ToList();
        var trial = items.Select(item => item.PropertyAt("trial_dates")).FirstOrDefault(dates => dates is not null);
        return new ManagedSubscription
        {
            Id = id,
            ProviderCustomer = data.TextAt("customer_id"),
            Status = status.Value,
            VersionAt = version,
            StartedAt = data.DateTimeAt("started_at"),
            PeriodStart = data.DateTimeAt("current_billing_period", "starts_at"),
            PeriodEnd = data.DateTimeAt("current_billing_period", "ends_at"),
            TrialStart = trial?.DateTimeAt("starts_at"),
            TrialEnd = trial?.DateTimeAt("ends_at"),
            CancelAt = data.TextAt("scheduled_change", "action") == "cancel" ? data.DateTimeAt("scheduled_change", "effective_at") : null,
            CanceledAt = data.DateTimeAt("canceled_at"),
            Items =
            [
                .. items.Select(item => new ManagedItem(
                    item.PropertyAt("price") is { } price ? PaddleItems.PriceOf(price) : null,
                    PaddleItems.QuantityOf(item.PropertyAt("price"), item.Int64At("quantity")),
                    Name(item.TextAt("product", "name"), item.TextAt("price", "name")))),
            ],
        };
    }

    /// <summary>
    /// Money given back to the customer; none for credits, warnings and the reversals of those, which move no money of a
    /// payment.
    /// </summary>
    public static ManagedRefund? Refund(JsonElement data)
    {
        ProviderRefundKind? kind = data.TextAt("action") switch
        {
            "refund" => ProviderRefundKind.Refund,
            "chargeback" => ProviderRefundKind.Chargeback,
            "chargeback_reverse" => ProviderRefundKind.ChargebackReversed,
            _ => null,
        };
        if (kind is null || data.TextAt("id") is not { } id || data.TextAt("transaction_id") is not { } transaction
            || data.TextAt("currency_code") is not { } currency || data.Int64At("totals", "total") is not { } total)
        {
            return null;
        }

        var reason = data.TextAt("reason");
        return new ManagedRefund
        {
            Id = id,
            TransactionId = transaction,
            SubscriptionId = data.TextAt("subscription_id"),
            Kind = kind.Value,
            Status = Status(data),
            Amount = PaddleMoney.Amount(Math.Abs(total), currency),
            Reason = reason is null ? null : ReferencePattern.Replace(reason, string.Empty).Trim(),
            Reference = ReferenceOf(reason),
        };
    }

    /// <summary>Tahsil's reference in an adjustment's reason, the only place Paddle keeps it (PDL-16).</summary>
    public static string? ReferenceOf(string? reason) => reason is not null && ReferencePattern.Match(reason) is { Success: true } match ? match.Groups[1].Value : null;

    public static RefundOutcome RefundOutcome(JsonElement adjustment)
    {
        var status = Status(adjustment);
        return new RefundOutcome
        {
            Status = status,
            ProviderRefundId = adjustment.TextAt("id"),
            FailureCode = status == RefundStatus.Failed ? "provider_error" : null,
            FailureMessage = status == RefundStatus.Failed ? "Paddle rejected the refund." : null,
        };
    }

    /// <summary>Text of an element that may be missing, as the default of a search is.</summary>
    public static string? TextAtOrNull(this JsonElement element, params ReadOnlySpan<string> path) => element.ValueKind == JsonValueKind.Undefined ? null : element.TextAt(path);

    [GeneratedRegex(@"\[tahsil:([0-9a-f]{32})\]", RegexOptions.CultureInvariant)]
    private static partial Regex ReferencePattern { get; }

    private static RefundStatus Status(JsonElement adjustment) => adjustment.TextAt("status") switch
    {
        "pending_approval" => RefundStatus.Pending,
        "rejected" => RefundStatus.Failed,
        // A reversed chargeback was one: its reversal is an adjustment of its own.
        "approved" or "reversed" => RefundStatus.Succeeded,
        _ => RefundStatus.Unknown,
    };

    private static ManagedTransaction With(this ManagedTransaction transaction, JsonElement source, Dictionary<string, JsonElement> prices) => transaction with
    {
        PeriodStart = source.DateTimeAt("billing_period", "starts_at"),
        PeriodEnd = source.DateTimeAt("billing_period", "ends_at"),
        Subtotal = Total(source, "subtotal"),
        Discount = Total(source, "discount"),
        Tax = Total(source, "tax"),
        Total = Total(source, "total"),
        Credit = Total(source, "credit"),
        Charged = Total(source, "grand_total"),
        Fee = source.Int64At("details", "totals", "fee"),
        Earnings = source.Int64At("details", "totals", "earnings"),
        Lines = [.. source.ArrayAt("details", "line_items").Select(line => Line(line, prices))],
    };

    private static long Total(JsonElement source, string name) => source.Int64At("details", "totals", name) ?? 0;

    private static ManagedTransactionLine Line(JsonElement line, Dictionary<string, JsonElement> prices)
    {
        JsonElement? price = line.TextAt("price_id") is { } id && prices.TryGetValue(id, out var known) ? known : null;
        return new ManagedTransactionLine
        {
            PriceId = price is { } own ? PaddleItems.PriceOf(own) : null,
            Name = Name(line.TextAt("product", "name"), price?.TextAt("name")) ?? "Paddle",
            Quantity = PaddleItems.QuantityOf(price, line.Int64At("quantity")),
            Recurring = price?.PropertyAt("billing_cycle") is not null,
            Proration = line.PropertyAt("proration") is not null,
            TaxPercentage = line.DecimalAt("tax_rate") * 100,
            Subtotal = line.Int64At("totals", "subtotal") ?? 0,
            Discount = line.Int64At("totals", "discount") ?? 0,
            Tax = line.Int64At("totals", "tax") ?? 0,
            Total = line.Int64At("totals", "total") ?? 0,
        };
    }

    /// <summary>The prices of the items by Paddle's ID: only they carry Tahsil's custom data.</summary>
    private static Dictionary<string, JsonElement> Prices(JsonElement data)
    {
        var prices = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in data.ArrayAt("items"))
        {
            if (item.PropertyAt("price") is { } price && price.TextAt("id") is { } id)
            {
                prices[id] = price;
            }
        }

        return prices;
    }

    private static string? Name(string? product, string? price) => (product, price) switch
    {
        (null, _) => price,
        (_, null) => product,
        _ => $"{product} ({price})",
    };

    private static ManagedAttempt Attempt(JsonElement payment)
    {
        var failed = payment.TextAt("status") == "error";
        var code = payment.TextAt("error_code");
        return new ManagedAttempt
        {
            Succeeded = payment.TextAt("status") == "captured",
            At = payment.DateTimeAt("captured_at") ?? payment.DateTimeAt("created_at"),
            FailureCode = failed ? PaddleFailures.Payment(code) : null,
            ProviderFailureCode = failed ? code : null,
            CardBrand = payment.TextAt("method_details", "card", "type"),
            CardLast4 = payment.TextAt("method_details", "card", "last4"),
            CardExpMonth = (int?)payment.Int64At("method_details", "card", "expiry_month"),
            CardExpYear = (int?)payment.Int64At("method_details", "card", "expiry_year"),
        };
    }
}
