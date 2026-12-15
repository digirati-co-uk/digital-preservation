using DigitalPreservation.Utils;
using Microsoft.Extensions.Options;

namespace Storage.API.Features.Import;

/// <summary>
/// Takes import jobs from the queue and runs them: up to <see cref="ImportJobOptions.MaxConcurrentJobs"/>
/// at once (issue #446), one per worker loop, each in its own scope. Different jobs are always for
/// different Archival Groups (one active job per group, #460), and a job only starts once it has been
/// admitted against Fedora's staging budget (#461; see <see cref="ImportJobRunner"/>).
/// </summary>
public class ImportJobExecutorService(
    IServiceScopeFactory serviceScopeFactory,
    IImportJobQueue importJobQueue,
    IOptions<ImportJobOptions> importJobOptions,
    ILogger<ImportJobExecutorService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var workers = Math.Max(1, importJobOptions.Value.MaxConcurrentJobs);
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("Starting {Service} with {Workers} worker(s)", nameof(ImportJobExecutorService), workers);
        }
        await Task.WhenAll(Enumerable.Range(1, workers).Select(worker => RunWorker(worker, stoppingToken)));
    }

    private async Task RunWorker(int worker, CancellationToken stoppingToken)
    {
        // Yield first, so each worker's loop runs independently of ExecuteAsync's caller.
        await Task.Yield();

        while (!stoppingToken.IsCancellationRequested)
        {
            var transaction = await importJobQueue.DequeueRequest(stoppingToken);
            if (transaction.HasText())
            {
                using var scope = serviceScopeFactory.CreateScope();
                var processor = scope.ServiceProvider.GetRequiredService<ImportJobRunner>();
                try
                {
                    await processor.Execute(transaction, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    // A BackgroundService that lets an exception escape stops the whole host by
                    // default; one job that throws must not take the import service down with it.
                    logger.LogError(e, "Import job {JobIdentifier} threw on worker {Worker}; continuing with the next job",
                        transaction, worker);
                }
            }
        }
    }
}