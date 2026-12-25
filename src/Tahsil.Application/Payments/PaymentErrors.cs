using Tahsil.Domain.Common;

namespace Tahsil.Application.Payments;

public static class PaymentErrors
{
    public static readonly Error NotFound = Error.NotFound("payment.not_found", "The payment does not exist.");
    public static readonly Error CurrencyNotRouted = Error.Validation(
        "payment.currency_not_routed", "No enabled provider connection takes payments in this currency; set one with PUT /provider-connections/routing.", "currency");

    /// <summary>The currency is routed to a merchant of record, which takes payments only for what it sells itself (INV-34).</summary>
    public static readonly Error NotTakenByConnection = CurrencyNotRouted with
    {
        Message = "The connection that serves this currency sells in its own name and takes payments only through checkout sessions; send the invoice for payment by bank transfer instead (send_invoice).",
    };
}
