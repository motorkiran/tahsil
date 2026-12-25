using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Tahsil.Application.Common;
using Tahsil.Application.Connections;
using Tahsil.Application.Payments;
using Tahsil.Contracts;
using Tahsil.Domain.Common;
using Tahsil.Domain.Subscriptions;

namespace Tahsil.Application.MerchantsOfRecord;

/// <summary>How a subscription stands at the merchant of record that runs it (ADM-7).</summary>
/// <param name="ProviderName">The provider's name, such as <c>Paddle</c>.</param>
/// <param name="LastSyncedAt">When Tahsil last read it from there.</param>
/// <param name="NextSyncAt">When it reads it next by itself.</param>
/// <param name="Waiting">The change that waits for the provider's answer, such as <c>cancel_at_period_end</c>.</param>
/// <param name="WaitingSince">When that change was asked for.</param>
public sealed record ManagedSubscriptionState(string ProviderName, DateTimeOffset? LastSyncedAt, DateTimeOffset? NextSyncAt, string? Waiting, DateTimeOffset? WaitingSince);

/// <summary>What a merchant of record says of a payment it collected (ADM-7).</summary>
/// <param name="ProviderName">Who sold it; none when the merchant did.</param>
/// <param name="Fee">What the provider keeps, in minor units of the payment's currency.</param>
/// <param name="Earnings">What the merchant earns, in minor units of the payment's currency.</param>
/// <param name="Card">The card it was paid with.</param>
public sealed record SaleFigures(string? ProviderName, long? Fee, long? Earnings, string? Card);

/// <summary>Reads how a managed subscription stands at its provider, for the admin panel.</summary>
public sealed class GetManagedSubscriptionStateHandler(ITahsilDbContext context, IAuthorizer authorizer, ProviderRegistry registry)
{
    public async Task<Result<ManagedSubscriptionState>> HandleAsync(Guid subscriptionId, CancellationToken cancellationToken)
    {
        if (authorizer.Require(TahsilPermissions.SubscriptionsRead) is { IsFailure: true } denied)
        {
            return denied.Error;
        }

        if (await context.ProviderSubscriptions.AsNoTracking().SingleOrDefaultAsync(row => row.SubscriptionId == subscriptionId, cancellationToken) is not { } known)
        {
            return SubscriptionErrors.NotFound;
        }

        var connection = await context.ProviderConnections.AsNoTracking().SingleAsync(row => row.Id == known.ConnectionId, cancellationToken);
        return new ManagedSubscriptionState(
            registry.NameOf(connection),
            known.LastSyncedAt,
            known.SyncAt,
            known.Change is { } change ? System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(change.Kind.ToString()) : null,
            known.Change?.StartedAt);
    }
}

/// <summary>Reads what a payment left to the merchant when someone else sold it, for the admin panel.</summary>
public sealed class GetSaleFiguresHandler(ITahsilDbContext context, IAuthorizer authorizer, ProviderRegistry registry)
{
    public async Task<Result<SaleFigures>> HandleAsync(Guid paymentId, CancellationToken cancellationToken)
    {
        if (authorizer.Require(TahsilPermissions.PaymentsRead) is { IsFailure: true } denied)
        {
            return denied.Error;
        }

        if (await context.Payments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == paymentId, cancellationToken) is not { } payment)
        {
            return PaymentErrors.NotFound;
        }

        var connection = await context.ProviderConnections.AsNoTracking().SingleOrDefaultAsync(row => row.Id == payment.ConnectionId, cancellationToken);
        if (connection is null || !registry.IsMerchantOfRecord(connection))
        {
            return new SaleFigures(null, null, null, null);
        }

        long? Amount(string key) => long.TryParse(payment.ProviderData.GetValueOrDefault(key), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var amount) ? amount : null;
        var card = payment.ProviderData.GetValueOrDefault(ProviderDataKeys.CardLast4) is { } last4
            ? $"{payment.ProviderData.GetValueOrDefault(ProviderDataKeys.CardBrand)} •••• {last4}".TrimStart()
            : null;
        return new SaleFigures(registry.NameOf(connection), Amount(ProviderDataKeys.Fee), Amount(ProviderDataKeys.Earnings), card);
    }
}
