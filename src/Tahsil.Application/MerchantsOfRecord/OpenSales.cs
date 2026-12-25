using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Payments;
using Tahsil.Domain.Payments;
using PaymentStatus = Tahsil.Domain.Payments.PaymentStatus;
using ProviderStatus = Tahsil.Providers.Abstractions.PaymentStatus;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// Closes unfinished sales at a merchant of record (CHK-37), whose own checkout may stay open in a browser for hours:
/// before another one of the session is started, when the session ends, and when the customer's time is up. One that
/// turns out to be paid completes the session instead.
/// </summary>
public sealed class OpenSales(ITahsilDbContext context, ProviderAccess providers, PaymentRequests requests, PaymentOutcomes outcomes)
{
    public async Task CloseAsync(Guid checkoutSessionId, CancellationToken cancellationToken)
    {
        var open = await context.Payments.AsNoTracking()
            .Where(payment => payment.CheckoutSessionId == checkoutSessionId
                && payment.ConnectionId != null
                && (payment.Status == PaymentStatus.Processing || payment.Status == PaymentStatus.RequiresAction))
            .ToListAsync(cancellationToken);
        foreach (var payment in open)
        {
            await CloseAsync(payment, await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == payment.ConnectionId, cancellationToken));
        }
    }

    /// <summary>
    /// Closes one sale. Without an answer it stays in flight: reconciliation asks again, and a success that nothing needs
    /// by then is given back (PAY-14).
    /// </summary>
    public async Task CloseAsync(Payment payment, ProviderConnection connection)
    {
        if (providers.ManagedFor(connection) is not { } call)
        {
            return;
        }

        var outcome = await call.Provider.CancelPaymentAsync(call.Context, await requests.QueryAsync(payment, connection.Id, CancellationToken.None), CancellationToken.None);
        if (outcome.Status == ProviderStatus.Failed && payment.Status == PaymentStatus.RequiresAction)
        {
            // Nobody declined anything: the customer did not pay in time (ENG-18).
            await outcomes.CancelAsync(payment.Id, CancellationToken.None);
        }
        else
        {
            await outcomes.ApplyAsync(payment.Id, outcome, CancellationToken.None);
        }
    }
}
