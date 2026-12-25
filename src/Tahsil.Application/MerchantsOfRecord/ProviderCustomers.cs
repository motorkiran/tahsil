using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Payments;
using Tahsil.Domain.Auditing;
using Tahsil.Domain.Common;
using Tahsil.Domain.Subscriptions;
using Tahsil.Providers.Abstractions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>
/// The customer's email or name changed while a merchant of record runs a subscription of theirs (CUS-22): the provider
/// writes to the address it has, so it is told.
/// </summary>
[OutboxMessage("provider.update_customer")]
public sealed record UpdateProviderCustomer(Guid CustomerId, Guid ConnectionId);

public static class ProviderCustomers
{
    /// <summary>Queues the update, in the caller's unit of work, for each provider that runs one of the customer's subscriptions.</summary>
    public static async Task QueueUpdateAsync(ITahsilDbContext context, IOutbox outbox, Guid customerId, IReadOnlyCollection<string> changed, CancellationToken cancellationToken)
    {
        if (!changed.Contains("email") && !changed.Contains("name"))
        {
            return;
        }

        foreach (var connectionId in await context.Subscriptions.AsNoTracking()
            .Where(subscription => subscription.CustomerId == customerId && subscription.ManagedByConnectionId != null && subscription.Status != SubscriptionStatus.Canceled)
            .Select(subscription => subscription.ManagedByConnectionId!.Value)
            .Distinct()
            .ToListAsync(cancellationToken))
        {
            outbox.Enqueue(new UpdateProviderCustomer(customerId, connectionId));
        }
    }
}

public sealed class ProviderCustomerUpdater(
    ITahsilDbContext context, ProviderAccess providers, PaymentRequests requests, Attention attention, BillingClock clock) : IOutboxMessageHandler<UpdateProviderCustomer>
{
    public async Task HandleAsync(UpdateProviderCustomer message, CancellationToken cancellationToken)
    {
        var customer = await requests.CustomerAsync(message.CustomerId, ipAddress: null, cancellationToken);
        if (customer.Email is null || await requests.ProviderCustomerAsync(message.CustomerId, message.ConnectionId, cancellationToken) is not { } reference)
        {
            // Anonymized or without an address meanwhile: the provider keeps what it has.
            return;
        }

        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == message.ConnectionId, cancellationToken);
        if (await context.ProviderCustomers.AsNoTracking().AnyAsync(
            row => row.ConnectionId == connection.Id && row.Reference == reference && row.CustomerId != message.CustomerId, cancellationToken))
        {
            // The provider keeps one customer per address, and this one is also another customer of Tahsil's (DOM-24).
            await RaiseAsync(message.CustomerId, connection.Key, reference, "shared", cancellationToken);
            return;
        }

        if (providers.ManagedFor(connection) is not { } call)
        {
            throw new InvalidOperationException($"Connection {connection.Key} cannot be used now; its customer {message.CustomerId} is updated later.");
        }

        var updated = await call.Provider.UpdateCustomerAsync(call.Context, reference, customer, cancellationToken);
        if (updated.IsOk)
        {
            return;
        }

        if (updated.Refusal is ManagedRefusal.Unavailable or ManagedRefusal.Unknown or ManagedRefusal.Locked)
        {
            throw new InvalidOperationException($"Connection {connection.Key} did not take the new details of customer {message.CustomerId}: {updated.Code}.");
        }

        await RaiseAsync(message.CustomerId, connection.Key, reference, updated.Code ?? "refused", cancellationToken);
    }

    private async Task RaiseAsync(Guid customerId, string connection, string reference, string reason, CancellationToken cancellationToken)
    {
        await attention.RaiseAsync(AttentionKind.ProviderCustomerConflict, AuditSubjects.Customer, customerId, customerId, new Dictionary<string, string>
        {
            ["connection"] = connection,
            ["reference"] = reference,
            ["reason"] = reason,
        }, clock.GetUtcNow(), cancellationToken);
        await context.SaveChangesAsync(cancellationToken);
    }
}
