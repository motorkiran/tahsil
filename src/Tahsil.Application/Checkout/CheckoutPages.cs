using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Customers;
using Tahsil.Application.Invoices;
using Tahsil.Application.MerchantsOfRecord;
using Tahsil.Application.Payments;
using Tahsil.Domain.Checkout;
using Tahsil.Domain.Common;
using Tahsil.Domain.Customers;
using Tahsil.Domain.Payments;
using Tahsil.Providers.Abstractions;
using PaymentPurpose = Tahsil.Domain.Payments.PaymentPurpose;

namespace Tahsil.Application.Checkout;

/// <summary>Who acts on a hosted page, once the page knows the customer, for the records it writes.</summary>
public interface IPageCaller
{
    void Use(Caller caller);
}

/// <summary>An open session as its page shows it.</summary>
/// <param name="Session">The session.</param>
/// <param name="Customer">Its customer, when known.</param>
/// <param name="Locale">The page's language.</param>
/// <param name="Documents">The legal documents of the page, with their current configuration.</param>
/// <param name="ContentSecurity">The provider's sources for the page's content security policy (FND-42).</param>
/// <param name="CollectsAddress">Whether the form asks for the address and phone (CHK-10).</param>
/// <param name="Subscription">For subscription sessions, the terms the page states.</param>
/// <param name="Discount">The session's discount as the page names it, such as <c>Launch discount (−50%, 3 months)</c>.</param>
/// <param name="VerificationCharge">What saving the card charges and gives back at once (ADP-15), which the page says beforehand; 0 when nothing.</param>
public sealed record CheckoutView(
    CheckoutSession Session,
    Customer? Customer,
    string Locale,
    IReadOnlyList<(CheckoutDocument Session, LegalDocumentOptions Options)> Documents,
    ContentSecuritySources ContentSecurity,
    bool CollectsAddress,
    CheckoutSubscriptionView? Subscription,
    string? Discount,
    long VerificationCharge = 0)
{
    /// <summary>For a merchant of record: who sells the order, instead of the merchant (CHK-35).</summary>
    public CheckoutSeller? Seller { get; init; }

    /// <summary>The kind of customer, for a page that does not ask for it.</summary>
    public CustomerType CustomerType => Customer?.Type ?? Session.CustomerDetails?.Type ?? CustomerType.Individual;
}

/// <summary>A merchant of record as the page names it, and whether the prices contain the tax it will charge.</summary>
/// <param name="Info">The seller's name and links.</param>
/// <param name="TaxIncluded">Whether every price contains its tax; otherwise the seller adds it at payment, by country.</param>
public sealed record CheckoutSeller(SellerInfo Info, bool TaxIncluded)
{
    public static CheckoutSeller Of(SellerInfo info, CheckoutQuote quote) =>
        new(info, quote.Lines.Concat(quote.Recurring?.Period.Lines ?? []).All(line => line.TaxInclusive == true));
}

/// <summary>
/// A subscription session's terms as the page states them (CHK-8, CHK-13): the plan, how often and how much renewals
/// charge, the trial's end, and the first automatic charge, as they would be if the customer subscribed now.
/// </summary>
public sealed record CheckoutSubscriptionView(string Plan, string Recurrence, long Amount, DateTimeOffset? TrialEnd, DateTimeOffset FirstCharge);

/// <summary>What the customer submits on the page.</summary>
public sealed record CheckoutSubmission(
    string? Email,
    string? Name,
    CustomerType Type,
    string? TaxId,
    string? TaxOffice,
    CustomerAddress? Address,
    string? Phone,
    IReadOnlySet<string> AcceptedDocuments,
    bool ImmediateStart,
    bool CardStorage,
    string Locale,
    IPAddress? IpAddress,
    string? UserAgent)
{
    /// <summary>Whether the customer ticked the optional marketing box (CHK-15).</summary>
    public bool Marketing { get; init; }
}

public enum CheckoutReturnState
{
    Complete,
    Pending,
    Failed,
}

/// <summary>What submitting the form started: a payment, or for a trial without a card the completed session's success page (CHK-25).</summary>
public sealed record CheckoutSubmitted(StartedPayment? Payment, string? CompletedUrl);

/// <summary>How a payment attempt ended for the page, with where to go next.</summary>
public sealed record CheckoutReturn(CheckoutReturnState State, string? RedirectUrl, string? FailureCode);

public static class CheckoutPageErrors
{
    public static readonly Error Required = Error.Validation("checkout.details_required", "Fill in the required details.");

    public static readonly Error ConsentRequired = Error.Validation("checkout.consent_required", "Tick the required boxes to continue.");

    public static readonly Error CardNotSaved = Error.Validation("checkout.card_not_saved", "The card was not saved; try again.");

    public static readonly Error SaleChanged = Error.Validation("checkout.sale_changed", "What was paid is not what was offered; the payment is given back.");

    /// <summary>Whatever the reason, so that the page does not reveal whether a code exists (CPN §7).</summary>
    public static readonly Error PromotionCodeRefused = Error.Validation("checkout.promotion_code_refused", "This code cannot be used.");

    public static readonly Error PromotionCodeRateLimited = Error.Validation("promotion_code.rate_limited", "Too many codes were tried; try again later.");

    public static readonly Error DiscountRemoved = Error.Validation(
        "checkout.discount_removed", "The discount does not apply to this customer and was removed; check the total and continue.");
}

/// <summary>
/// The checkout page's use cases (CHK §2): reading an open session by its token, submitting the form (customer,
/// documents and consents, then PAY-8), and the provider's return.
/// </summary>
public sealed class CheckoutPages(
    ITahsilDbContext context,
    IBillingLocks locks,
    IPageCaller caller,
    CustomerMapper customers,
    CustomerPayments payments,
    ProviderRegistry registry,
    ProviderSources sources,
    ILegalDocumentRenderer renderer,
    LegalDocumentModels models,
    IAuditLog audit,
    IOutbox outbox,
    CheckoutProtection protection,
    CheckoutCompletion completion,
    CheckoutDiscounts discounts,
    Coupons.Redemptions redemptions,
    PromotionCodeLimiter codeLimiter,
    OpenSales sales,
    IPublicUrls urls,
    IOptions<CheckoutOptions> options,
    IOptions<CheckoutPageOptions> pageOptions,
    IOptions<MerchantOptions> merchant,
    IOptions<PaymentOptions> paymentOptions,
    IOptions<BillingOptions> billing,
    IOptions<ServerOptions> server,
    BillingClock clock)
{
    /// <summary>The type of the one legal document that stays the merchant's when someone else sells (CHK-35).</summary>
    private const string PrivacyNotice = "privacy_notice";

    /// <summary>A completed session's page answers for this long, then it is gone (CHK-31).</summary>
    public static readonly TimeSpan CompletedPageLifetime = TimeSpan.FromHours(1);

    /// <summary>The session of a page token: open and in time, or completed within the hour; otherwise none (CHK-31).</summary>
    public async Task<CheckoutSession?> FindAsync(string token, CancellationToken cancellationToken)
    {
        var hash = CheckoutTokens.Hash(token);
        var session = await context.CheckoutSessions.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);
        var now = clock.GetUtcNow();
        return session switch
        {
            { Status: CheckoutStatus.Open } when session.ExpiresAt > now => session,
            { Status: CheckoutStatus.Complete, CompletedAt: { } completedAt } when now - completedAt < CompletedPageLifetime => session,
            _ => null,
        };
    }

    /// <summary>The page's language: the session's, its customer's, or the installation's default.</summary>
    public async Task<string> LocaleOfAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        session.Locale
        ?? (session.CustomerId is { } customerId ? await context.Customers.AsNoTracking().Where(row => row.Id == customerId).Select(row => row.Locale).SingleAsync(cancellationToken) : null)
        ?? session.CustomerDetails?.Locale
        ?? server.Value.DefaultLocale;

    /// <summary>What the page shows, or <see langword="null"/> when no connection takes the session's currency.</summary>
    /// <param name="session">An open or just completed session.</param>
    /// <param name="locale">The page's language, as the request's culture has it.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    public async Task<CheckoutView?> ViewAsync(CheckoutSession session, string locale, CancellationToken cancellationToken)
    {
        var customer = session.CustomerId is { } customerId ? await context.Customers.AsNoTracking().SingleAsync(row => row.Id == customerId, cancellationToken) : null;
        if (await context.RoutedConnectionAsync(session.Currency, cancellationToken) is not { } connection || registry.Find(connection.Provider) is not { } provider)
        {
            return null;
        }

        if (registry.IsMerchantOfRecord(connection))
        {
            // CHK-35: the seller asks for the address and tax number itself, and gives its own terms.
            return new CheckoutView(
                session,
                customer,
                locale,
                [.. Documents(session).Where(document => document.Session.Type == PrivacyNotice)],
                sources.Of(connection),
                CollectsAddress: false,
                await SubscriptionViewAsync(session, locale, period => period.Subtotal, cancellationToken),
                Discount: null)
            {
                Seller = CheckoutSeller.Of(provider.Descriptor.Seller!, session.Quote),
            };
        }

        var requiredFields = provider.Descriptor.CustomerData.CustomerPresent.Where(field => field.Fallback is null).Select(field => field.Field).ToHashSet();
        return new CheckoutView(
            session,
            customer,
            locale,
            Documents(session),
            sources.Of(connection),
            session.BillingDetailsCollection == BillingDetailsCollectionMode.Required || requiredFields.Contains(CustomerField.Address) || requiredFields.Contains(CustomerField.Phone),
            await SubscriptionViewAsync(session, locale, period => period.Total, cancellationToken),
            await DiscountTextAsync(session, locale, cancellationToken),
            IsSetup(session) ? CardSetups.AmountFor(connection, provider, session.Currency) ?? 0 : 0);
    }

    private async Task<string?> DiscountTextAsync(CheckoutSession session, string locale, CancellationToken cancellationToken)
    {
        if (session.CouponId is not { } couponId)
        {
            return null;
        }

        var coupon = await context.Coupons.AsNoTracking().SingleAsync(row => row.Id == couponId, cancellationToken);
        var culture = Formatting.CultureFor(locale);
        var exponent = Domain.Money.Currency.TryGet(session.Currency, out var currency) ? currency.Exponent : 2;
        return Coupons.CouponDisplay.Describe(
            coupon,
            locale,
            amount => Formatting.Money(amount, session.Currency, exponent, culture),
            session.Quote.Recurring?.Interval,
            session.Quote.Recurring?.IntervalCount ?? 1);
    }

    /// <summary>
    /// The text of the box to save the card (CHK-13), shown and recorded alike: for a subscription, the amount, how
    /// often, the first automatic charge and that it can be canceled.
    /// </summary>
    public string CardStorageText(CheckoutView view)
    {
        var merchantName = merchant.Value.DisplayName ?? string.Empty;
        if (view.Subscription is not { } subscription)
        {
            return CheckoutTexts.CardStorage(merchantName, view.Locale);
        }

        var culture = Formatting.CultureFor(view.Locale);
        var exponent = Domain.Money.Currency.TryGet(view.Session.Currency, out var currency) ? currency.Exponent : 2;
        return CheckoutTexts.SubscriptionCardStorage(
            subscription.Plan,
            Formatting.Money(subscription.Amount, view.Session.Currency, exponent, culture),
            subscription.Recurrence,
            Formatting.Date(subscription.FirstCharge, billing.Value.Zone, culture),
            view.Locale);
    }

    private async Task<CheckoutSubscriptionView?> SubscriptionViewAsync(
        CheckoutSession session, string locale, Func<CheckoutQuote, long> renewal, CancellationToken cancellationToken)
    {
        if (session.Subscription is not { } terms || session.Quote.Recurring is not { } recurring)
        {
            return null;
        }

        var priceIds = session.Items.Select(item => item.PriceId).ToList();
        var prices = await context.Prices.AsNoTracking()
            .Where(price => priceIds.Contains(price.Id) && price.Type == Domain.Catalog.PriceType.Recurring)
            .ToListAsync(cancellationToken);
        var productIds = prices.Select(price => price.ProductId).Distinct().ToList();
        var products = await context.Products.AsNoTracking().Where(product => productIds.Contains(product.Id)).Select(product => product.Name).ToListAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var zone = billing.Value.Zone;
        var trialEnd = Domain.Subscriptions.SubscriptionTrial.Resolve(terms.TrialEnd, terms.TrialDays, prices, zone, now);
        return new CheckoutSubscriptionView(
            string.Join(", ", products.Order(StringComparer.Ordinal)),
            Catalog.PriceDisplay.Recurrence(recurring.Interval.Map<Contracts.PriceInterval>(), recurring.IntervalCount, locale),
            renewal(recurring.Period),
            trialEnd,
            trialEnd ?? Domain.Money.BillingPeriods.Period(now, recurring.Interval, recurring.IntervalCount, 0, zone).End);
    }

    /// <summary>A legal document of the page, rendered with what is known of the customer.</summary>
    public async Task<string?> RenderDocumentAsync(CheckoutSession session, string key, string locale, LegalDocumentCustomer customer, CancellationToken cancellationToken)
    {
        var document = Documents(session).FirstOrDefault(document => document.Session.Key == key).Options;
        return document?.Template is { Count: > 0 } ? await renderer.RenderAsync(document, locale, models.For(session, locale, customer), cancellationToken) : null;
    }

    /// <summary>
    /// Submits the form (CHK-18): the details and consents are checked, the customer is created or updated (CHK-2), the
    /// accepted documents are recorded with the attempt (CHK-16), and the payment is written ahead and started (PAY-8).
    /// </summary>
    public async Task<Result<CheckoutSubmitted>> SubmitAsync(string token, CheckoutSubmission submission, CancellationToken cancellationToken)
    {
        if (await FindAsync(token, cancellationToken) is not { Status: CheckoutStatus.Open } found
            || await ViewAsync(found, submission.Locale, cancellationToken) is not { } view)
        {
            return CheckoutErrors.NotOpen;
        }

        if (view.Seller is not null)
        {
            submission = AsKnown(view, submission);
        }

        var details = Details(found, view, submission);
        if (details.IsFailure)
        {
            return details.Error;
        }

        var documents = view.Documents.Where(document => document.Session.CustomerTypes.Contains(submission.Type)).ToList();
        if (documents.Any(document => document.Session.RequiresAcceptance && !submission.AcceptedDocuments.Contains(document.Session.Key))
            || (view.Seller is null && SavesCard(found) && !submission.CardStorage))
        {
            return CheckoutPageErrors.ConsentRequired;
        }

        if (found.CustomerId is { } known)
        {
            // CHK-37: one open sale at a time. An earlier attempt that was paid meanwhile has completed the session.
            caller.Use(new CustomerCaller(known, CustomerSessionKind.Checkout, found.Id));
            await sales.CloseAsync(found.Id, cancellationToken);
            if (await FindAsync(token, cancellationToken) is { Status: CheckoutStatus.Complete } completed)
            {
                return new CheckoutSubmitted(null, completed.SuccessUrlFor());
            }
        }

        var written = await WriteAheadAsync(found.Id, details.Value, documents, submission, CardStorageText(view), cancellationToken);
        if (written.IsFailure)
        {
            return written.Error;
        }

        if (written.Value is not var (payment, connection))
        {
            return new CheckoutSubmitted(null, found.SuccessUrlFor());
        }

        var started = await payments.StartWrittenAsync(
            payment,
            connection,
            urls.Build($"checkout/{token}/return/{payment.Id}"),
            urls.Build($"checkout/{token}"),
            submission.IpAddress?.ToString(),
            cancellationToken);
        return started.IsFailure ? started.Error : new CheckoutSubmitted(started.Value, null);
    }

    /// <summary>
    /// What a merchant of record's page does not ask for (CHK-35) stays as Tahsil has it: only the name and email are
    /// the customer's to change there.
    /// </summary>
    private CheckoutSubmission AsKnown(CheckoutView view, CheckoutSubmission submission)
    {
        var given = view.Session.CustomerDetails;
        return submission with
        {
            Type = view.CustomerType,
            TaxId = view.Customer is { } known ? customers.ToResponse(known).TaxId : null,
            TaxOffice = view.Customer?.TaxOffice,
            Address = view.Customer is { } located ? located.Address : given?.Address,
            Phone = view.Customer is { } reached ? reached.Phone : given?.Phone,
            ImmediateStart = false,
            CardStorage = false,
        };
    }

    /// <summary>Whether submitting saves a card without a purchase: a setup session, or a trial that collects a card (CHK-14).</summary>
    public static bool IsSetup(CheckoutSession session) => session.Mode == CheckoutMode.Setup || session.Subscription is { HasTrial: true, SavesCard: true };

    /// <summary>Whether the session saves the card for future charges, which the customer agrees to in a box of its own (CHK-13).</summary>
    public static bool SavesCard(CheckoutSession session) => session.Mode == CheckoutMode.Setup || session.Subscription is { SavesCard: true };

    /// <summary>
    /// The customer entered a promotion code (CHK-9): within the limits against guessing, a code that could be redeemed
    /// discounts the quote; any other is refused without saying why.
    /// </summary>
    public async Task<Result> ApplyPromotionCodeAsync(string token, string? code, IPAddress? address, CancellationToken cancellationToken)
    {
        if (await FindAsync(token, cancellationToken) is not { Status: CheckoutStatus.Open, AllowPromotionCodes: true } found)
        {
            return CheckoutErrors.NotOpen;
        }

        await using var transaction = await context.BeginTransactionAsync(cancellationToken);
        await locks.LockCheckoutSessionAsync(found.Id, cancellationToken);
        var session = await context.CheckoutSessions.SingleAsync(candidate => candidate.Id == found.Id, cancellationToken);
        var now = clock.GetUtcNow();
        if (session.Status != CheckoutStatus.Open)
        {
            return CheckoutErrors.NotOpen;
        }

        if (session.PromotionCodeAttempts >= PromotionCodeLimiter.MaxPerSession || !codeLimiter.TryAttempt(CheckoutProtection.NetworkOf(address), now))
        {
            return CheckoutPageErrors.PromotionCodeRateLimited;
        }

        session.RecordPromotionCodeAttempt(now);
        var applied = string.IsNullOrWhiteSpace(code) ? CheckoutPageErrors.PromotionCodeRefused : await ApplyAsync(session, code, cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return applied.IsFailure ? CheckoutPageErrors.PromotionCodeRefused : Result.Success();
    }

    /// <summary>Takes the code the customer entered off the session; a coupon the application applied stays.</summary>
    public async Task<Result> RemovePromotionCodeAsync(string token, CancellationToken cancellationToken)
    {
        if (await FindAsync(token, cancellationToken) is not { Status: CheckoutStatus.Open, AllowPromotionCodes: true, PromotionCodeId: not null } found)
        {
            return CheckoutErrors.NotOpen;
        }

        await using var transaction = await context.BeginTransactionAsync(cancellationToken);
        await locks.LockCheckoutSessionAsync(found.Id, cancellationToken);
        var session = await context.CheckoutSessions.SingleAsync(candidate => candidate.Id == found.Id, cancellationToken);
        var removed = session.SetDiscount(null, recurs: false, await TaxExemptAsync(session, cancellationToken), clock.GetUtcNow());
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return removed;
    }

    private async Task<Result> ApplyAsync(CheckoutSession session, string code, CancellationToken cancellationToken)
    {
        var named = await redemptions.FindAsync(null, code, cancellationToken);
        return named.IsFailure
            ? named.Error
            : await discounts.ApplyAsync(session, named.Value.CouponId, named.Value.CodeId, session.CustomerId, await TaxExemptAsync(session, cancellationToken), cancellationToken);
    }

    private async Task<bool> TaxExemptAsync(CheckoutSession session, CancellationToken cancellationToken) =>
        session.CustomerId is { } customerId
        && await context.Customers.AsNoTracking().Where(row => row.Id == customerId).Select(row => row.IsTaxExempt).SingleAsync(cancellationToken);

    /// <summary>The provider sent the customer back (CHK-19): the payment is completed, which completes the session when it succeeded.</summary>
    public async Task<CheckoutReturn?> ReturnAsync(string token, Guid paymentId, IReadOnlyDictionary<string, string> values, CancellationToken cancellationToken)
    {
        var hash = CheckoutTokens.Hash(token);
        var session = await context.CheckoutSessions.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);
        if (session?.CustomerId is not { } customerId
            || await context.Payments.AsNoTracking().AnyAsync(payment => payment.Id == paymentId && payment.CheckoutSessionId == session.Id, cancellationToken) is false)
        {
            return null;
        }

        caller.Use(new CustomerCaller(customerId, CustomerSessionKind.Checkout, session.Id));
        var completed = await payments.CompleteAsync(paymentId, values, cancellationToken);
        return completed.IsFailure ? null : await StateAsync(session.Id, completed.Value, cancellationToken);
    }

    /// <summary>Where the page's polling stands (CHK-19): the session's completion, or the attempt's result.</summary>
    public async Task<CheckoutReturn?> StatusAsync(string token, CancellationToken cancellationToken)
    {
        var hash = CheckoutTokens.Hash(token);
        var session = await context.CheckoutSessions.AsNoTracking().SingleOrDefaultAsync(candidate => candidate.TokenHash == hash, cancellationToken);
        if (session is null)
        {
            return null;
        }

        var latest = await context.Payments.AsNoTracking().Where(payment => payment.CheckoutSessionId == session.Id)
            .OrderByDescending(payment => payment.CreatedAt).ThenByDescending(payment => payment.Id).FirstOrDefaultAsync(cancellationToken);
        return latest is null ? new CheckoutReturn(CheckoutReturnState.Pending, null, null) : await StateAsync(session.Id, latest, cancellationToken);
    }

    private async Task<CheckoutReturn> StateAsync(Guid sessionId, Payment payment, CancellationToken cancellationToken)
    {
        var session = await context.CheckoutSessions.AsNoTracking().SingleAsync(candidate => candidate.Id == sessionId, cancellationToken);
        if (session.Status == CheckoutStatus.Complete)
        {
            return new CheckoutReturn(CheckoutReturnState.Complete, session.SuccessUrlFor(), null);
        }

        if (payment is { Status: Domain.Payments.PaymentStatus.Succeeded, ConnectionId: { } connectionId }
            && registry.IsMerchantOfRecord(await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == connectionId, cancellationToken)))
        {
            // PAY-29, CHK-4: paid, and yet nothing was sold; the money goes back.
            var changed = await context.AttentionItems.AsNoTracking().AnyAsync(
                item => item.Kind == AttentionKind.SaleChanged && item.SubjectId == payment.Id, cancellationToken);
            return new CheckoutReturn(CheckoutReturnState.Failed, null, changed ? CheckoutPageErrors.SaleChanged.Code : Kimlik.KimlikPlanRule.Conflict.Code);
        }

        return payment.Status switch
        {
            Domain.Payments.PaymentStatus.Succeeded when payment.Purpose == PaymentPurpose.Setup && payment.PaymentMethodId is null =>
                new CheckoutReturn(CheckoutReturnState.Failed, null, CheckoutPageErrors.CardNotSaved.Code),

            // Otherwise a subscription session stays open after a successful payment only when the Kimlik plan rule refused it (CHK-4).
            Domain.Payments.PaymentStatus.Succeeded when session.Mode == CheckoutMode.Subscription =>
                new CheckoutReturn(CheckoutReturnState.Failed, null, Kimlik.KimlikPlanRule.Conflict.Code),
            Domain.Payments.PaymentStatus.Failed or Domain.Payments.PaymentStatus.Canceled => new CheckoutReturn(CheckoutReturnState.Failed, null, payment.FailureCode),
            _ => new CheckoutReturn(CheckoutReturnState.Pending, null, null),
        };
    }

    private List<(CheckoutDocument Session, LegalDocumentOptions Options)> Documents(CheckoutSession session) =>
    [
        .. session.Documents
            .Select(document => (Session: document, Options: options.Value.Documents.FirstOrDefault(configured => configured.Key == document.Key)))
            .Where(document => document.Options is not null)
            .Select(document => (document.Session, document.Options!)),
    ];

    /// <summary>The billing details the form gives (CHK-10), validated as customers are (CUS-4).</summary>
    private static Result<CustomerDetails> Details(CheckoutSession session, CheckoutView view, CheckoutSubmission submission)
    {
        var company = submission.Type == CustomerType.Company;
        if (string.IsNullOrWhiteSpace(submission.Email) || string.IsNullOrWhiteSpace(submission.Name)
            || (company && view.Seller is null && (string.IsNullOrWhiteSpace(submission.TaxId) || string.IsNullOrWhiteSpace(submission.TaxOffice)))
            || (view.CollectsAddress && (submission.Address is null || string.IsNullOrWhiteSpace(submission.Address.Line1) || string.IsNullOrWhiteSpace(submission.Address.City)
                || string.IsNullOrWhiteSpace(submission.Phone))))
        {
            return CheckoutPageErrors.Required;
        }

        var details = new CustomerDetails
        {
            Email = submission.Email,
            Name = submission.Name,
            Type = submission.Type,
            Phone = submission.Phone,
            TaxId = submission.TaxId,
            TaxOffice = company ? submission.TaxOffice : null,
            Address = submission.Address,
            Locale = view.Customer?.Locale ?? session.CustomerDetails?.Locale ?? submission.Locale,
            IsTaxExempt = view.Customer?.IsTaxExempt ?? false,
            KimlikSubscriber = view.Customer?.KimlikSubscriber ?? session.CustomerDetails?.KimlikSubscriber,
            Metadata = view.Customer?.Metadata,
        };
        return Customer.Validate(details) is { } invalid ? invalid : details;
    }

    /// <summary>
    /// Records the customer and their consents with the attempt, and writes the payment ahead (PAY-8); a trial without a
    /// card has nothing to pay and completes the session instead, returning no payment (CHK-25).
    /// </summary>
    private async Task<Result<(Payment Payment, ProviderConnection Connection)?>> WriteAheadAsync(
        Guid sessionId,
        CustomerDetails details,
        IReadOnlyList<(CheckoutDocument Session, LegalDocumentOptions Options)> documents,
        CheckoutSubmission submission,
        string cardStorageText,
        CancellationToken cancellationToken)
    {
        await using var transaction = await context.BeginTransactionAsync(cancellationToken);
        await locks.LockCheckoutSessionAsync(sessionId, cancellationToken);
        var session = await context.CheckoutSessions.SingleAsync(candidate => candidate.Id == sessionId, cancellationToken);
        var now = clock.GetUtcNow();
        if (session.Status != CheckoutStatus.Open || session.ExpiresAt <= now)
        {
            return CheckoutErrors.NotOpen;
        }

        if (await context.RoutedConnectionAsync(session.Currency, cancellationToken) is not { } connection)
        {
            return CheckoutErrors.CurrencyNotRouted;
        }

        if (connection.CheckoutsPausedAt is not null)
        {
            return CheckoutErrors.Paused;
        }

        var managed = registry.IsMerchantOfRecord(connection);
        if (managed && await NotSoldByProviderAsync(session, cancellationToken) is { } notSold)
        {
            return notSold;
        }

        var customer = await CustomerAsync(session, details, now, cancellationToken);
        if (customer.IsFailure)
        {
            return customer.Error;
        }

        var network = CheckoutProtection.NetworkOf(submission.IpAddress);
        if (await protection.CheckAttemptAsync(session, customer.Value.Id, network, now, cancellationToken) is { } limited)
        {
            return limited;
        }

        caller.Use(new CustomerCaller(customer.Value.Id, CustomerSessionKind.Checkout, session.Id));
        if (session.AttachCustomer(customer.Value.Id, customer.Value.IsTaxExempt, now) is { IsFailure: true } closed)
        {
            return closed.Error;
        }

        if (await discounts.RecheckAsync(session, customer.Value.Id, customer.Value.IsTaxExempt, cancellationToken) is { IsFailure: true })
        {
            // The customer and the quote without the discount are kept; the page shows the new total before any payment.
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return CheckoutPageErrors.DiscountRemoved;
        }

        if (await completion.KimlikConflictAsync(session, customer.Value, cancellationToken) is { } kimlikConflict)
        {
            // CHK-4: the customer subscribed to a Kimlik plan since the session was created; nothing is charged.
            return kimlikConflict;
        }

        var shown = new LegalDocumentCustomer(details.Name, details.Email, details.Type, details.TaxId, details.TaxOffice, details.Address, details.Phone);
        var evidence = new Dictionary<string, string>
        {
            ["amountDue"] = session.Quote.AmountDue.ToString(CultureInfo.InvariantCulture),
            ["currency"] = session.Currency,
            ["mode"] = session.Mode.ToString().ToLowerInvariant(),
        };
        foreach (var (document, configured) in documents.Where(document => submission.AcceptedDocuments.Contains(document.Session.Key)))
        {
            var html = configured.Template is { Count: > 0 }
                ? await renderer.RenderAsync(configured, submission.Locale, models.For(session, submission.Locale, shown), cancellationToken)
                : $"<a href=\"{LegalDocumentOptions.InLocale(configured.Url, submission.Locale)}\">{LegalDocumentOptions.InLocale(configured.Title, submission.Locale)}</a>";
            context.ConsentRecords.Add(ConsentRecord.ForDocument(
                customer.Value.Id,
                ConsentTypeOf(configured.Type),
                new DocumentShown(configured.Key, configured.Version, html),
                configured.CheckboxTextIn(submission.Locale),
                evidence,
                session.Id,
                submission.IpAddress,
                submission.UserAgent,
                now));
        }

        if (submission.ImmediateStart && pageOptions.Value.ImmediateStartConsent.Enabled && submission.Type == CustomerType.Individual)
        {
            context.ConsentRecords.Add(ConsentRecord.Create(
                customer.Value.Id, ConsentType.ImmediateStart, CheckoutTexts.ImmediateStart(pageOptions.Value, submission.Locale), evidence, submission.IpAddress, submission.UserAgent, now, session.Id));
        }

        if (submission.Marketing && pageOptions.Value.MarketingConsent.Enabled)
        {
            var text = CheckoutTexts.Marketing(pageOptions.Value, merchant.Value.DisplayName ?? string.Empty, submission.Locale);
            context.ConsentRecords.Add(ConsentRecord.Create(customer.Value.Id, ConsentType.Marketing, text, evidence, submission.IpAddress, submission.UserAgent, now, session.Id));
        }

        if (session.Subscription is { NeedsPayment: false } && !managed)
        {
            await completion.CompleteTrialAsync(session, customer.Value.Id, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Result.Success<(Payment, ProviderConnection)?>(null);
        }

        // A merchant of record keeps the card itself, under its own terms.
        var savesCard = SavesCard(session) && !managed;
        ConsentRecord? cardStorage = null;
        if (savesCard)
        {
            cardStorage = ConsentRecord.Create(customer.Value.Id, ConsentType.CardStorage, cardStorageText, evidence, submission.IpAddress, submission.UserAgent, now, session.Id);
            context.ConsentRecords.Add(cardStorage);
        }

        // A setup saves a card for nothing now: for setup sessions and for a trial that collects a card (CHK-14). Without
        // native support it charges the connection's verification amount, which is given back at once (ADP-15). A
        // merchant of record charges nothing for a trial either; otherwise its total depends on the tax (PAY-27).
        var setup = session.Mode == CheckoutMode.Setup || session.Subscription is { HasTrial: true };
        long? setupAmount = setup && !managed && registry.Find(connection.Provider) is { } provider ? CardSetups.AmountFor(connection, provider, session.Currency) : 0;
        if (setupAmount is null)
        {
            return CheckoutErrors.NotSupportedByConnection("save cards without a payment");
        }

        var payment = Payment.ForCustomer(
            customer.Value.Id,
            null,
            session.Id,
            connection.Id,
            setup ? setupAmount.Value : managed ? session.Quote.Subtotal : session.Quote.AmountDue,
            session.Currency,
            setup ? PaymentPurpose.Setup : PaymentPurpose.Charge,
            saveCard: savesCard,
            cardStorage?.Id,
            now + paymentOptions.Value.CustomerActionTimeout,
            new CustomerCaller(customer.Value.Id, CustomerSessionKind.Checkout, session.Id).ToActor(),
            now,
            network);
        context.Payments.Add(payment);
        session.RecordAttempt(now);
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (payment, connection);
    }

    /// <summary>
    /// Why a merchant of record cannot sell a session that was created for another connection, before the currency was
    /// routed anew (CHK-34); sessions created for one were checked then.
    /// </summary>
    private async Task<Error?> NotSoldByProviderAsync(CheckoutSession session, CancellationToken cancellationToken)
    {
        if (session.Mode == CheckoutMode.Setup)
        {
            return CheckoutErrors.NotSupportedByConnection("save cards without a payment");
        }

        if (session.CouponId is not null)
        {
            return CheckoutErrors.NotSupportedByConnection("take Tahsil's coupons");
        }

        var priceIds = session.Items.Select(item => item.PriceId).ToList();
        return await context.Prices.AsNoTracking().AnyAsync(price => priceIds.Contains(price.Id) && price.UsageType == Domain.Catalog.UsageType.Metered, cancellationToken)
            ? CheckoutErrors.NotSupportedByConnection("bill metered prices")
            : null;
    }

    /// <summary>The session's customer with the submitted details, or a customer found or created for them (CHK-2).</summary>
    private async Task<Result<Customer>> CustomerAsync(CheckoutSession session, CustomerDetails details, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var externalId = session.CustomerDetails?.ExternalId;
        var subscriber = details.KimlikSubscriber;
        var customer = session.CustomerId is { } customerId
            ? await context.Customers.SingleAsync(row => row.Id == customerId, cancellationToken)
            : await context.Customers.SingleOrDefaultAsync(
                row => (externalId != null && row.ExternalId == externalId)
                    || (subscriber != null && row.KimlikSubscriberType == subscriber.Type && row.KimlikSubscriberId == subscriber.Id),
                cancellationToken);
        if (customer is null)
        {
            var created = Customer.Create(externalId, details, customers.EncryptTaxId, now);
            if (created.IsFailure)
            {
                return created.Error;
            }

            customer = created.Value;
            context.Customers.Add(customer);
            caller.Use(new CustomerCaller(customer.Id, CustomerSessionKind.Checkout, session.Id));
            audit.Record(
                Domain.Auditing.AuditActions.CustomerCreated,
                Domain.Auditing.AuditSubject.Of(Domain.Auditing.AuditSubjects.Customer, customer.Id),
                new Dictionary<string, object?> { ["externalId"] = customer.ExternalId },
                customerId: customer.Id);
            return customer;
        }

        caller.Use(new CustomerCaller(customer.Id, CustomerSessionKind.Checkout, session.Id));
        var before = (customer.Email, customer.Name, customer.Type, customer.Phone, customer.TaxOffice, customer.Address, customers.ToResponse(customer).TaxId);
        if (customer.Update(details with { IsTaxExempt = customer.IsTaxExempt, Locale = customer.Locale }, customers.EncryptTaxId, now) is { IsFailure: true } invalid)
        {
            return invalid.Error;
        }

        var changed = new List<string>();
        AddIf(changed, "email", before.Email != customer.Email);
        AddIf(changed, "name", before.Name != customer.Name);
        AddIf(changed, "type", before.Type != customer.Type);
        AddIf(changed, "phone", before.Phone != customer.Phone);
        AddIf(changed, "taxOffice", before.TaxOffice != customer.TaxOffice);
        AddIf(changed, "address", before.Address != customer.Address);
        AddIf(changed, "taxId", before.TaxId != Text.Normalize(details.TaxId));
        if (changed.Count > 0)
        {
            audit.Record(
                Domain.Auditing.AuditActions.CustomerUpdated,
                Domain.Auditing.AuditSubject.Of(Domain.Auditing.AuditSubjects.Customer, customer.Id),
                new Dictionary<string, object?> { ["changed"] = changed },
                customerId: customer.Id);
            await ProviderCustomers.QueueUpdateAsync(context, outbox, customer.Id, changed, cancellationToken);
        }

        return customer;
    }

    private static void AddIf(List<string> changed, string field, bool condition)
    {
        if (condition)
        {
            changed.Add(field);
        }
    }

    private static ConsentType ConsentTypeOf(string type) => type switch
    {
        "pre_information" => ConsentType.PreInformation,
        "distance_sales_contract" => ConsentType.DistanceSalesContract,
        "subscription_contract" => ConsentType.SubscriptionContract,
        PrivacyNotice => ConsentType.PrivacyNoticeShown,
        _ => ConsentType.Custom,
    };
}
