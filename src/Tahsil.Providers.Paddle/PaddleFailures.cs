using Tahsil.Providers.Abstractions;

namespace Tahsil.Providers.Paddle;

/// <summary>Paddle's codes as Tahsil's (PDL §6, PDL-18).</summary>
internal static class PaddleFailures
{
    /// <summary>Why an attempt to pay failed, from <c>payments[].error_code</c>.</summary>
    public static FailureCode Payment(string? code) => code switch
    {
        "not_enough_balance" => FailureCode.InsufficientFunds,
        "expired_card" => FailureCode.ExpiredCard,
        "invalid_payment_details" or "redacted_payment_method" => FailureCode.InvalidCard,
        "blocked_card" => FailureCode.LostOrStolen,
        "fraud" or "blocked_by_policy" => FailureCode.FraudSuspected,
        "prepaid_card_not_supported" or "preferred_network_not_supported" => FailureCode.CardNotSupported,
        "canceled" => FailureCode.AuthorizationRevoked,
        "authentication_failed" => FailureCode.AuthenticationFailed,
        "payment_attempt_expired" => FailureCode.Abandoned,
        "issuer_unavailable" => FailureCode.ProcessingError,
        "invalid_amount" => FailureCode.InvalidRequest,
        "psp_error" or "system_error" => FailureCode.ProviderError,
        _ => FailureCode.CardDeclined,
    };

    /// <summary>Why a call failed.</summary>
    public static FailureCode Call(PaddleAnswer answer) => answer switch
    {
        { Unavailable: true } or { Code: "temporarily_unavailable" } => FailureCode.ProviderUnavailable,
        { Status: 401 or 403 } => FailureCode.InvalidRequest,
        { Code: "forbidden" or "invalid_token" or "bad_request" or "invalid_field" } => FailureCode.InvalidRequest,
        { Code: { } code } when code.StartsWith("transaction_", StringComparison.Ordinal) || code.StartsWith("customer_", StringComparison.Ordinal)
            || code.StartsWith("adjustment_", StringComparison.Ordinal) => FailureCode.InvalidRequest,
        _ => FailureCode.ProviderError,
    };

    /// <summary>Why Paddle did not do what was asked of a subscription. Nothing happened unless it is unknown.</summary>
    public static ManagedResult<T> Refused<T>(PaddleAnswer answer, bool change)
        where T : class =>
        ManagedResult.Refused<T>(Refusal(answer, change), answer.Code, answer.Message);

    private static ManagedRefusal Refusal(PaddleAnswer answer, bool change) => answer.Code switch
    {
        "subscription_payment_declined" => ManagedRefusal.PaymentDeclined,
        "subscription_payment_provider_unavailable" or "subscription_immediate_charge_hour_limit_exceeded" or "subscription_immediate_charge_24_hour_limit_exceeded"
            => ManagedRefusal.Unavailable,
        "subscription_locked_renewal" or "subscription_locked_processing" or "subscription_locked_pending_changes" or "subscription_locked_consent_review_period"
            or "concurrent_modification" or "subscription_credit_creation_against_processing_transaction" or "subscription_outstanding_pending_refund"
            or "subscription_outstanding_transaction" => ManagedRefusal.Locked,
        "subscription_update_when_past_due" or "subscription_update_when_canceled" or "subscription_is_canceled_action_invalid" or "subscription_is_inactive_action_invalid"
            or "subscription_not_active" or "subscription_cannot_activate" => ManagedRefusal.InvalidState,
        "customer_already_exists" => ManagedRefusal.Conflict,
        _ when change && answer.Uncertain => ManagedRefusal.Unknown,
        _ when answer.Unavailable => ManagedRefusal.Unavailable,
        _ when answer.Status == 404 => ManagedRefusal.NotFound,
        _ => ManagedRefusal.Other,
    };
}
