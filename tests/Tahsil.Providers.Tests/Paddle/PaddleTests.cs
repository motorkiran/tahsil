using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Tahsil.Domain.Money;
using Tahsil.Providers.Abstractions;
using Tahsil.Providers.Paddle;
using Tahsil.Providers.Tests.Recorded;

namespace Tahsil.Providers.Tests.Paddle;

/// <summary>The Paddle adapter against its signature vector and exchanges in the shapes of Paddle's API reference (docs/specs/providers/paddle.md).</summary>
public sealed class PaddleTests
{
    private const string Reference = "0199c0de0000700080000000000000a1";
    private const string RefundReference = "0199c0de0000700080000000000000b1";
    private const string Transaction = "txn_01hv8wptq8987qeep44cyrewp9";
    private const string Subscription = "sub_01hv8x29kz0t586xy6zn1a62ny";
    private const string Customer = "ctm_01hv8wt8nffez4p2t6typn4a5j";
    private const string Plan = "0199c0de-0000-7000-8000-0000000000f1|-|1|2990|USD|1 month";

    // Put together here, so that scanners for leaked secrets do not take it for a real one.
    private static readonly string Secret = string.Join('_', "pdl", "ntfset", "01gkdqwsqvjz0v3xqvzp3ff5kw", "test", "secret");
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid PlanPrice = Guid.Parse("0199c0de-0000-7000-8000-0000000000f1");
    private static readonly Guid SeatPrice = Guid.Parse("0199c0de-0000-7000-8000-0000000000f2");
    private static readonly Uri ReturnUrl = new("https://billing.example.com/checkout/cs_x/return/1?a=1&b=</script>");

    private readonly FakeTimeProvider _time = new(Now);
    private readonly PaddleProvider _paddle = new() { CompletionWaits = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] };

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Requirement", "PDL-21")]
    public void Signatures_FollowTheVector()
    {
        var body = Encoding.UTF8.GetBytes("""{"event_id":"evt_01hv8wptq8987qeep44cyrewp9","event_type":"transaction.completed"}""");
        const string Vector = "6fe599e446a8a7b24ba68a22ee1c9f442dcc5c107a91128b1188f149a17877af";
        var at = DateTimeOffset.FromUnixTimeSeconds(1_798_156_800);

        PaddleSignature.IsValid($"ts=1798156800;h1={Vector}", body, Secret, at.AddMinutes(5)).ShouldBeTrue();
        PaddleSignature.IsValid($"ts=1798156800;h1=deadbeef;h1={Vector}", body, Secret, at).ShouldBeTrue("two signatures while a secret is rotated");
        PaddleSignature.IsValid($"ts=1798156800;h1={Vector}", body, Secret, at.AddSeconds(301)).ShouldBeFalse("older than five minutes");
        PaddleSignature.IsValid($"ts=1798156800;h1={Vector}", body, Secret, at.AddSeconds(-301)).ShouldBeFalse("from the future");
        PaddleSignature.IsValid($"ts=1798156800;h1={Vector}", body, "another", at).ShouldBeFalse();
        PaddleSignature.IsValid($"ts=1798156801;h1={Vector}", body, Secret, at).ShouldBeFalse("the time is signed too");
        PaddleSignature.IsValid($"ts=99999999999999999999;h1={Vector}", body, Secret, at).ShouldBeFalse();
        PaddleSignature.IsValid("ts=9223372036854775807;h1=00", body, Secret, at).ShouldBeFalse("a time beyond the calendar is refused, not an error");
        PaddleSignature.IsValid($"h1={Vector}", body, Secret, at).ShouldBeFalse();
        PaddleSignature.IsValid(null, body, Secret, at).ShouldBeFalse();
    }

    [Fact]
    [Trait("Requirement", "PDL-1")]
    public void AKeyOrTokenOfTheOtherEnvironment_IsFoundWithoutACall()
    {
        FieldProblem? Check(ProviderEnvironment environment, string key, string token) => _paddle.CheckConnection(
            environment, new Dictionary<string, string> { ["apiKey"] = key }, new Dictionary<string, string> { ["clientToken"] = token });

        Check(ProviderEnvironment.Sandbox, "pdl_sdbx_x", "test_x").ShouldBeNull();
        Check(ProviderEnvironment.Production, "pdl_live_x", "live_x").ShouldBeNull();
        Check(ProviderEnvironment.Production, "pdl_sdbx_x", "live_x")!.Key.ShouldBe("apiKey");
        Check(ProviderEnvironment.Sandbox, "pdl_live_x", "test_x")!.Key.ShouldBe("apiKey");
        Check(ProviderEnvironment.Production, "pdl_live_x", "test_x")!.Key.ShouldBe("clientToken");
        Check(ProviderEnvironment.Sandbox, "pdl_sdbx_x", "live_x")!.Key.ShouldBe("clientToken");
    }

    [Fact]
    [Trait("Requirement", "PDL-25")]
    public void EveryCurrency_HasTahsilsMinorUnits_AndAMinimum()
    {
        foreach (var currency in _paddle.Descriptor.Currencies)
        {
            PaddleMoney.Exponent(currency).ShouldBe(Currency.Get(currency).Exponent, currency);
            _paddle.Descriptor.MinimumAmounts[currency].ShouldBeGreaterThan(0, currency);
        }

        _paddle.Descriptor.Currencies.ShouldNotContain("RUB", "Paddle lists it but does not sell to Russia");
    }

    [Theory]
    [Trait("Requirement", "PDL-22")]
    [InlineData("not_enough_balance", FailureCode.InsufficientFunds)]
    [InlineData("declined", FailureCode.CardDeclined)]
    [InlineData("expired_card", FailureCode.ExpiredCard)]
    [InlineData("invalid_payment_details", FailureCode.InvalidCard)]
    [InlineData("blocked_card", FailureCode.LostOrStolen)]
    [InlineData("fraud", FailureCode.FraudSuspected)]
    [InlineData("prepaid_card_not_supported", FailureCode.CardNotSupported)]
    [InlineData("canceled", FailureCode.AuthorizationRevoked)]
    [InlineData("authentication_failed", FailureCode.AuthenticationFailed)]
    [InlineData("payment_attempt_expired", FailureCode.Abandoned)]
    [InlineData("issuer_unavailable", FailureCode.ProcessingError)]
    [InlineData("invalid_amount", FailureCode.InvalidRequest)]
    [InlineData("psp_error", FailureCode.ProviderError)]
    [InlineData("something_new", FailureCode.CardDeclined)]
    public void DeclinedPayments_MapToTahsilsCodes(string code, FailureCode failure) => PaddleFailures.Payment(code).ShouldBe(failure);

    [Theory]
    [Trait("Requirement", "PDL-18")]
    [Trait("Requirement", "PDL-3")]
    [InlineData(400, "subscription_payment_declined", ManagedRefusal.PaymentDeclined)]
    [InlineData(500, "subscription_payment_provider_unavailable", ManagedRefusal.Unavailable)]
    [InlineData(429, "subscription_immediate_charge_hour_limit_exceeded", ManagedRefusal.Unavailable)]
    [InlineData(429, "too_many_requests", ManagedRefusal.Unavailable)]
    [InlineData(503, "service_unavailable", ManagedRefusal.Unavailable)]
    [InlineData(400, "subscription_locked_renewal", ManagedRefusal.Locked)]
    [InlineData(409, "concurrent_modification", ManagedRefusal.Locked)]
    [InlineData(400, "subscription_locked_consent_review_period", ManagedRefusal.Locked)]
    [InlineData(400, "subscription_outstanding_pending_refund", ManagedRefusal.Locked)]
    [InlineData(400, "subscription_update_when_canceled", ManagedRefusal.InvalidState)]
    [InlineData(400, "subscription_not_active", ManagedRefusal.InvalidState)]
    [InlineData(409, "customer_already_exists", ManagedRefusal.Conflict)]
    [InlineData(404, "not_found", ManagedRefusal.NotFound)]
    [InlineData(500, "internal_error", ManagedRefusal.Unknown)]
    [InlineData(502, null, ManagedRefusal.Unknown)]
    [InlineData(0, null, ManagedRefusal.Unknown)]
    [InlineData(200, null, ManagedRefusal.Unknown)]
    [InlineData(400, "invalid_field", ManagedRefusal.Other)]
    public void RefusedChanges_SayWhatHappened(int status, string? code, ManagedRefusal refusal) =>
        PaddleFailures.Refused<ManagedSubscription>(new PaddleAnswer { Status = status, Code = code }, change: true).Refusal.ShouldBe(refusal);

    [Fact]
    [Trait("Requirement", "PDL-2")]
    [Trait("Requirement", "PDL-4")]
    public async Task TheConnectionTest_SellsAndCancelsADraft_AndNamesTheFirstProblem()
    {
        var handler = new RecordedExchangeHandler("paddle/connection.json");
        var context = Context(handler);

        var good = await _paddle.TestConnectionAsync(context, CancellationToken);
        var invalid = await _paddle.TestConnectionAsync(context, CancellationToken);
        var live = await _paddle.TestConnectionAsync(context, CancellationToken);
        var missing = await _paddle.TestConnectionAsync(context, CancellationToken);
        var noLink = await _paddle.TestConnectionAsync(context, CancellationToken);
        var silent = await _paddle.TestConnectionAsync(context, CancellationToken);

        handler.AssertComplete();
        good.ShouldBe(ConnectionTestResult.Success);
        invalid.FailureCode.ShouldBe("invalid_credentials");
        live.FailureCode.ShouldBe("environment_mismatch");
        (missing.FailureCode, missing.Message).ShouldBe(
            ("missing_permissions", "The API key lacks these permissions: transaction.write, subscription.write, adjustment.write."), "write access to addresses includes reading them");
        noLink.FailureCode.ShouldBe("transaction_default_checkout_url_not_set");
        silent.FailureCode.ShouldBe("unreachable");
    }

    [Fact]
    [Trait("Requirement", "PDL-5")]
    [Trait("Requirement", "PDL-6")]
    [Trait("Requirement", "PDL-7")]
    [Trait("Requirement", "PDL-8")]
    [Trait("Requirement", "PDL-9")]
    public async Task ASubscription_IsOffered_WithItsOwnPricesAndTrial()
    {
        var handler = new RecordedExchangeHandler("paddle/start-subscription.json");
        var seats = new SaleLine
        {
            PriceId = SeatPrice,
            PriceKey = "seats",
            PriceName = "Monthly",
            ProductName = "Seats",
            ProductDescription = "Extra seats",
            ProductMetadata = new Dictionary<string, string> { ["paddle_tax_category"] = "standard" },
            Quantity = 12,
            Amount = 10_001,
            Tax = TaxBehavior.Inclusive,
            Interval = new SaleInterval(SaleIntervalUnit.Month, 1),
        };

        var trial = Start(new Sale([PlanLine(), seats], 14)) with { Amount = new Amount(0, "USD", 2), Purpose = PaymentPurpose.Setup };
        var started = await _paddle.StartAsync(Context(handler), trial, CancellationToken);

        handler.AssertComplete();
        started.Failure.ShouldBeNull();
        started.ProviderCustomer.ShouldBe(Customer);
        started.ProviderData["transactionId"].ShouldBe(Transaction);
        started.ProviderData["items"].ShouldBe($"{Plan} after a trial;0199c0de-0000-7000-8000-0000000000f2|12|1|10001|USD|1 month after a trial", "a tiered line is one unit with its real quantity beside it");
    }

    [Fact]
    [Trait("Requirement", "PDL-10")]
    public void TheCheckout_OpensOverThePage_AndEscapesWhatItIsGiven()
    {
        var embed = PaddleScripts.Checkout(Context(new RecordedExchangeHandler(Nothing)), Transaction, ReturnUrl, "tr").ShouldBeOfType<Presentation.Embed>();

        embed.Scripts.ShouldBe([new Uri("https://cdn.paddle.com/paddle/v2/paddle.js")]);
        embed.Html.ShouldContain("<script nonce=\"{nonce}\">");
        embed.Html.ShouldContain("Paddle.Environment.set(\"sandbox\")");
        embed.Html.ShouldContain("token: \"test_token\"");
        embed.Html.ShouldContain($"transactionId: \"{Transaction}\"");
        embed.Html.ShouldContain("allowLogout: false");
        embed.Html.ShouldContain("Ödemeye geç");
        embed.Html.Split("</script>").Length.ShouldBe(2, "the return address cannot end the script");

        var live = PaddleScripts.Checkout(Context(new RecordedExchangeHandler(Nothing), ProviderEnvironment.Production), Transaction, ReturnUrl, "en").ShouldBeOfType<Presentation.Embed>();
        live.Html.ShouldNotContain("Environment.set");
        live.Html.ShouldContain("Continue to payment");
    }

    [Fact]
    [Trait("Requirement", "PDL-19")]
    [Trait("Requirement", "PDL-24")]
    public void ThePaymentLinkPage_LetsPaddleOpenTheTransactionOfTheAddress()
    {
        var embed = _paddle.PaymentLinkPage(Context(new RecordedExchangeHandler(Nothing)), "en").ShouldBeOfType<Presentation.Embed>();

        embed.Html.ShouldContain("_ptxn");
        embed.Html.ShouldContain("There is nothing to pay here.");
        embed.Html.ShouldNotContain("Checkout.open", Case.Sensitive, "Paddle.js opens it by itself");
        embed.Html.ShouldNotContain("customerAuthToken", Case.Insensitive);
        _paddle.PaymentLinkQuery(Transaction).ShouldBe($"_ptxn={Transaction}");
    }

    [Fact]
    [Trait("Requirement", "PDL-5")]
    public async Task AnEmailPaddleAlreadyKnows_SharesItsCustomer_AndAnArchivedOneComesBack()
    {
        var handler = new RecordedExchangeHandler("paddle/start-existing-customer.json");

        var started = await _paddle.StartAsync(Context(handler), Start(OneTime()), CancellationToken);

        handler.AssertComplete();
        started.ProviderCustomer.ShouldBe(Customer);
        started.Presentation.ShouldNotBeNull();
    }

    [Fact]
    [Trait("Requirement", "PDL-3")]
    [Trait("Requirement", "PDL-13")]
    public async Task AStartPaddleRefuses_ChargesNothing_AndSaysWhy()
    {
        var handler = new RecordedExchangeHandler("paddle/start-refused.json");
        var context = Context(handler);

        var email = await _paddle.StartAsync(context, Start(OneTime()), CancellationToken);
        var small = await _paddle.StartAsync(context, Start(OneTime(), Customer), CancellationToken);
        var limited = await _paddle.StartAsync(context, Start(OneTime(), Customer), CancellationToken);
        var silent = await _paddle.StartAsync(context, Start(OneTime(), Customer), CancellationToken);
        var category = await _paddle.StartAsync(
            context, Start(new Sale([PlanLine() with { ProductMetadata = new Dictionary<string, string> { ["paddle_tax_category"] = "food" } }]), Customer), CancellationToken);

        handler.AssertComplete();
        (email.Failure!.FailureCode, email.Failure.ProviderFailureCode).ShouldBe((FailureCode.InvalidRequest, "customer_email_domain_not_allowed"));
        (small.Failure!.FailureCode, small.ProviderCustomer).ShouldBe((FailureCode.InvalidRequest, Customer));
        limited.Failure!.FailureCode.ShouldBe(FailureCode.ProviderUnavailable);
        limited.Failure.ProviderFailureMessage!.ShouldEndWith("Try again in 42 seconds.");
        (silent.Failure!.Status, silent.Failure.FailureCode).ShouldBe((PaymentStatus.Failed, FailureCode.ProviderUnavailable), "nobody was shown it, so nobody can pay it");
        category.Failure!.ProviderFailureMessage!.ShouldContain("'Pro'");
    }

    [Fact]
    [Trait("Requirement", "PDL-11")]
    [Trait("Requirement", "PDL-22")]
    [Trait("Requirement", "PDL-23")]
    public async Task APaidTransaction_IsWaitedFor_AndBringsItsSubscription()
    {
        var handler = new RecordedExchangeHandler("paddle/complete.json");

        var outcome = await _paddle.CompleteAsync(Context(handler), Complete(), CancellationToken);

        handler.AssertComplete();
        (outcome.Status, outcome.ProviderPaymentId, outcome.ChargedAmount, outcome.SaleChanged).ShouldBe((PaymentStatus.Succeeded, Transaction, new Amount(3_289, "USD", 2), null));
        var transaction = outcome.Transaction!;
        (transaction.Status, transaction.Reason, transaction.InvoiceNumber).ShouldBe((ManagedTransactionStatus.Completed, ManagedTransactionReason.SubscriptionCreate, "325-10566"));
        (transaction.Subtotal, transaction.Tax, transaction.Total, transaction.Charged, transaction.Fee, transaction.Earnings).ShouldBe((2_990L, 299L, 3_289L, 3_289L, (long?)214L, (long?)2_776L));
        transaction.FailedAttempts.ShouldBe(1);
        transaction.LastAttempt.ShouldBe(new ManagedAttempt { Succeeded = true, At = Now.AddSeconds(70), CardBrand = "visa", CardLast4 = "4242", CardExpMonth = 12, CardExpYear = 2030 });
        var line = transaction.Lines.ShouldHaveSingleItem();
        (line.PriceId, line.Name, line.Quantity, line.Recurring, line.TaxPercentage, line.Total).ShouldBe((PlanPrice, "Pro (Monthly)", 1, true, 10m, 3_289L));
        var subscription = outcome.Subscription!;
        (subscription.Id, subscription.Status, subscription.ProviderCustomer).ShouldBe((Subscription, ManagedSubscriptionStatus.Active, Customer));
        (subscription.PeriodStart, subscription.PeriodEnd).ShouldBe((Now.AddSeconds(70), Now.AddMonths(1).AddSeconds(70)));
        subscription.Items.ShouldBe([new ManagedItem(PlanPrice, 1, "Pro (Monthly)")]);
    }

    [Fact]
    [Trait("Requirement", "PDL-11")]
    [Trait("Requirement", "PDL-12")]
    public async Task EveryOtherStateOfATransaction_HasItsOutcome()
    {
        var handler = new RecordedExchangeHandler("paddle/complete-states.json");
        var context = Context(handler);

        var open = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var canceled = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var processing = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var changed = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var once = await _paddle.CompleteAsync(context, Complete("0199c0de-0000-7000-8000-0000000000f1|-|1|2990|USD|once"), CancellationToken);
        var silent = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var unread = await _paddle.CompleteAsync(context, Complete(), CancellationToken);

        handler.AssertComplete();
        open.Status.ShouldBe(PaymentStatus.Pending, "a decline is Paddle's to show while its checkout is open");
        (canceled.Status, canceled.FailureCode).ShouldBe((PaymentStatus.Failed, FailureCode.Abandoned));
        processing.Status.ShouldBe(PaymentStatus.Pending);
        changed.Status.ShouldBe(PaymentStatus.Succeeded);
        changed.SaleChanged.ShouldBe($"offered {Plan}, sold {Plan.Replace("2990", "100", StringComparison.Ordinal)}");
        (once.Status, once.Subscription, once.Transaction!.Reason, once.SaleChanged).ShouldBe((PaymentStatus.Succeeded, null, ManagedTransactionReason.Checkout, null));
        silent.Status.ShouldBe(PaymentStatus.Unknown);
        unread.Status.ShouldBe(PaymentStatus.Pending, "without its subscription the purchase cannot be fulfilled yet");
    }

    [Fact]
    [Trait("Requirement", "PDL-12")]
    public async Task ADiscountOrATrialNobodyOffered_IsADifferentSale()
    {
        var handler = new RecordedExchangeHandler("paddle/complete-changed.json");
        var context = Context(handler);

        var discounted = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var reduced = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var tried = await _paddle.CompleteAsync(context, Complete(), CancellationToken);
        var offered = await _paddle.CompleteAsync(context, Complete($"{Plan} after a trial"), CancellationToken);

        handler.AssertComplete();
        discounted.SaleChanged.ShouldBe("offered without a discount, sold with dsc_01hv6scyf7qdnzcdq01t2y8dx4 of 1000");
        reduced.SaleChanged.ShouldBe("offered without a discount, sold with one of 1");
        tried.SaleChanged.ShouldBe($"offered {Plan}, sold {Plan} after a trial");
        (offered.Status, offered.SaleChanged).ShouldBe((PaymentStatus.Succeeded, null));
    }

    [Fact]
    [Trait("Requirement", "PDL-14")]
    public async Task APayment_IsFoundByItsTransaction_OrByReference()
    {
        var handler = new RecordedExchangeHandler("paddle/find-payment.json");
        var context = Context(handler);
        var byCustomer = new PaymentQuery(Reference, null, Now) { ProviderCustomer = Customer };

        var known = await _paddle.FindPaymentAsync(context, Query(), CancellationToken);
        var unseen = await _paddle.FindPaymentAsync(context, byCustomer, CancellationToken);
        var none = await _paddle.FindPaymentAsync(context, byCustomer, CancellationToken);
        var missing = await _paddle.FindPaymentAsync(context, Query(), CancellationToken);
        var silent = await _paddle.FindPaymentAsync(context, Query(), CancellationToken);
        var nothingToAsk = await _paddle.FindPaymentAsync(context, new PaymentQuery(Reference, null, Now), CancellationToken);

        handler.AssertComplete();
        known.ShouldBeOfType<PaymentLookup.Found>().Outcome.Status.ShouldBe(PaymentStatus.Succeeded);
        var closed = unseen.ShouldBeOfType<PaymentLookup.Found>().Outcome;
        (closed.Status, closed.FailureCode).ShouldBe((PaymentStatus.Failed, FailureCode.NotSubmitted), "the customer never saw it, so it is closed");
        none.ShouldBeOfType<PaymentLookup.NotFound>();
        missing.ShouldBeOfType<PaymentLookup.NotFound>();
        silent.ShouldBeOfType<PaymentLookup.Unavailable>();
        nothingToAsk.ShouldBeOfType<PaymentLookup.NotFound>();
    }

    [Fact]
    [Trait("Requirement", "PDL-15")]
    public async Task AnUnpaidTransaction_IsClosed_AndAPaidOneSaysSo()
    {
        var handler = new RecordedExchangeHandler("paddle/cancel-payment.json");
        var context = Context(handler);

        var closed = await _paddle.CancelPaymentAsync(context, Query(), CancellationToken);
        var late = await _paddle.CancelPaymentAsync(context, Query(), CancellationToken);
        var silent = await _paddle.CancelPaymentAsync(context, Query(), CancellationToken);

        handler.AssertComplete();
        (closed.Status, closed.FailureCode).ShouldBe((PaymentStatus.Failed, FailureCode.Abandoned));
        (late.Status, late.ChargedAmount!.MinorUnits).ShouldBe((PaymentStatus.Succeeded, 3_289));
        silent.Status.ShouldBe(PaymentStatus.Unknown);
    }

    [Fact]
    [Trait("Requirement", "PDL-16")]
    public async Task Refunds_AreAdjustments_FullOrSpreadOverTheLines()
    {
        var handler = new RecordedExchangeHandler("paddle/refunds.json");
        var context = Context(handler);

        var full = await _paddle.RefundAsync(context, Refund(3_289), CancellationToken);
        var partial = await _paddle.RefundAsync(context, Refund(1_000), CancellationToken);
        var repeated = await _paddle.RefundAsync(context, Refund(3_289), CancellationToken);
        var blocked = await _paddle.RefundAsync(context, Refund(3_289), CancellationToken);
        var tooMuch = await _paddle.RefundAsync(context, Refund(3_289), CancellationToken);
        var silent = await _paddle.RefundAsync(context, Refund(3_289), CancellationToken);

        handler.AssertComplete();
        (full.Status, full.ProviderRefundId).ShouldBe((RefundStatus.Succeeded, "adj_01hvgf2s84dr6reszzg29zbvcm"));
        partial.Status.ShouldBe(RefundStatus.Pending, "it waits for Paddle's approval");
        repeated.Status.ShouldBe(RefundStatus.Succeeded, "the reference was already refunded");
        (blocked.Status, blocked.FailureCode).ShouldBe((RefundStatus.Failed, "refund.in_progress"));
        (tooMuch.Status, tooMuch.FailureCode).ShouldBe((RefundStatus.Failed, "invalid_request"));
        silent.Status.ShouldBe(RefundStatus.Unknown);
    }

    [Fact]
    [Trait("Requirement", "PDL-17")]
    public async Task ARefund_IsFoundByReferenceOrByItsId()
    {
        var handler = new RecordedExchangeHandler("paddle/find-refund.json");
        var context = Context(handler);

        var pending = await _paddle.FindRefundAsync(context, new RefundQuery(RefundReference, Reference, null, Transaction, Now), CancellationToken);
        var rejected = await _paddle.FindRefundAsync(context, new RefundQuery(RefundReference, Reference, "adj_01hvgf2s84dr6reszzg29zbvcm", Transaction, Now), CancellationToken);
        var none = await _paddle.FindRefundAsync(context, new RefundQuery(RefundReference, Reference, null, Transaction, Now), CancellationToken);

        handler.AssertComplete();
        pending.ShouldBeOfType<RefundLookup.Found>().Outcome.Status.ShouldBe(RefundStatus.Pending);
        var refused = rejected.ShouldBeOfType<RefundLookup.Found>().Outcome;
        (refused.Status, refused.FailureCode, refused.FailureMessage).ShouldBe((RefundStatus.Failed, "provider_error", "Paddle rejected the refund."));
        none.ShouldBeOfType<RefundLookup.NotFound>();
    }

    [Fact]
    [Trait("Requirement", "PDL-18")]
    [Trait("Requirement", "PDL-23")]
    public async Task ASubscription_IsReadCanceledKeptAndMoved()
    {
        var handler = new RecordedExchangeHandler("paddle/subscription.json");
        var context = Context(handler);

        var trialing = await _paddle.GetSubscriptionAsync(context, Subscription, CancellationToken);
        var planned = await _paddle.CancelAsync(context, Subscription, atPeriodEnd: true, CancellationToken);
        var kept = await _paddle.KeepAsync(context, Subscription, CancellationToken);
        var canceled = await _paddle.CancelAsync(context, Subscription, atPeriodEnd: false, CancellationToken);
        var moved = await _paddle.ChangeTrialEndAsync(context, Subscription, new DateTimeOffset(2027, 1, 20, 9, 0, 0, TimeSpan.Zero), CancellationToken);
        var activated = await _paddle.ChangeTrialEndAsync(context, Subscription, null, CancellationToken);
        var card = await _paddle.StartCardUpdateAsync(context, Subscription, ReturnUrl, "en", CancellationToken);
        var invoice = await _paddle.GetInvoiceDocumentAsync(context, Transaction, CancellationToken);

        handler.AssertComplete();
        (trialing.Value!.Status, trialing.Value.TrialEnd, trialing.Value.PeriodEnd).ShouldBe((ManagedSubscriptionStatus.Trialing, Now.AddDays(14).AddSeconds(70), Now.AddDays(14).AddSeconds(70)));
        planned.Value!.CancelAt.ShouldBe(Now.AddMonths(1).AddSeconds(70));
        kept.Value!.CancelAt.ShouldBeNull();
        (canceled.Value!.Status, canceled.Value.CanceledAt).ShouldBe((ManagedSubscriptionStatus.Canceled, Now.AddDays(1)));
        moved.IsOk.ShouldBeTrue();
        activated.Value!.Status.ShouldBe(ManagedSubscriptionStatus.Active);
        card.Value.ShouldBeOfType<Presentation.Embed>().Html.ShouldContain(Transaction);
        invoice.Value!.Host.ShouldBe("paddle-sandbox-invoices.s3.amazonaws.com");
    }

    [Fact]
    [Trait("Requirement", "PDL-5")]
    [Trait("Requirement", "PDL-18")]
    public async Task ACustomer_IsChangedOnlyWhenItWasMadeForThisOne()
    {
        var handler = new RecordedExchangeHandler("paddle/customer.json");
        var context = Context(handler);

        var changed = await _paddle.UpdateCustomerAsync(context, Customer, CustomerInfo(), CancellationToken);
        var taken = await _paddle.UpdateCustomerAsync(context, Customer, CustomerInfo(), CancellationToken);
        var older = await _paddle.UpdateCustomerAsync(context, Customer, CustomerInfo(), CancellationToken);
        var foreign = await _paddle.UpdateCustomerAsync(context, Customer, CustomerInfo(), CancellationToken);

        handler.AssertComplete();
        changed.Value.ShouldBe(Customer);
        (taken.Refusal, taken.Code).ShouldBe((ManagedRefusal.Conflict, "customer_already_exists"));
        (older.Refusal, older.Code).ShouldBe((ManagedRefusal.Conflict, "customer_not_made_here"), "it was found by an email address that nobody verified");
        (foreign.Refusal, foreign.Code).ShouldBe((ManagedRefusal.Conflict, "customer_not_made_here"));
    }

    [Fact]
    [Trait("Requirement", "PDL-18")]
    [Trait("Requirement", "PDL-22")]
    public async Task ASubscriptionsHistory_HasItsChargesAndRefunds_ButNoCardChanges()
    {
        var handler = new RecordedExchangeHandler("paddle/history.json");

        var history = await _paddle.GetHistoryAsync(Context(handler), Subscription, new DateTimeOffset(2026, 12, 25, 0, 0, 0, TimeSpan.Zero), CancellationToken);

        handler.AssertComplete();
        history.Value!.Transactions.Select(transaction => transaction.Reason).ShouldBe([ManagedTransactionReason.SubscriptionCreate, ManagedTransactionReason.SubscriptionCycle]);
        (history.Value.Transactions[1].Total, history.Value.Transactions[1].Credit, history.Value.Transactions[1].Charged).ShouldBe((3_289L, 500L, 2_789L));
        var chargeback = history.Value.Refunds.ShouldHaveSingleItem("a credit gives no money back");
        (chargeback.Kind, chargeback.Amount.MinorUnits, chargeback.TransactionId).ShouldBe((ProviderRefundKind.Chargeback, 3_289, Transaction));
    }

    [Fact]
    [Trait("Requirement", "PDL-18")]
    public async Task APreview_ShowsWhatIsChargedNowAndNext_AsTheChangeWouldBeMade()
    {
        var handler = new RecordedExchangeHandler("paddle/change-preview.json");
        var context = Context(handler);

        var preview = await _paddle.PreviewChangeAsync(context, Change(ManagedProration.AlwaysInvoice, PlanLine(), SeatLine()), CancellationToken);
        var small = await _paddle.PreviewChangeAsync(context, Change(ManagedProration.AlwaysInvoice, PlanLine(), SeatLine()), CancellationToken);
        var renewal = await _paddle.PreviewRenewalAsync(context, Subscription, CancellationToken);

        handler.AssertComplete();
        (preview.Value!.Immediate!.Charged, preview.Value.Next!.Total, preview.Value.Credit).ShouldBe((1_065L, 4_939L, 0L));
        var line = preview.Value.Immediate.Lines.ShouldHaveSingleItem();
        (line.PriceId, line.Quantity, line.Proration, line.Name).ShouldBe((SeatPrice, 3, true, "Seats (Monthly)"));
        (small.Value!.Immediate, small.Value.Credit).ShouldBe((null, 900L));
        (renewal.Value!.Immediate, renewal.Value.Next!.Total).ShouldBe((null, 4_939L));
    }

    [Fact]
    [Trait("Requirement", "PDL-18")]
    public async Task AChange_KeepsWhatStays_AndIsChargedAsAsked()
    {
        var handler = new RecordedExchangeHandler("paddle/change.json");
        var context = Context(handler);
        var yearly = PlanLine() with { PriceId = SeatPrice, PriceKey = "pro-yearly", PriceName = "Yearly", UnitAmount = 29_900, Amount = 29_900, Interval = new SaleInterval(SaleIntervalUnit.Year, 1) };

        var added = await _paddle.ChangeAsync(context, Change(ManagedProration.AlwaysInvoice, PlanLine(), SeatLine()), CancellationToken);
        var interval = await _paddle.ChangeAsync(context, Change(ManagedProration.None, yearly), CancellationToken);
        var trial = await _paddle.ChangeAsync(context, Change(ManagedProration.AlwaysInvoice, yearly), CancellationToken);
        var small = await _paddle.ChangeAsync(context, Change(ManagedProration.AlwaysInvoice, PlanLine(), SeatLine()), CancellationToken);
        var later = await _paddle.ChangeAsync(context, Change(ManagedProration.CreateProrations, yearly), CancellationToken);

        handler.AssertComplete();
        new[] { added, interval, trial, small }.ShouldAllBe(result => result.IsOk);
        (later.Refusal, later.Code).ShouldBe((ManagedRefusal.Other, "interval_change"), "a new interval starts a new period");
    }

    [Theory]
    [Trait("Requirement", "PDL-20")]
    [InlineData("transaction.completed", typeof(NotificationUpdate.TransactionChanged))]
    [InlineData("transaction.canceled", typeof(NotificationUpdate.TransactionChanged))]
    [InlineData("transaction.payment_failed", typeof(NotificationUpdate.TransactionChanged))]
    [InlineData("transaction.past_due", typeof(NotificationUpdate.TransactionChanged))]
    [InlineData("subscription.activated", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.trialing", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.updated", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.past_due", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.paused", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.resumed", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("subscription.canceled", typeof(NotificationUpdate.SubscriptionChanged))]
    [InlineData("adjustment.created", typeof(NotificationUpdate.Refund))]
    [InlineData("adjustment.updated", typeof(NotificationUpdate.RefundedByProvider))]
    public async Task EachEvent_SaysWhatChanged(string type, Type update)
    {
        var result = await NotifyAsync(Event(type));

        (result.Verified, result.ProviderEventId, result.EventType, result.Response).ShouldBe((true, "evt_01hv8wptq8987qeep44cyrewp9", type, NotificationResponse.Ok));
        result.Updates.ShouldHaveSingleItem().ShouldBeOfType(update);
    }

    [Fact]
    [Trait("Requirement", "PDL-20")]
    [Trait("Requirement", "PDL-22")]
    public async Task AFailedRenewal_CarriesItsLastAttempt()
    {
        var transaction = (await NotifyAsync(Event("transaction.payment_failed"))).Updates.ShouldHaveSingleItem().ShouldBeOfType<NotificationUpdate.TransactionChanged>().Transaction;

        (transaction.Status, transaction.Reason, transaction.FailedAttempts).ShouldBe((ManagedTransactionStatus.PastDue, ManagedTransactionReason.SubscriptionCycle, 2));
        (transaction.LastAttempt!.Succeeded, transaction.LastAttempt.FailureCode, transaction.LastAttempt.ProviderFailureCode).ShouldBe((false, FailureCode.InsufficientFunds, "not_enough_balance"));
    }

    [Theory]
    [Trait("Requirement", "PDL-20")]
    [InlineData("transaction.completed", "api", true)]
    [InlineData("transaction.canceled", "web", true)]
    [InlineData("transaction.payment_failed", "api", false)]
    [InlineData("transaction.updated", "api", false)]
    public async Task TheCustomersOwnCheckout_IsAskedAbout_NeverTakenFromTheEvent(string type, string origin, bool asks)
    {
        var body = Event("transaction.completed").Replace("subscription_recurring", origin, StringComparison.Ordinal).Replace("\"event_type\":\"transaction.completed\"", $"\"event_type\":\"{type}\"", StringComparison.Ordinal);

        var result = await NotifyAsync(body);

        result.Updates.ShouldBe(asks ? [new NotificationUpdate.CheckPayment(Reference)] : []);
    }

    [Fact]
    [Trait("Requirement", "PDL-21")]
    public async Task AForgedOrOldNotification_IsRefused_AndAnUnknownOneIsAccepted()
    {
        var body = Event("subscription.canceled");

        var forged = await NotifyAsync(body, secret: "guess");
        var old = await NotifyAsync(body, Now.AddMinutes(-6));
        var unknown = await NotifyAsync("""{"event_id":"evt_1","event_type":"customer.created","data":{"id":"ctm_1"}}""");
        var broken = await NotifyAsync("not json");

        (forged.Verified, forged.Updates.Count, forged.Response.Status).ShouldBe((false, 0, 401));
        old.Verified.ShouldBeFalse();
        (unknown.Verified, unknown.Updates.Count).ShouldBe((true, 0));
        (broken.Verified, broken.Updates.Count).ShouldBe((true, 0));
    }

    [Fact]
    [Trait("Requirement", "ADP-9")]
    public async Task Logs_NeverHaveTheKeyOrThePerson()
    {
        var logs = new RecordingLogger();
        var start = new RecordedExchangeHandler("paddle/start-existing-customer.json");
        var complete = new RecordedExchangeHandler("paddle/complete.json");

        await _paddle.StartAsync(Context(start, logger: logs), Start(OneTime()), CancellationToken);
        await _paddle.CompleteAsync(Context(complete, logger: logs), Complete(), CancellationToken);

        var written = string.Join('\n', logs.Messages);
        written.ShouldContain("/transactions");
        foreach (var secret in new[] { "pdl_sdbx_test", Secret, "ada@example.com", "Ada", "Lovelace" })
        {
            written.ShouldNotContain(secret);
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    private static readonly RecordedExchanges Nothing = new("no calls", []);

    private static string Event(string type)
    {
        using var events = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Exchanges", "paddle", "events.json")));
        return JsonSerializer.Serialize(events.RootElement.GetProperty(type));
    }

    private Task<NotificationResult> NotifyAsync(string body, DateTimeOffset? at = null, string? secret = null)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var timestamp = (at ?? Now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        return _paddle.HandleNotificationAsync(
            Context(new RecordedExchangeHandler(Nothing)),
            new IncomingNotification
            {
                Method = "POST",
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["paddle-signature"] = $"ts={timestamp};h1={Hmac.Hex(HmacAlgorithm.Sha256, secret ?? Secret, $"{timestamp}:{body}")}" },
                Body = bytes,
            },
            CancellationToken);
    }

    private static SaleLine PlanLine() => new()
    {
        PriceId = PlanPrice,
        PriceKey = "pro-monthly",
        PriceName = "Monthly",
        ProductName = "Pro",
        Quantity = 1,
        UnitAmount = 2_990,
        Amount = 2_990,
        Tax = TaxBehavior.Exclusive,
        Interval = new SaleInterval(SaleIntervalUnit.Month, 1),
    };

    private static SaleLine SeatLine() => PlanLine() with { PriceId = SeatPrice, PriceKey = "seats", ProductName = "Seats", Quantity = 3, UnitAmount = 500, Amount = 1_500 };

    private static Sale OneTime() => new([PlanLine() with { PriceName = "Lifetime", Tax = TaxBehavior.Unspecified, Interval = null }]);

    private static ManagedChange Change(ManagedProration proration, params SaleLine[] lines) => new() { Subscription = Subscription, Currency = "USD", Lines = lines, Proration = proration };

    private static StartRequest Start(Sale sale, string? customer = null) => new()
    {
        PaymentId = Guid.Parse(Reference),
        Reference = Reference,
        Amount = new Amount(2_990, "USD", 2),
        Purpose = PaymentPurpose.Charge,
        ProviderCustomer = customer,
        Customer = CustomerInfo(),
        Sale = sale,
        ReturnUrl = ReturnUrl,
        CancelUrl = new Uri("https://billing.example.com/checkout/cs_x"),
        Locale = "en",
    };

    private static CompleteRequest Complete(string items = Plan) => new()
    {
        PaymentId = Guid.Parse(Reference),
        Reference = Reference,
        Amount = new Amount(2_990, "USD", 2),
        ProviderData = Data(items),
    };

    private static PaymentQuery Query() => new(Reference, null, Now) { ProviderData = Data("0199c0de-0000-7000-8000-0000000000f1|-|1|2990|USD|once") };

    private static Dictionary<string, string> Data(string items) => new() { ["transactionId"] = Transaction, ["items"] = items };

    private static RefundRequest Refund(long amount) => new()
    {
        RefundId = Guid.Parse(RefundReference),
        Reference = RefundReference,
        PaymentReference = Reference,
        ProviderPaymentId = Transaction,
        PaymentAmount = new Amount(3_289, "USD", 2),
        PaymentSucceededAt = Now,
        Amount = new Amount(amount, "USD", 2),
        Reason = "requested_by_customer",
    };

    private static CustomerInfo CustomerInfo() => new()
    {
        Id = Guid.Parse("0199c0de-0000-7000-8000-0000000000c1"),
        Name = "Ada Lovelace",
        Email = "ada@example.com",
        Locale = "en",
    };

    private ProviderContext Context(RecordedExchangeHandler handler, ProviderEnvironment environment = ProviderEnvironment.Sandbox, ILogger? logger = null) => new()
    {
        ConnectionId = Guid.Parse("0199c0de-0000-7000-8000-00000000c001"),
        Environment = environment,
        Credentials = new Dictionary<string, string> { ["apiKey"] = "pdl_sdbx_test", ["notificationSecret"] = Secret },
        Settings = new Dictionary<string, string> { ["clientToken"] = "test_token" },
        Http = handler.Client(),
        Time = _time,
        Logger = logger ?? NullLogger.Instance,
        NotificationUrl = new Uri("https://billing.example.com/provider-notifications/0199c0de-0000-7000-8000-00000000c001"),
    };
}
