namespace Tahsil.Infrastructure.Workers;

/// <summary>A worker whose batches can be run on demand, such as by tests that drive the workers themselves.</summary>
internal interface IRunnableWorker
{
    string Name { get; }

    /// <summary>
    /// Whether what is due follows the billing clock, which time travel moves. A worker that follows a provider lives in
    /// real time and takes no part in time travel (ENG-28).
    /// </summary>
    bool FollowsBillingClock => true;

    /// <summary>Processes what is due now, up to one batch; returns how many items it took.</summary>
    Task<int> RunBatchAsync(CancellationToken cancellationToken);
}
