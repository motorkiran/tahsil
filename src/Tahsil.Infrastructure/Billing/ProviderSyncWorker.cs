using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tahsil.Application.Common;
using Tahsil.Application.MerchantsOfRecord;
using Tahsil.Application.Payments;
using Tahsil.Infrastructure.Persistence;
using Tahsil.Infrastructure.Workers;

namespace Tahsil.Infrastructure.Billing;

/// <summary>
/// Reads the subscriptions that merchants of record run when they are due (ENG-25), since a notification may have been
/// lost, and ends at the provider those that are over in Tahsil only (SUB-48). A provider lives in real time, so its
/// subscriptions are due by the system's clock, not by the billing clock (ENG-28).
/// </summary>
internal sealed class ProviderSyncWorker(
    IServiceScopeFactory scopes, BillingClock clock, TimeProvider time, IOptions<WorkerOptions> options, WorkerSignals signals, ILogger<ProviderSyncWorker> logger)
    : DueWorker(scopes, clock, options, signals, logger)
{
    public override string Name => WorkerNames.ProviderSync;

    public override bool FollowsBillingClock => false;

    protected override DateTimeOffset Now => time.GetUtcNow();

    protected override bool CallsOtherServices => true;

    protected override async Task<Guid?> LockNextDueAsync(TahsilDbContext context, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await context.Database.SqlQuery<Guid>($"""
            SELECT subscription_id AS "Value" FROM tahsil.provider_subscriptions
            WHERE sync_at <= {now}
            ORDER BY sync_at
            LIMIT 1
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(cancellationToken)) is [var id] ? id : null;

    protected override Task PostponeAsync(TahsilDbContext context, Guid id, DateTimeOffset until, CancellationToken cancellationToken) =>
        context.Database.ExecuteSqlAsync($"UPDATE tahsil.provider_subscriptions SET sync_at = {until} WHERE subscription_id = {id}", cancellationToken);

    protected override async Task ProcessAsync(IServiceProvider services, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (await services.GetRequiredService<ManagedSync>().SyncAsync(id, cancellationToken) is { IsFailure: true } failed)
        {
            // A provider that is away is asked again with growing waits, like any other failure (ENG-6).
            throw new InvalidOperationException($"The provider's subscription could not be read: {failed.Error.Code}.");
        }
    }
}
