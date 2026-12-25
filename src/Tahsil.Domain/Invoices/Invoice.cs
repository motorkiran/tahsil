using Tahsil.Domain.Common;
using Tahsil.Domain.Customers;
using Tahsil.Domain.Money;

namespace Tahsil.Domain.Invoices;

/// <summary>The customer's billing details at finalization (CUS-6); the tax ID is kept encrypted beside it.</summary>
public sealed record CustomerSnapshot(string? Name, string? Email, CustomerType Type, string? TaxOffice, CustomerAddress? Address, string? Phone, string Locale);

/// <summary>The legal e-Arşiv or e-Fatura document the application issued for the invoice (INV-23).</summary>
public sealed record LegalInvoice(string Number, DateOnly? Date, string? Url);

/// <summary>A line as it joins a draft: what it is, its amount before discounts, and its tax rate.</summary>
public sealed record InvoiceLineDraft(
    InvoiceLineType Type,
    string Description,
    decimal Quantity,
    long Amount,
    decimal? UnitAmountDecimal = null,
    Guid? PriceId = null,
    Guid? PendingItemId = null,
    Guid? TaxRateId = null,
    TaxRateSnapshot? Tax = null,
    bool IsDiscountable = true,
    DateTimeOffset? PeriodStart = null,
    DateTimeOffset? PeriodEnd = null,
    Guid? ProductId = null);

/// <summary>
/// The coupon a draft is discounted by, as it was when applied: a subscription's discount (with its ID), or a coupon
/// chosen for a manual invoice, whose discount is created and counted at finalization (CPN-9, CPN-13). Without product
/// IDs, it applies to every discountable line.
/// </summary>
public sealed record InvoiceDiscount(
    Guid? DiscountId,
    Guid CouponId,
    Guid? PromotionCodeId,
    string Name,
    decimal? PercentOff,
    long? AmountOff,
    string? Currency,
    IReadOnlyList<Guid>? ProductIds);

/// <summary>What finalization decided (INV-8): the number, the snapshot and what the balance did.</summary>
/// <param name="Number">The invoice number (INV-9).</param>
/// <param name="Snapshot">The customer's billing details.</param>
/// <param name="EncryptTaxId">Encrypts the customer's tax ID for this invoice, when there is one.</param>
/// <param name="Balance">The balance application (MNY-22, MNY-23).</param>
/// <param name="DueDate">For <see cref="CollectionMethod.SendInvoice"/>: the end of the due day.</param>
public sealed record InvoiceFinalization(string Number, CustomerSnapshot Snapshot, Func<Guid, byte[]>? EncryptTaxId, BalanceOutcome Balance, DateTimeOffset? DueDate);

/// <summary>A line of an invoice a provider issued, with the provider's own amounts (INV-31).</summary>
public sealed record ProviderInvoiceLine(
    InvoiceLineType Type, string Description, int Quantity, long Amount, long Discount, long Tax, long Total, decimal? TaxPercentage, Guid? PriceId = null, Guid? ProductId = null);

/// <summary>A charge of a merchant of record as its invoice says it (INV-29 to INV-32): copied, never computed.</summary>
public sealed record ProviderInvoice
{
    public required Guid ConnectionId { get; init; }

    /// <summary>The provider's transaction, which has one invoice (DOM-22).</summary>
    public required string TransactionId { get; init; }

    public required BillingReason Reason { get; init; }

    public required string Currency { get; init; }

    public required IReadOnlyList<ProviderInvoiceLine> Lines { get; init; }

    public required long Subtotal { get; init; }

    public long Discount { get; init; }

    public long Tax { get; init; }

    public required long Total { get; init; }

    /// <summary>The provider's credit that paid part of the total; Tahsil's customer balance has no part in it.</summary>
    public long Credit { get; init; }

    public BillingPeriod? Period { get; init; }

    public LegalInvoice? Legal { get; init; }

    /// <summary>The version of the transaction, on the provider's clock.</summary>
    public required DateTimeOffset VersionAt { get; init; }
}

/// <summary>
/// What a customer owes, why, with discounts and tax (INV §2). A draft's lines and terms change freely and its totals
/// follow them (INV-4); finalization freezes everything but the amounts paid and refunded (DOM-14), and <c>paid</c>
/// and <c>void</c> are terminal (DOM-15).
/// </summary>
public sealed class Invoice : AggregateRoot
{
    public const int NumberMaxLength = 32;
    public const int MemoMaxLength = 1000;
    public const int MaxDaysUntilDue = 365;

    private readonly List<InvoiceLine> _lines = [];

    private Invoice()
    {
    }

    public Guid Id { get; private init; }

    public string? Number { get; private set; }

    public Guid CustomerId { get; private init; }

    public Guid? SubscriptionId { get; private init; }

    public InvoiceStatus Status { get; private set; }

    public BillingReason BillingReason { get; private init; }

    public CollectionMethod CollectionMethod { get; private set; }

    public int? DaysUntilDue { get; private set; }

    public string Currency { get; private init; } = string.Empty;

    public DateTimeOffset? PeriodStart { get; private set; }

    public DateTimeOffset? PeriodEnd { get; private set; }

    public long Subtotal { get; private set; }

    public long DiscountTotal { get; private set; }

    /// <summary>The coupon the invoice is discounted by, if any.</summary>
    public InvoiceDiscount? Discount { get; private set; }

    public long TaxTotal { get; private set; }

    public long TotalExcludingTax { get; private set; }

    public long Total { get; private set; }

    /// <summary>The balance applied at finalization: positive when credit was spent, negative when a debt joined.</summary>
    public long AppliedBalance { get; private set; }

    public long AmountDue { get; private set; }

    public long AmountPaid { get; private set; }

    public long AmountRemaining { get; private set; }

    public long AmountRefunded { get; private set; }

    public DateTimeOffset? DueDate { get; private set; }

    public bool AutoAdvance { get; private set; }

    public DateTimeOffset? FinalizeAt { get; private set; }

    public DateTimeOffset? NextPaymentAttemptAt { get; private set; }

    public int AttemptCount { get; private set; }

    /// <summary>The first customer failure of an automatic payment; the retry schedule counts from it (DUN-1).</summary>
    public DateTimeOffset? DunningStartedAt { get; private set; }

    /// <summary>When the final action runs if the invoice is still unpaid (DUN-6).</summary>
    public DateTimeOffset? DunningDeadlineAt { get; private set; }

    /// <summary>When the final action ran, or dunning stopped for good.</summary>
    public DateTimeOffset? DunningEndedAt { get; private set; }

    /// <summary>Since when automatic payments have failed for the merchant's or provider's reasons only (DUN-7).</summary>
    public DateTimeOffset? MerchantFailingSince { get; private set; }

    /// <summary>When an invoice sent to the customer is looked at next: its next reminder, or its due date passing (INV-12, INV-13).</summary>
    public DateTimeOffset? NextReminderAt { get; private set; }

    public CustomerSnapshot? CustomerSnapshot { get; private set; }

    /// <summary>The snapshot's tax ID, encrypted for this invoice.</summary>
    public byte[]? CustomerTaxId { get; private set; }

    public string? LegalInvoiceNumber { get; private set; }

    public DateOnly? LegalInvoiceDate { get; private set; }

    public string? LegalInvoiceUrl { get; private set; }

    public LegalInvoice? LegalInvoice => LegalInvoiceNumber is { } number ? new LegalInvoice(number, LegalInvoiceDate, LegalInvoiceUrl) : null;

    public string? Memo { get; private set; }

    public IReadOnlyDictionary<string, string> Metadata { get; private set; } = Common.Metadata.Empty;

    public DateTimeOffset? FinalizedAt { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    public DateTimeOffset? MarkedUncollectibleAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Who issued it (INV-29). A provider's has no number of Tahsil's; its own is the legal invoice's (INV-32).</summary>
    public InvoiceIssuer IssuedBy { get; private init; }

    /// <summary>For a provider's invoice: the merchant of record's connection.</summary>
    public Guid? ConnectionId { get; private init; }

    /// <summary>For a provider's invoice: the transaction it is a record of.</summary>
    public string? ProviderTransactionId { get; private init; }

    /// <summary>For a provider's invoice: the version of the transaction that was applied last.</summary>
    public DateTimeOffset? ProviderVersionAt { get; private set; }

    public IReadOnlyList<InvoiceLine> Lines => _lines;

    public bool IsDraft => Status == InvoiceStatus.Draft;

    public bool IsIssuedByProvider => IssuedBy == InvoiceIssuer.Provider;

    /// <summary>The number people know the invoice by: Tahsil's, or the provider's for its own (INV-32).</summary>
    public string? DisplayNumber => IsIssuedByProvider ? LegalInvoiceNumber : Number;

    /// <summary>
    /// The record of an invoice a merchant of record issued (INV-30): open from the start, with the provider's amounts.
    /// Its payment settles it; Tahsil never collects it, reminds of it or chases it (DUN-14).
    /// </summary>
    public static Invoice Record(
        Guid customerId, Guid? subscriptionId, ProviderInvoice issued, CustomerSnapshot customer, IReadOnlyDictionary<string, string> metadata, DateTimeOffset now)
    {
        var id = Guid.CreateVersion7(now);
        var due = Math.Max(checked(issued.Total - issued.Credit), 0);
        var invoice = new Invoice
        {
            Id = id,
            IssuedBy = InvoiceIssuer.Provider,
            ConnectionId = issued.ConnectionId,
            ProviderTransactionId = issued.TransactionId,
            ProviderVersionAt = issued.VersionAt,
            CustomerId = customerId,
            SubscriptionId = subscriptionId,
            Status = InvoiceStatus.Open,
            BillingReason = issued.Reason,
            CollectionMethod = CollectionMethod.ChargeAutomatically,
            Currency = issued.Currency,
            PeriodStart = issued.Period?.Start,
            PeriodEnd = issued.Period?.End,
            Subtotal = issued.Subtotal,
            DiscountTotal = issued.Discount,
            TaxTotal = issued.Tax,
            TotalExcludingTax = checked(issued.Total - issued.Tax),
            Total = issued.Total,
            AppliedBalance = issued.Credit,
            AmountDue = due,
            AmountRemaining = due,
            CustomerSnapshot = customer,
            LegalInvoiceNumber = issued.Legal?.Number,
            LegalInvoiceDate = issued.Legal?.Date,
            LegalInvoiceUrl = issued.Legal?.Url,
            Metadata = metadata,
            FinalizedAt = now,
            CreatedAt = now,
            UpdatedAt = now,
        };
        invoice._lines.AddRange(issued.Lines.Select((line, order) => InvoiceLine.Record(id, line, issued.Period, order, now)));
        if (due == 0)
        {
            invoice.Status = InvoiceStatus.Paid;
            invoice.PaidAt = now;
        }

        return invoice;
    }

    /// <summary>
    /// Takes a later version of the provider's transaction: its number, once it has one (DOM-22), and how many attempts
    /// to collect it have failed. Returns the attempts that are new, or none when the version is old news.
    /// </summary>
    public int? FollowProvider(DateTimeOffset versionAt, LegalInvoice? legal, int failedAttempts, DateTimeOffset now)
    {
        if (!IsIssuedByProvider)
        {
            throw new InvalidOperationException($"The invoice {Id} is Tahsil's own.");
        }

        if (versionAt < ProviderVersionAt)
        {
            return null;
        }

        var news = Math.Max(failedAttempts - AttemptCount, 0);
        if (versionAt == ProviderVersionAt && news == 0)
        {
            return 0;
        }

        ProviderVersionAt = versionAt;
        if (legal is not null)
        {
            (LegalInvoiceNumber, LegalInvoiceDate, LegalInvoiceUrl) = (legal.Number, legal.Date, legal.Url);
        }

        AttemptCount += news;
        UpdatedAt = now;
        return news;
    }

    /// <summary>The provider collected its invoice: <paramref name="charged"/> is what the customer paid it, and nothing is left.</summary>
    public bool SettleByProvider(long charged, DateTimeOffset now)
    {
        if (!IsIssuedByProvider || Status != InvoiceStatus.Open)
        {
            return false;
        }

        AmountPaid = charged;
        AmountRemaining = 0;
        Status = InvoiceStatus.Paid;
        PaidAt = now;
        UpdatedAt = now;
        return true;
    }

    /// <summary>The provider gave its open invoice up.</summary>
    public bool VoidByProvider(DateTimeOffset now)
    {
        if (!IsIssuedByProvider || Status != InvoiceStatus.Open)
        {
            return false;
        }

        Status = InvoiceStatus.Void;
        VoidedAt = now;
        UpdatedAt = now;
        return true;
    }

    public static Result<Invoice> CreateDraft(
        Guid customerId,
        string currency,
        BillingReason billingReason,
        CollectionMethod collectionMethod,
        int? daysUntilDue,
        string? memo,
        bool autoAdvance,
        IReadOnlyDictionary<string, string> metadata,
        DateTimeOffset now,
        Guid? subscriptionId = null,
        BillingPeriod? period = null,
        DateTimeOffset? finalizeAt = null,
        InvoiceDiscount? discount = null)
    {
        if (ValidateTerms(memo, daysUntilDue) is { } invalid)
        {
            return invalid;
        }

        return new Invoice
        {
            Id = Guid.CreateVersion7(now),
            CustomerId = customerId,
            SubscriptionId = subscriptionId,
            PeriodStart = period?.Start,
            PeriodEnd = period?.End,
            Currency = currency,
            Status = InvoiceStatus.Draft,
            BillingReason = billingReason,
            CollectionMethod = collectionMethod,
            DaysUntilDue = collectionMethod == CollectionMethod.SendInvoice ? daysUntilDue : null,
            Memo = Text.Normalize(memo),
            AutoAdvance = autoAdvance,
            FinalizeAt = autoAdvance ? finalizeAt : null,
            Metadata = metadata,
            Discount = discount,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Discounts a draft by another coupon, or by none, and recalculates it (CPN-14).</summary>
    public Result SetDiscount(InvoiceDiscount? discount, bool taxExempt, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            return InvoiceErrors.NotDraft;
        }

        Discount = discount;
        Recalculate(taxExempt, now);
        return Result.Success();
    }

    /// <summary>Adds lines to a draft and recalculates it.</summary>
    public Result<IReadOnlyList<InvoiceLine>> AddLines(IReadOnlyList<InvoiceLineDraft> drafts, bool taxExempt, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            return InvoiceErrors.NotDraft;
        }

        var order = _lines.Count == 0 ? 0 : _lines.Max(line => line.SortOrder) + 1;
        var added = drafts.Select(draft => InvoiceLine.Create(Id, draft, order++, now)).ToList();
        _lines.AddRange(added);
        Recalculate(taxExempt, now);
        return added;
    }

    /// <summary>
    /// Replaces a draft's usage lines with what the usage comes to now (USG-11), after its licensed lines (INV-1), and
    /// recalculates it. Lines that stay as they are keep their identity.
    /// </summary>
    public Result ReplaceUsageLines(IReadOnlyList<InvoiceLineDraft> drafts, bool taxExempt, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            return InvoiceErrors.NotDraft;
        }

        var current = _lines.Where(line => line.Type == InvoiceLineType.Usage).OrderBy(line => line.SortOrder).ToList();
        if (current.Count == drafts.Count && current.Zip(drafts).All(pair => pair.First.Is(pair.Second)))
        {
            return Result.Success();
        }

        _lines.RemoveAll(line => line.Type == InvoiceLineType.Usage);
        var ordered = _lines.OrderBy(line => line.SortOrder).ToList();
        var added = drafts.Select(draft => InvoiceLine.Create(Id, draft, 0, now)).ToList();
        ordered.InsertRange(ordered.FindLastIndex(line => line.Type == InvoiceLineType.Subscription) + 1, added);
        _lines.AddRange(added);
        foreach (var (index, line) in ordered.Index())
        {
            line.MoveTo(index);
        }

        Recalculate(taxExempt, now);
        return Result.Success();
    }

    /// <summary>Removes a line from a draft; returns the pending item it came from, which is free again.</summary>
    public Result<Guid?> RemoveLine(Guid lineId, bool taxExempt, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            return InvoiceErrors.NotDraft;
        }

        if (_lines.FirstOrDefault(line => line.Id == lineId) is not { } line)
        {
            return InvoiceErrors.LineNotFound;
        }

        _lines.Remove(line);
        Recalculate(taxExempt, now);
        return line.PendingItemId;
    }

    public Result UpdateDraft(CollectionMethod collectionMethod, int? daysUntilDue, string? memo, bool autoAdvance, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            return InvoiceErrors.NotDraft;
        }

        if (ValidateTerms(memo, daysUntilDue) is { } invalid)
        {
            return invalid;
        }

        CollectionMethod = collectionMethod;
        DaysUntilDue = collectionMethod == CollectionMethod.SendInvoice ? daysUntilDue : null;
        Memo = Text.Normalize(memo);
        AutoAdvance = autoAdvance;
        UpdatedAt = now;
        return Result.Success();
    }

    public void UpdateMetadata(IReadOnlyDictionary<string, string> metadata, DateTimeOffset now)
    {
        Metadata = metadata;
        UpdatedAt = now;
    }

    /// <summary>Records or corrects the legal document of a finalized invoice that was not voided (INV-23).</summary>
    public Result SetLegalInvoice(LegalInvoice? legalInvoice, DateTimeOffset now)
    {
        if (IsIssuedByProvider)
        {
            return InvoiceErrors.IssuedByProvider;
        }

        if (Status is not (InvoiceStatus.Open or InvoiceStatus.Paid or InvoiceStatus.Uncollectible))
        {
            return InvoiceErrors.InvalidState(Status, "given a legal invoice");
        }

        if (legalInvoice is not null
            && (!Text.FitsRequired(legalInvoice.Number, 64)
                || (legalInvoice.Url is { } url && (url.Length > 2000 || !Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme != Uri.UriSchemeHttps))))
        {
            return InvoiceErrors.InvalidLegalInvoice;
        }

        LegalInvoiceNumber = legalInvoice?.Number.Trim();
        LegalInvoiceDate = legalInvoice?.Date;
        LegalInvoiceUrl = legalInvoice?.Url;
        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// The calculation pipeline of a draft (INV-4, steps 1 to 4): line amounts are given, then the discount (MNY-18 to
    /// MNY-20), tax per line and the totals as sums of the rounded lines (MNY-21).
    /// </summary>
    public void Recalculate(bool taxExempt, DateTimeOffset now)
    {
        if (!IsDraft)
        {
            throw new InvalidOperationException("A finalized invoice never changes its amounts (DOM-14).");
        }

        ApplyDiscount();
        var amounts = _lines.Select(line => line.Calculate(taxExempt)).ToList();
        var totals = InvoiceTotals.Of(amounts);
        Subtotal = totals.Subtotal;
        DiscountTotal = totals.DiscountTotal;
        TaxTotal = totals.TaxTotal;
        TotalExcludingTax = totals.TotalExcludingTax;
        Total = totals.Total;
        AmountDue = Math.Max(Total, 0);
        AmountRemaining = AmountDue;
        UpdatedAt = now;
    }

    /// <summary>
    /// Spreads the discount over the lines it applies to: discountable lines, of its products when it names some. A
    /// percentage applies to each line with its sign; an amount, in the invoice's currency only, is shared by the
    /// positive lines in proportion and never exceeds them.
    /// </summary>
    private void ApplyDiscount()
    {
        var discounted = _lines
            .Where(line => Discount is { } discount && line.IsDiscountable && (discount.ProductIds is null || (line.ProductId is { } product && discount.ProductIds.Contains(product))))
            .ToList();
        var amounts = Discount switch
        {
            { PercentOff: { } percent } => discounted.Select(line => LineArithmetic.PercentageDiscount(line.Amount, percent)).ToArray(),
            { AmountOff: { } amount } discount when discount.Currency == Currency => LineArithmetic.FixedDiscount(amount, [.. discounted.Select(line => line.Amount)]),
            _ => new long[discounted.Count],
        };

        foreach (var line in _lines)
        {
            var index = discounted.IndexOf(line);
            line.SetDiscount(index < 0 ? 0 : amounts[index]);
        }
    }

    /// <summary>Checks that a draft can be finalized: it has lines, and a manual invoice's total is not zero (INV-8).</summary>
    public Result CanFinalize()
    {
        if (!IsDraft)
        {
            return IsIssuedByProvider ? InvoiceErrors.IssuedByProvider : InvoiceErrors.InvalidState(Status, "finalized");
        }

        if (_lines.Count == 0)
        {
            return InvoiceErrors.Empty;
        }

        return Total == 0 && BillingReason is not (BillingReason.SubscriptionCreate or BillingReason.SubscriptionCycle or BillingReason.SubscriptionUpdate or BillingReason.SubscriptionCancel)
            ? InvoiceErrors.ZeroTotal
            : Result.Success();
    }

    /// <summary>Freezes the draft (INV-8, steps 3 to 7); the caller recalculated it and holds the locks.</summary>
    public Result Finalize(InvoiceFinalization finalization, DateTimeOffset now)
    {
        if (CanFinalize() is { IsFailure: true } invalid)
        {
            return invalid;
        }

        Number = finalization.Number;
        CustomerSnapshot = finalization.Snapshot;
        CustomerTaxId = finalization.EncryptTaxId?.Invoke(Id);
        AppliedBalance = finalization.Balance.AppliedBalance;
        AmountDue = finalization.Balance.AmountDue;
        AmountRemaining = checked(AmountDue - AmountPaid);
        FinalizedAt = now;
        FinalizeAt = null;
        if (AmountDue == 0)
        {
            Status = InvoiceStatus.Paid;
            PaidAt = now;
        }
        else
        {
            Status = InvoiceStatus.Open;
            NextPaymentAttemptAt = CollectionMethod == CollectionMethod.ChargeAutomatically ? now : null;
            DueDate = CollectionMethod == CollectionMethod.SendInvoice ? finalization.DueDate : null;
        }

        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>
    /// Voids an open or uncollectible invoice without payments (INV-16, INV-18). Returns what goes back to the
    /// customer's balance: the opposite of what finalization did to it.
    /// </summary>
    public Result<long> Void(DateTimeOffset now)
    {
        if (IsIssuedByProvider)
        {
            return InvoiceErrors.IssuedByProvider;
        }

        if (Status is not (InvoiceStatus.Open or InvoiceStatus.Uncollectible))
        {
            return InvoiceErrors.InvalidState(Status, "voided");
        }

        if (AmountPaid != 0)
        {
            return InvoiceErrors.HasPayments;
        }

        Status = InvoiceStatus.Void;
        VoidedAt = now;
        NextPaymentAttemptAt = null;
        UpdatedAt = now;
        return AppliedBalance;
    }

    /// <summary>
    /// Whether a payment of this amount is still needed, so a success can be applied to the invoice. A provider's
    /// invoice never needs one of Tahsil's (INV-33).
    /// </summary>
    public bool NeedsPayment(long amount) =>
        !IsIssuedByProvider && Status is InvoiceStatus.Open or InvoiceStatus.Uncollectible && amount > 0 && amount <= AmountRemaining;

    /// <summary>A payment reduced what is left to pay; at zero the invoice is paid (INV-15).</summary>
    public Result ApplyPayment(long amount, DateTimeOffset now)
    {
        if (!NeedsPayment(amount))
        {
            return InvoiceErrors.Overpayment;
        }

        AmountPaid = checked(AmountPaid + amount);
        AmountRemaining = checked(AmountRemaining - amount);
        if (AmountRemaining == 0)
        {
            Status = InvoiceStatus.Paid;
            PaidAt = now;
            NextPaymentAttemptAt = null;
        }

        UpdatedAt = now;
        return Result.Success();
    }

    /// <summary>A refund of one of its payments succeeded (INV-19); the status stays.</summary>
    public void AddRefunded(long amount, DateTimeOffset now)
    {
        AmountRefunded = checked(AmountRefunded + amount);
        UpdatedAt = now;
    }

    /// <summary>The payment worker takes the scheduled attempt (ENG-13): none is scheduled until dunning sets the next.</summary>
    public void ClaimPaymentAttempt(DateTimeOffset now)
    {
        NextPaymentAttemptAt = null;
        AttemptCount++;
        UpdatedAt = now;
    }

    /// <summary>
    /// An automatic payment failed for the customer (DUN-1 to DUN-4): the first such failure starts the schedule and
    /// sets the final action's deadline; a retryable failure schedules the next retry, others wait for the customer.
    /// Returns whether this was the first customer failure.
    /// </summary>
    public bool RecordCustomerFailure(IReadOnlyList<TimeSpan> schedule, bool retries, DateTimeOffset now)
    {
        var first = DunningStartedAt is null;
        if (first)
        {
            DunningStartedAt = now;
            DunningDeadlineAt = now + schedule[^1];
        }

        MerchantFailingSince = null;
        NextPaymentAttemptAt = retries ? DunningSchedule.NextRetry(DunningStartedAt!.Value, schedule, now) : null;
        UpdatedAt = now;
        return first;
    }

    /// <summary>An automatic payment failed for the merchant's or provider's reasons (DUN-7): tried again on the technical backoff.</summary>
    public void RecordMerchantFailure(DateTimeOffset now)
    {
        MerchantFailingSince ??= now;
        NextPaymentAttemptAt = DunningSchedule.NextTechnicalRetry(MerchantFailingSince.Value, now);
        UpdatedAt = now;
    }

    /// <summary>
    /// A new card was given while the invoice waits for a retry or for the customer (DUN-8): it is tried now. Returns
    /// whether it was waiting.
    /// </summary>
    public bool RetryNow(DateTimeOffset now)
    {
        if (Status != InvoiceStatus.Open || CollectionMethod != CollectionMethod.ChargeAutomatically || DunningStartedAt is null || DunningEndedAt is not null)
        {
            return false;
        }

        NextPaymentAttemptAt = now;
        UpdatedAt = now;
        return true;
    }

    public void ScheduleReminder(DateTimeOffset? at, DateTimeOffset now)
    {
        NextReminderAt = at;
        UpdatedAt = now;
    }

    /// <summary>The due date passed unpaid (INV-13, DUN-11): dunning starts, and its final action comes at <paramref name="deadline"/>.</summary>
    public void MarkOverdue(DateTimeOffset deadline, DateTimeOffset now)
    {
        DunningStartedAt ??= now;
        DunningDeadlineAt ??= deadline;
        UpdatedAt = now;
    }

    /// <summary>An older invoice of the subscription is collected first (DUN-9).</summary>
    public void WaitForOlderInvoices(DateTimeOffset now)
    {
        NextPaymentAttemptAt = null;
        UpdatedAt = now;
    }

    /// <summary>Dunning is over: the final action ran (DUN-6), or collection stopped (DUN-12). The invoice stays as it is otherwise.</summary>
    public void EndDunning(DateTimeOffset now)
    {
        DunningEndedAt = now;
        NextPaymentAttemptAt = null;
        UpdatedAt = now;
    }

    /// <summary>Moves the scheduled attempt, such as while another payment of the invoice is in flight.</summary>
    public void PostponePaymentAttempt(DateTimeOffset until, DateTimeOffset now)
    {
        NextPaymentAttemptAt = until;
        UpdatedAt = now;
    }

    /// <summary>Stops collecting an open invoice; the debt stays payable (INV-17).</summary>
    public Result MarkUncollectible(DateTimeOffset now)
    {
        if (IsIssuedByProvider)
        {
            return InvoiceErrors.IssuedByProvider;
        }

        if (Status != InvoiceStatus.Open)
        {
            return InvoiceErrors.InvalidState(Status, "marked uncollectible");
        }

        Status = InvoiceStatus.Uncollectible;
        MarkedUncollectibleAt = now;
        NextPaymentAttemptAt = null;
        UpdatedAt = now;
        return Result.Success();
    }

    private static Error? ValidateTerms(string? memo, int? daysUntilDue) =>
        !Text.FitsOptional(memo, MemoMaxLength) ? InvoiceErrors.InvalidMemo
        : daysUntilDue is < 0 or > MaxDaysUntilDue ? InvoiceErrors.InvalidDaysUntilDue
        : null;
}

public sealed class InvoiceLine
{
    public const int DescriptionMaxLength = 500;

    private InvoiceLine()
    {
    }

    public Guid Id { get; private init; }

    public Guid InvoiceId { get; private init; }

    public InvoiceLineType Type { get; private init; }

    public Guid? PriceId { get; private init; }

    /// <summary>The product of <see cref="PriceId"/>, for coupons limited to products (CPN-8).</summary>
    public Guid? ProductId { get; private init; }

    public Guid? PendingItemId { get; private init; }

    public string Description { get; private init; } = string.Empty;

    public decimal Quantity { get; private init; }

    public decimal? UnitAmountDecimal { get; private init; }

    /// <summary>Before discounts; negative for credits.</summary>
    public long Amount { get; private init; }

    public bool IsDiscountable { get; private init; }

    public long DiscountAmount { get; private set; }

    public Guid? TaxRateId { get; private init; }

    public decimal? TaxPercentage { get; private init; }

    public bool? TaxInclusive { get; private init; }

    public long TaxAmount { get; private set; }

    /// <summary><c>amount − discount + exclusive tax</c>.</summary>
    public long Total { get; private set; }

    public DateTimeOffset? PeriodStart { get; private init; }

    public DateTimeOffset? PeriodEnd { get; private init; }

    public int SortOrder { get; private set; }

    public DateTimeOffset CreatedAt { get; private init; }

    internal static InvoiceLine Create(Guid invoiceId, InvoiceLineDraft draft, int sortOrder, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        InvoiceId = invoiceId,
        Type = draft.Type,
        PriceId = draft.PriceId,
        ProductId = draft.ProductId,
        PendingItemId = draft.PendingItemId,
        Description = draft.Description.Trim(),
        Quantity = draft.Quantity,
        UnitAmountDecimal = draft.UnitAmountDecimal,
        Amount = draft.Amount,
        IsDiscountable = draft.IsDiscountable,
        TaxRateId = draft.TaxRateId,
        TaxPercentage = draft.Tax?.Percentage,
        TaxInclusive = draft.Tax?.Inclusive,
        PeriodStart = draft.PeriodStart,
        PeriodEnd = draft.PeriodEnd,
        SortOrder = sortOrder,
        CreatedAt = now,
    };

    /// <summary>A line with a provider's own amounts (INV-31).</summary>
    internal static InvoiceLine Record(Guid invoiceId, ProviderInvoiceLine line, BillingPeriod? period, int sortOrder, DateTimeOffset now) => new()
    {
        Id = Guid.CreateVersion7(now),
        InvoiceId = invoiceId,
        Type = line.Type,
        PriceId = line.PriceId,
        ProductId = line.ProductId,
        Description = line.Description,
        Quantity = line.Quantity,
        Amount = line.Amount,
        DiscountAmount = line.Discount,
        TaxPercentage = line.TaxPercentage,
        TaxInclusive = line.TaxPercentage is null ? null : line.Tax != 0 && line.Total == line.Amount - line.Discount,
        TaxAmount = line.Tax,
        Total = line.Total,
        PeriodStart = line.Type == InvoiceLineType.OneTime ? null : period?.Start,
        PeriodEnd = line.Type == InvoiceLineType.OneTime ? null : period?.End,
        SortOrder = sortOrder,
        CreatedAt = now,
    };

    internal void SetDiscount(long amount) => DiscountAmount = amount;

    internal void MoveTo(int sortOrder) => SortOrder = sortOrder;

    /// <summary>Whether the line says what <paramref name="draft"/> would.</summary>
    internal bool Is(InvoiceLineDraft draft) =>
        Type == draft.Type && PriceId == draft.PriceId && Quantity == draft.Quantity && Amount == draft.Amount && Description == draft.Description.Trim()
        && PeriodStart == draft.PeriodStart && PeriodEnd == draft.PeriodEnd && TaxRateId == draft.TaxRateId;

    internal LineAmounts Calculate(bool taxExempt)
    {
        var rate = TaxPercentage is { } percentage ? new TaxRateSnapshot(percentage, TaxInclusive == true) : null;
        var tax = LineArithmetic.Tax(Amount, DiscountAmount, rate, taxExempt);
        TaxAmount = tax.Tax;
        Total = tax.Total;
        return new LineAmounts(Amount, DiscountAmount, tax, rate?.Inclusive == true && !taxExempt);
    }
}
