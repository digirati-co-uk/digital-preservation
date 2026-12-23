using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Utils;
using MediatR;
using Microsoft.Extensions.Options;
using Storage.API.Features.Import.Requests;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;

namespace Storage.API.Features.Import;

/// <summary>
/// Runs one dequeued import job to a terminal state. Whatever happens - the job fails, the executor
/// throws, Fedora cannot be reached afterwards - the stored result must end up not active, because
/// an active result blocks every later job for the same Archival Group with a 409, and the queue
/// message is already gone by the time we get here, so there is no retry to fall back on.
/// </summary>
public class ImportJobRunner(
    ILogger<ImportJobRunner> logger,
    IMediator mediator,
    IFedoraClient fedoraClient,
    IImportJobResultStore importJobResultStore,
    IServiceScopeFactory serviceScopeFactory,
    IOptions<ImportJobOptions> importJobOptions,
    IImportJobQueue importJobQueue)
{
    // How often the heartbeat loop writes, not how long a missed heartbeat is tolerated for (that's
    // ImportJobResultStore.HeartbeatWindow, checked by the reaper, not here) - these are
    // deliberately two separate knobs.
    private TimeSpan HeartbeatInterval =>
        TimeSpan.FromSeconds(importJobOptions.Value.HeartbeatIntervalSeconds);

    public async Task Execute(string jobIdentifier, CancellationToken cancellationToken)
    {
        // Should all this go inside ExecuteImportJob?
        // It needs to save the ImportJobResult itself to update it.
        var importJob = await importJobResultStore.GetImportJob(jobIdentifier, cancellationToken);
        var initialResult = await importJobResultStore.GetImportJobResult(jobIdentifier, cancellationToken);
        if (importJob.Failure || initialResult.Failure || importJob.Value == null || initialResult.Value == null)
        {
            logger.LogError("Unable to load Import Job {JobIdentifier}: {CodeAndMessage}", jobIdentifier,
                importJob.Failure ? importJob.CodeAndMessage() : initialResult.CodeAndMessage());
            return;
        }

        var jobResult = initialResult.Value;

        if (!await Admit(jobIdentifier, importJob.Value, jobResult, cancellationToken))
        {
            return;
        }

        // The heartbeat loop runs alongside the job on a timer of its own, independent of the job's
        // progress - so it keeps going through a long single await (a slow Fedora commit, say) and
        // stops only when this job is done, not when it's merely quiet. It uses its own scope and
        // DbContext: it runs concurrently with everything below, and an EF context isn't thread-safe.
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeatTask = RunHeartbeatLoop(jobIdentifier, heartbeatCts.Token);
        try
        {
            var executeResult = await mediator.Send(new ExecuteImportJob(jobIdentifier, importJob.Value, jobResult), cancellationToken);
            if (executeResult.Success)
            {
                jobResult = executeResult.Value!;
                await RecordNewVersion(jobIdentifier, jobResult);
            }
            else
            {
                logger.LogError("Unable to execute Import Job Result, and did not fail early cleanly: {CodeAndMessage}",
                    executeResult.CodeAndMessage());
                MarkFailed(jobResult, executeResult.ErrorMessage ?? "Import job could not be executed");
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Import job {JobIdentifier} threw; recording it as failed", jobIdentifier);
            MarkFailed(jobResult, e.Message);
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            await heartbeatTask;
        }

        // Conditional: if this job's heartbeat went quiet for long enough that it was reaped while
        // the code above was still actually running (a long GC pause, a debugger break, or similar),
        // the reaper has already written a completedWithErrors result for it. That record must win -
        // overwriting it with a late "completed" would hide the fact that the platform had already
        // reported, and possibly acted on, the job as failed.
        var finalUpdateResult = await importJobResultStore.SaveFinalImportJobResult(jobIdentifier, jobResult, cancellationToken);
        if (finalUpdateResult.Success && finalUpdateResult.Value)
        {
            logger.LogInformation("Saved Import Job Result: {JobResultId}", jobResult.Id);
        }
        else if (finalUpdateResult.Success)
        {
            logger.LogWarning(
                "Import job {JobIdentifier} was already reaped as abandoned before it actually finished; keeping the reaper's record, not this result",
                jobIdentifier);
        }
        else
        {
            logger.LogError("Failed to update final import job: {JobResultId}, {CodeAndMessage}", jobResult.Id, finalUpdateResult.CodeAndMessage());
        }
    }

    /// <summary>
    /// Whether this job may run now (issues #446 and #461). Admission reserves the job's Fedora staging
    /// against the configured budget and claims the job, in one step, before anything is written to
    /// Fedora. Returns false, having dealt with the job, if it must not run now:
    /// <list type="bullet">
    /// <item>it could never fit the budget: it is failed at once;</item>
    /// <item>it doesn't fit yet: it is put back on the queue, to be tried again after a delay;</item>
    /// <item>it has already started or ended: a second delivery of its message, which is ignored.</item>
    /// </list>
    /// </summary>
    private async Task<bool> Admit(string jobIdentifier, ImportJob importJob, ImportJobResult jobResult,
        CancellationToken cancellationToken)
    {
        var options = importJobOptions.Value;
        var estimate = StagingEstimate.Bytes(importJob, options.StagingAllowancePerResourceBytes);
        var budget = options.StagingBudgetBytes;

        if (budget.HasValue && estimate > budget.Value)
        {
            var message = $"Import job needs about {StringUtils.FormatFileSize(estimate)} of Fedora staging space, " +
                          $"more than the whole staging budget of {StringUtils.FormatFileSize(budget.Value)}, so it can never run. " +
                          "Split the deposit, or raise ImportJobs:StagingBudgetBytes with Fedora's staging volume.";
            logger.LogError("Import job {JobIdentifier} refused: {Message}", jobIdentifier, message);
            MarkFailed(jobResult, message);
            var saved = await importJobResultStore.SaveFinalImportJobResult(jobIdentifier, jobResult, cancellationToken);
            if (saved.Failure)
            {
                logger.LogError("Failed to save refused import job {JobIdentifier}: {CodeAndMessage}",
                    jobIdentifier, saved.CodeAndMessage());
            }
            return false;
        }

        var admission = await importJobResultStore.TryAdmit(jobIdentifier, estimate, budget, cancellationToken);
        if (admission.Failure)
        {
            // Nothing is reserved or claimed. Try again later rather than drop a job whose message is gone.
            logger.LogError("Could not admit import job {JobIdentifier}: {CodeAndMessage}; trying again later",
                jobIdentifier, admission.CodeAndMessage());
            await RequeueForStaging(jobIdentifier, cancellationToken);
            return false;
        }

        switch (admission.Value!.Outcome)
        {
            case StagingAdmission.Admitted:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Import job {JobIdentifier} admitted: reserved {Estimate} of Fedora staging ({ReservedByOthers} already reserved by other jobs)",
                        jobIdentifier, StringUtils.FormatFileSize(estimate), StringUtils.FormatFileSize(admission.Value.ReservedByOthersBytes));
                }
                return true;

            case StagingAdmission.WaitForStaging:
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.LogInformation(
                        "Import job {JobIdentifier} waits for Fedora staging: needs {Estimate}, {ReservedByOthers} of {Budget} reserved{Older}",
                        jobIdentifier, StringUtils.FormatFileSize(estimate),
                        StringUtils.FormatFileSize(admission.Value.ReservedByOthersBytes), StringUtils.FormatFileSize(budget ?? 0),
                        admission.Value.OlderJobWaiting ? ", and an older job is waiting first" : "");
                }
                await RequeueForStaging(jobIdentifier, cancellationToken);
                return false;

            default:
                logger.LogWarning(
                    "Import job {JobIdentifier} has already started or ended; ignoring this delivery of its message",
                    jobIdentifier);
                return false;
        }
    }

    private async Task RequeueForStaging(string jobIdentifier, CancellationToken cancellationToken)
    {
        try
        {
            await importJobQueue.RequeueRequest(jobIdentifier,
                TimeSpan.FromSeconds(importJobOptions.Value.StagingWaitDelaySeconds), cancellationToken);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The reap sweep queues it again once it has waited twice the delay (TakeStaleStagingWaits).
            logger.LogError(e, "Could not re-queue import job {JobIdentifier}; the reap sweep will", jobIdentifier);
        }
    }

    /// <summary>
    /// Writes an immediate heartbeat, then one roughly every <see cref="HeartbeatInterval"/>, until
    /// cancelled. A fresh scope (and so a fresh DbContext) per tick: this loop outlives any single
    /// EF operation and runs concurrently with the job's own DbContext usage elsewhere.
    /// </summary>
    private async Task RunHeartbeatLoop(string jobIdentifier, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                using var scope = serviceScopeFactory.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IImportJobResultStore>();
                var result = await store.Heartbeat(jobIdentifier, cancellationToken);
                if (result.Failure)
                {
                    logger.LogWarning("Heartbeat write failed for import job {JobIdentifier}: {CodeAndMessage}",
                        jobIdentifier, result.CodeAndMessage());
                }
                await Task.Delay(HeartbeatInterval, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected: the job finished (or the host is stopping) and Execute's finally cancelled us.
        }
    }

    /// <summary>
    /// The job itself may have failed at this point, but the result is still a success: what version
    /// are we now on? This may be unchanged if the job itself failed.
    /// </summary>
    private async Task RecordNewVersion(string jobIdentifier, ImportJobResult jobResult)
    {
        var pathUnderRoot = jobResult.ArchivalGroup.GetPathUnderRoot();
        if (!SafeRepositoryPath.IsRepositoryPath(pathUnderRoot, out var reason))
        {
            // The executor has already refused this job for the same reason (a job stored before the
            // rule existed, say); asking Fedora for the group would only throw on the same path.
            logger.LogWarning("Not fetching Archival Group for {JobIdentifier}: {Path} is not a path under the root ({Reason})",
                jobIdentifier, pathUnderRoot, reason);
            return;
        }

        // Issue #515: this used to build the whole Archival Group (GetResourceFromFedora) only to read
        // its version - every child's description, one at a time, which took 12 minutes for a
        // 2,796-file group on dev, all after the data was safe and with the job still showing as
        // running. Three small reads give the same answer, and the same checks that read implied:
        // Fedora knows the path and it is an Archival Group; the head version, from the OCFL
        // inventory (where that read's Version came from too); and Fedora's own version list
        // reaching it (that read's Versions.Single, and #459's check that Fedora isn't behind S3).
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation("ImportJobRunner.Execute for {JobIdentifier} has returned, will read {PathUnderRoot}'s new version.",
                jobIdentifier, pathUnderRoot);
        }
        var typeResult = await fedoraClient.GetResourceType(pathUnderRoot);
        if (typeResult.Failure)
        {
            logger.LogError("Unable to obtain saved Archival Group (maybe because of a failed create): {CodeAndMessage}", typeResult.CodeAndMessage());
            RecordVersionCouldNotBeEstablished(jobResult, typeResult.CodeAndMessage());
            return;
        }
        if (typeResult.Value != nameof(ArchivalGroup))
        {
            logger.LogError("Resource at {PathUnderRoot} is not an Archival Group: {Type}", pathUnderRoot, typeResult.Value);
            RecordVersionCouldNotBeEstablished(jobResult, "the resource returned is not an Archival Group");
            return;
        }

        var versionResult = await fedoraClient.GetArchivalGroupVersion(pathUnderRoot);
        if (versionResult is not { Success: true, Value.OcflVersion: not null })
        {
            logger.LogError("Unable to read the OCFL version of {PathUnderRoot}: {CodeAndMessage}", pathUnderRoot, versionResult.CodeAndMessage());
            RecordVersionCouldNotBeEstablished(jobResult, $"its OCFL version could not be read ({versionResult.CodeAndMessage()})");
            return;
        }
        jobResult.NewVersion = versionResult.Value.OcflVersion;
        logger.LogInformation("Import Job new version is {NewVersion} for {JobResultId}", jobResult.NewVersion, jobResult.Id);

        var fedoraBehind = await FedoraVersionDisagreement(pathUnderRoot, jobResult.NewVersion);
        if (fedoraBehind != null)
        {
            logger.LogError("OCFL shows {NewVersion} for {PathUnderRoot}, but {Disagreement}", jobResult.NewVersion, pathUnderRoot, fedoraBehind);
            RecordVersionCouldNotBeEstablished(jobResult, $"OCFL shows {jobResult.NewVersion}, but {fedoraBehind}");
            return;
        }

        // A version is recorded, but did the job's own work actually land? For an update,
        // an unchanged version is as much "nothing committed" as a missing group would be -
        // this is the same check issue #350's commit-outcome verification makes, applied
        // here too so a job that reports success without this check ever running (the
        // executor's own verification only runs when the monitor had to cancel the commit
        // PUT) still gets caught if the version genuinely never moved. Gated to a job that
        // itself reported Completed (issue #383 review point 4): ExecuteImportJobHandler's
        // FailEarly returns a Result-level success (so RecordNewVersion still runs and still
        // records NewVersion) even for a rolled-back failure, whose Status is already
        // CompletedWithErrors - without this gate, every such failure also got a second,
        // misleading "reported success, but..." error appended on top of its real one.
        if (jobResult.Status == ImportJobStates.Completed
            && jobResult.SourceVersion.HasText() && jobResult.NewVersion == jobResult.SourceVersion)
        {
            const string message = "Import job reported success, but the Archival Group's version did not change";
            logger.LogError("{Message}: {JobResultId}, version {Version}", message, jobResult.Id, jobResult.NewVersion);
            jobResult.Errors = [.. jobResult.Errors ?? [], new Error { Message = message }];
            jobResult.Status = ImportJobStates.CompletedWithErrors;
        }
    }

    /// <summary>
    /// Null when Fedora's own version list reaches <paramref name="ocflVersion"/>, otherwise what differs.
    /// They disagree when Fedora died between OCFL committing a version and its own database
    /// committing (issue #459). The full read this replaced (#515) failed in that state too, since it
    /// looked the OCFL version up in Fedora's list.
    /// </summary>
    private async Task<string?> FedoraVersionDisagreement(string? pathUnderRoot, string ocflVersion)
    {
        if (!CommitOutcomeVerifier.TryParseVersionNumber(ocflVersion, out var ocflVersionNumber))
        {
            return $"its version {ocflVersion} can't be compared with Fedora's";
        }
        var fedoraVersions = await fedoraClient.GetFedoraVersionCount(pathUnderRoot);
        if (fedoraVersions.Failure)
        {
            return $"Fedora's versions couldn't be read ({fedoraVersions.CodeAndMessage()})";
        }
        return fedoraVersions.Value == ocflVersionNumber ? null : $"Fedora lists {fedoraVersions.Value} version(s)";
    }

    /// <summary>
    /// The job reported success, but its new version could not even be established - the group
    /// could not be read back at all. That must not stand as a silent success (issue #350): record
    /// it as an error on the result, the same as a job that fails any other way.
    /// Only for a job that itself reported Completed, as with the "version did not change" check
    /// above (#383): a failed job already carries its real error, and a failed create has no group
    /// to read back, so this would add a second, misleading "reported success" error (#571).
    /// </summary>
    private static void RecordVersionCouldNotBeEstablished(ImportJobResult jobResult, string? reason)
    {
        if (jobResult.Status != ImportJobStates.Completed)
        {
            return;
        }
        var message = $"Import job reported success, but its new version could not be established: {reason}";
        jobResult.Errors = [.. jobResult.Errors ?? [], new Error { Message = message }];
        jobResult.Status = ImportJobStates.CompletedWithErrors;
    }

    private static void MarkFailed(ImportJobResult jobResult, string message)
    {
        jobResult.Status = ImportJobStates.CompletedWithErrors;
        jobResult.DateFinished ??= DateTime.UtcNow;
        jobResult.Errors = [.. jobResult.Errors ?? [], new Error { Message = message }];
    }
}
