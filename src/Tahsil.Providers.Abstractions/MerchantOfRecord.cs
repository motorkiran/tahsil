using System.Diagnostics.CodeAnalysis;

namespace Tahsil.Providers.Abstractions;

/// <summary>
/// What a merchant of record does beyond taking payments (ADP-19, ADP-20): it buys from the merchant, sells to the
/// customer, decides the tax, issues the invoice and renews the subscription. The engine asks it for changes and
/// follows what it says. An adapter implements this exactly when its capabilities say
/// <see cref="ProviderCapabilities.MerchantOfRecord"/>.
/// </summary>
public interface IMerchantOfRecord
{
    Task<ManagedResult<ManagedSubscription>> GetSubscriptionAsync(ProviderContext context, string subscription, CancellationToken cancellationToken);

    /// <summary>The subscription's transactions and refunds that were made or changed since an instant, oldest first; older ones may be among them.</summary>
    Task<ManagedResult<ManagedHistory>> GetHistoryAsync(ProviderContext context, string subscription, DateTimeOffset since, CancellationToken cancellationToken);

    Task<ManagedResult<ManagedSubscription>> CancelAsync(ProviderContext context, string subscription, bool atPeriodEnd, CancellationToken cancellationToken);

    /// <summary>Takes back a cancellation planned for the period end.</summary>
    Task<ManagedResult<ManagedSubscription>> KeepAsync(ProviderContext context, string subscription, CancellationToken cancellationToken);

    Task<ManagedResult<ManagedPreview>> PreviewChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken);

    /// <summary>What the next renewal will charge, as things stand.</summary>
    Task<ManagedResult<ManagedPreview>> PreviewRenewalAsync(ProviderContext context, string subscription, CancellationToken cancellationToken);

    Task<ManagedResult<ManagedSubscription>> ChangeAsync(ProviderContext context, ManagedChange change, CancellationToken cancellationToken);

    /// <summary>Moves the trial's end, or ends the trial now when there is no instant.</summary>
    Task<ManagedResult<ManagedSubscription>> ChangeTrialEndAsync(ProviderContext context, string subscription, DateTimeOffset? endsAt, CancellationToken cancellationToken);

    /// <summary>What a page shows so that the customer gives the provider a new card, which may also pay what is overdue.</summary>
    Task<ManagedResult<Presentation>> StartCardUpdateAsync(ProviderContext context, string subscription, Uri returnUrl, string locale, CancellationToken cancellationToken);

    /// <summary>A short-lived address of the invoice the provider issued.</summary>
    Task<ManagedResult<Uri>> GetInvoiceDocumentAsync(ProviderContext context, string transaction, CancellationToken cancellationToken);

    /// <summary>Makes sure an unpaid payment can no longer be paid, or says how it ended.</summary>
    Task<PaymentOutcome> CancelPaymentAsync(ProviderContext context, PaymentQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Gives the provider's customer the email and name Tahsil has; returns the provider's customer. Refused with
    /// <see cref="ManagedRefusal.Conflict"/> for one that was not made for this customer.
    /// </summary>
    Task<ManagedResult<string>> UpdateCustomerAsync(ProviderContext context, string providerCustomer, CustomerInfo customer, CancellationToken cancellationToken);

    /// <summary>The public page the provider's own links open (CHK-38).</summary>
    Presentation PaymentLinkPage(ProviderContext context, string locale);

    /// <summary>The query of <see cref="PaymentLinkPage"/>'s address that opens a transaction, such as <c>_ptxn=txn_…</c>.</summary>
    string PaymentLinkQuery(string transaction);
}

/// <summary>Who sells and invoices for a merchant of record, as hosted pages name it (CHK-35).</summary>
/// <param name="Name">The seller's name, such as <c>Paddle.com</c>.</param>
/// <param name="TermsUrl">The terms the customer buys under.</param>
/// <param name="PrivacyUrl">The seller's privacy notice.</param>
public sealed record SellerInfo(string Name, Uri TermsUrl, Uri PrivacyUrl);

/// <summary>Whether a price contains its tax, as the merchant set it; the provider decides the rate.</summary>
public enum TaxBehavior
{
    /// <summary>The price has no tax rate; the provider's own setting counts.</summary>
    Unspecified,
    Inclusive,
    Exclusive,
}

public enum SaleIntervalUnit
{
    Day,
    Week,
    Month,
    Year,
}

public sealed record SaleInterval(SaleIntervalUnit Unit, int Count);

/// <summary>One thing sold through a merchant of record (ADP-21).</summary>
public sealed record SaleLine
{
    /// <summary>The Tahsil price, which the provider keeps with the line and gives back.</summary>
    public required Guid PriceId { get; init; }

    public string? PriceKey { get; init; }

    /// <summary>The price's name or its recurrence, in the customer's language.</summary>
    public required string PriceName { get; init; }

    public required string ProductName { get; init; }

    public string? ProductDescription { get; init; }

    public IReadOnlyDictionary<string, string> ProductMetadata { get; init; } = new Dictionary<string, string>();

    public required int Quantity { get; init; }

    /// <summary>The amount of one unit in minor units; none when the line's amount is not a whole amount per unit.</summary>
    public long? UnitAmount { get; init; }

    /// <summary>The amount of the whole line in minor units.</summary>
    public required long Amount { get; init; }

    public TaxBehavior Tax { get; init; }

    /// <summary>How often the line is billed; none for one-time prices.</summary>
    public SaleInterval? Interval { get; init; }
}

/// <summary>What a customer buys from a merchant of record.</summary>
/// <param name="Lines">The things sold.</param>
/// <param name="TrialDays">How many days the recurring lines are free at first; none without a trial.</param>
public sealed record Sale(IReadOnlyList<SaleLine> Lines, int? TrialDays = null);

/// <summary>How a change of a running subscription is charged (SUB-20).</summary>
public enum ManagedProration
{
    /// <summary>The difference is charged now, or the whole change is refused.</summary>
    AlwaysInvoice,

    /// <summary>The difference joins the next renewal.</summary>
    CreateProrations,

    /// <summary>Nothing is charged for the time left; the next renewal has the new price.</summary>
    None,
}

/// <summary>New items for a subscription the provider runs.</summary>
public sealed record ManagedChange
{
    public required string Subscription { get; init; }

    public required string Currency { get; init; }

    public required IReadOnlyList<SaleLine> Lines { get; init; }

    public required ManagedProration Proration { get; init; }
}

public enum ManagedRefusal
{
    /// <summary>The change needed a payment that was declined; nothing changed.</summary>
    PaymentDeclined,

    /// <summary>The provider is busy with the subscription, or something about it is still open; try again later.</summary>
    Locked,

    /// <summary>The subscription's status does not allow it.</summary>
    InvalidState,
    NotFound,

    /// <summary>Another of the provider's objects is in the way, such as a customer with the same email.</summary>
    Conflict,

    /// <summary>Nothing happened; try again later.</summary>
    Unavailable,

    /// <summary>It may have happened (ADP-4).</summary>
    Unknown,
    Other,
}

/// <summary>What a merchant of record answered: a value, or why there is none, with the provider's code and message.</summary>
public sealed record ManagedResult<T>
    where T : class
{
    internal ManagedResult(T? value, ManagedRefusal? refusal, string? code, string? message)
    {
        Value = value;
        Refusal = refusal;
        Code = code;
        Message = message;
    }

    public T? Value { get; }

    public ManagedRefusal? Refusal { get; }

    public string? Code { get; }

    public string? Message { get; }

    [MemberNotNullWhen(true, nameof(Value))]
    [MemberNotNullWhen(false, nameof(Refusal))]
    public bool IsOk => Value is not null;

    /// <summary>The same refusal for another kind of value.</summary>
    public ManagedResult<TOther> As<TOther>()
        where TOther : class =>
        ManagedResult.Refused<TOther>(Refusal ?? throw new InvalidOperationException("An answer with a value is not a refusal."), Code, Message);
}

public static class ManagedResult
{
    public static ManagedResult<T> Ok<T>(T value)
        where T : class =>
        new(value, null, null, null);

    public static ManagedResult<T> Refused<T>(ManagedRefusal refusal, string? code = null, string? message = null)
        where T : class =>
        new(null, refusal, code, message);
}

public enum ManagedSubscriptionStatus
{
    Trialing,
    Active,
    PastDue,
    Paused,
    Canceled,
}

/// <summary>An item of a subscription as the provider has it.</summary>
/// <param name="PriceId">The Tahsil price; none for an item added at the provider.</param>
/// <param name="Quantity">The quantity in Tahsil's terms.</param>
/// <param name="Name">What the provider calls it.</param>
public sealed record ManagedItem(Guid? PriceId, int Quantity, string? Name);

/// <summary>
/// A subscription as the provider has it at <see cref="VersionAt"/> (ADP-22, ADP-23): a complete picture that is
/// compared with Tahsil's record, never a step to repeat.
/// </summary>
public sealed record ManagedSubscription
{
    public required string Id { get; init; }

    public string? ProviderCustomer { get; init; }

    public required ManagedSubscriptionStatus Status { get; init; }

    /// <summary>The time of this version on the provider's clock; a later one replaces an earlier one.</summary>
    public required DateTimeOffset VersionAt { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    public DateTimeOffset? PeriodStart { get; init; }

    public DateTimeOffset? PeriodEnd { get; init; }

    public DateTimeOffset? TrialStart { get; init; }

    public DateTimeOffset? TrialEnd { get; init; }

    /// <summary>When a planned cancellation takes effect.</summary>
    public DateTimeOffset? CancelAt { get; init; }

    public DateTimeOffset? CanceledAt { get; init; }

    public IReadOnlyList<ManagedItem> Items { get; init; } = [];
}

public enum ManagedTransactionStatus
{
    /// <summary>Not paid yet, and not failed for good either.</summary>
    Open,
    Completed,
    PastDue,
    Canceled,
}

/// <summary>Why the provider charged.</summary>
public enum ManagedTransactionReason
{
    /// <summary>A purchase without a subscription.</summary>
    Checkout,
    SubscriptionCreate,
    SubscriptionCycle,
    SubscriptionUpdate,
}

/// <summary>A line of the provider's transaction, with the provider's amounts in minor units.</summary>
public sealed record ManagedTransactionLine
{
    /// <summary>The Tahsil price; none for a line added at the provider.</summary>
    public Guid? PriceId { get; init; }

    public required string Name { get; init; }

    public required int Quantity { get; init; }

    public bool Recurring { get; init; }

    public bool Proration { get; init; }

    public decimal? TaxPercentage { get; init; }

    /// <summary>Before discount and tax.</summary>
    public required long Subtotal { get; init; }

    public long Discount { get; init; }

    public long Tax { get; init; }

    public required long Total { get; init; }
}

/// <summary>The last attempt to pay a transaction.</summary>
public sealed record ManagedAttempt
{
    public bool Succeeded { get; init; }

    public DateTimeOffset? At { get; init; }

    public FailureCode? FailureCode { get; init; }

    public string? ProviderFailureCode { get; init; }

    public string? CardBrand { get; init; }

    public string? CardLast4 { get; init; }

    public int? CardExpMonth { get; init; }

    public int? CardExpYear { get; init; }
}

/// <summary>A charge as the provider has it at <see cref="VersionAt"/> (ADP-22, ADP-23), with the amounts it decided.</summary>
public sealed record ManagedTransaction
{
    public required string Id { get; init; }

    public string? SubscriptionId { get; init; }

    public required ManagedTransactionStatus Status { get; init; }

    public required ManagedTransactionReason Reason { get; init; }

    public required DateTimeOffset VersionAt { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public string? InvoiceNumber { get; init; }

    public DateTimeOffset? BilledAt { get; init; }

    public DateTimeOffset? PeriodStart { get; init; }

    public DateTimeOffset? PeriodEnd { get; init; }

    public required string Currency { get; init; }

    public long Subtotal { get; init; }

    public long Discount { get; init; }

    public long Tax { get; init; }

    public long Total { get; init; }

    /// <summary>Credit of the customer at the provider that paid part of the total.</summary>
    public long Credit { get; init; }

    /// <summary>What was, or is to be, charged: the total less the credit.</summary>
    public long Charged { get; init; }

    /// <summary>The provider's fee, once known.</summary>
    public long? Fee { get; init; }

    /// <summary>What the merchant earns, once known.</summary>
    public long? Earnings { get; init; }

    public IReadOnlyList<ManagedTransactionLine> Lines { get; init; } = [];

    public ManagedAttempt? LastAttempt { get; init; }

    /// <summary>How many attempts to pay it have failed.</summary>
    public int FailedAttempts { get; init; }
}

public enum ProviderRefundKind
{
    Refund,
    Chargeback,

    /// <summary>A chargeback the provider won back.</summary>
    ChargebackReversed,
}

/// <summary>Money a merchant of record gave back without being asked by Tahsil (ADP-24, PAY-30).</summary>
public sealed record ManagedRefund
{
    /// <summary>The provider's ID of the refund.</summary>
    public required string Id { get; init; }

    public required string TransactionId { get; init; }

    public string? SubscriptionId { get; init; }

    public required ProviderRefundKind Kind { get; init; }

    public required RefundStatus Status { get; init; }

    public required Amount Amount { get; init; }

    public string? Reason { get; init; }

    /// <summary>Tahsil's reference when Tahsil asked for it, so that it is applied to that refund instead.</summary>
    public string? Reference { get; init; }
}

/// <summary>What happened to a subscription's money since an instant, oldest first.</summary>
public sealed record ManagedHistory(IReadOnlyList<ManagedTransaction> Transactions, IReadOnlyList<ManagedRefund> Refunds);

/// <summary>What the provider would charge (SUB-44).</summary>
public sealed record ManagedPreview
{
    /// <summary>What is charged now; none when nothing is.</summary>
    public ManagedTransaction? Immediate { get; init; }

    /// <summary>The next renewal after the change.</summary>
    public ManagedTransaction? Next { get; init; }

    /// <summary>Credit the change leaves with the provider for later charges, in minor units.</summary>
    public long Credit { get; init; }

    public DateTimeOffset? NextBilledAt { get; init; }
}
