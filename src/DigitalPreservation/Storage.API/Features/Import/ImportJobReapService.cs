using Microsoft.Extensions.Options;

namespace Storage.API.Features.Import;

/// <summary>
/// Periodic sweep that reaps any import job whose heartbeat has gone stale, across every Archival
/// Group. GetActiveJobsForArchivalGroup alone only reaps as a side effect of another job being
/// queued for the *same* group - for a group whose only job was simply abandoned (a crashed or
/// killed processor, an ECS task restart), nothing ever asks about that group again, so it would
/// stay blocked until a human deactivates the deposit and starts a new one (issue #354 review).
/// Modelled on Preservation API's PipelineJobCleanupService/StorageImportJobsService.
/// </summary>
public class ImportJobReapService(
    IServiceScopeFactory serviceScopeFactory,
    IOptions<ImportJobOptions> importJobOptions,
    ILogger<ImportJobReapService> logger) : BackgroundService
{
    private TimeSpan SweepInterval =>
        TimeSpan.FromMinutes(importJobOptions.Value.ReapSweepIntervalMinutes);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation($"Starting {nameof(ImportJobReapService)}");

        using PeriodicTimer timer = new(SweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                using var scope = serviceScopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IImportJobResultStore>();
                var result = await store.ReapAllStaleRunningJobs(stoppingToken);
                if (result.Failure)
                {
                    logger.LogError("Import job reap sweep failed: {Message}", result.ErrorMessage);
                }
                else if (result.Value > 0)
                {
                    logger.LogWarning("Import job reap sweep reaped {Count} stale job(s)", result.Value);
                }

                // Stale jobs whose commit had started aren't reaped above: their outcome is decided
                // from Fedora and S3 instead (issue #444).
                var reconciler = scope.ServiceProvider.GetRequiredService<ImportJobCommitReconciler>();
                var reconciled = await reconciler.ReconcileStaleCommits(stoppingToken);
                if (reconciled.Failure)
                {
                    logger.LogError("Import job commit reconciliation failed: {Message}", reconciled.ErrorMessage);
                }

                await RequeueLostStagingWaits(scope.ServiceProvider, store, stoppingToken);
            }
        }
        catch (OperationCanceledException e)
        {
            logger.LogInformation(e, $"Stopping {nameof(ImportJobReapService)}");
        }
    }

    /// <summary>
    /// A job waiting for Fedora staging (issue #461) is re-sent to the queue by the importer each time
    /// it is refused. If the importer died between taking the message and re-sending it, nothing would
    /// ever try the job again, and, being the oldest waiting job, it would hold up every newer one. Each
    /// refusal stamps the time, so a job not tried for twice the retry delay has lost its message, and is
    /// queued again here. If the message wasn't lost after all, the second delivery is harmless: only one
    /// can claim the job.
    /// </summary>
    private async Task RequeueLostStagingWaits(IServiceProvider services, IImportJobResultStore store,
        CancellationToken stoppingToken)
    {
        var olderThan = TimeSpan.FromSeconds(2 * importJobOptions.Value.StagingWaitDelaySeconds);
        var stale = await store.TakeStaleStagingWaits(olderThan, stoppingToken);
        if (stale.Failure)
        {
            logger.LogError("Import job staging-wait sweep failed: {Message}", stale.ErrorMessage);
            return;
        }

        var queue = services.GetRequiredService<IImportJobQueue>();
        foreach (var jobIdentifier in stale.Value!)
        {
            logger.LogWarning("Import job {JobIdentifier} is waiting for Fedora staging and hasn't been tried for over {OlderThan}; queuing it again",
                jobIdentifier, olderThan);
            await queue.QueueRequest(jobIdentifier, stoppingToken);
        }
    }
}
