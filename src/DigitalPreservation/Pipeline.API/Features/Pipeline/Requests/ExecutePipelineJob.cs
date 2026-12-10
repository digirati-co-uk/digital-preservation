using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.DepositHelpers;
using DigitalPreservation.Common.Model.PipelineApi;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using MediatR;
using Microsoft.Extensions.Options;
using Pipeline.API.Config;
using Preservation.Client;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Checksum = DigitalPreservation.Utils.Checksum;

namespace Pipeline.API.Features.Pipeline.Requests;

public class ExecutePipelineJob(string jobIdentifier, string depositId, string? runUser) : IRequest<Result>
{
    public string JobIdentifier { get; } = jobIdentifier;
    public string DepositId { get; } = depositId;
    private string? RunUser { get; } = runUser;
    public string GetUserName() => RunUser ?? "PipelineApi";
}


public class ProcessPipelineJobHandler(
    ILogger<ProcessPipelineJobHandler> logger,
    IOptions<PipelineToolOptions> pipelineToolOptions,
    WorkspaceManagerFactory workspaceManagerFactory,
    IPreservationApiClient preservationApiClient,
    IDepositFileSource depositFileSource) : IRequestHandler<ExecutePipelineJob, Result>

{
    private const string BrunnhildeFolderName = "brunnhilde";
    private readonly string[] filesToIgnore = ["tree.txt"];

    /// <summary>
    /// True when filePath sits under one of the managed pipeline tool-output folders (issue #275
    /// item 1). Public static, rather than internal, because Pipeline.API has no InternalsVisibleTo
    /// for its test project.
    /// </summary>
    public static bool IsPipelineOutput(string filePath, string sourcePath, IEnumerable<string> pipelineFolders)
    {
        // Normalise before GetRelativePath as well as after: on Linux, '\' isn't a separator, so
        // passing Windows-style paths straight through means GetRelativePath doesn't see them as
        // nested and returns filePath unchanged - normalising only the input fixes that. But
        // GetRelativePath's own output uses Path.DirectorySeparatorChar, which is '\' on Windows,
        // so the input-only fix would then fail on Windows for the Unix-style paths these tests
        // use. Forward slashes are valid separators on Windows too, so normalising both ends makes
        // the helper behave the same on every platform, not just the one CI happens to run on.
        var relativePath = "metadata/" + Path.GetRelativePath(
            sourcePath.Replace('\\', '/'), filePath.Replace('\\', '/')).Replace('\\', '/');
        return pipelineFolders.Any(folder => relativePath.StartsWith(folder + "/", StringComparison.Ordinal));
    }

    private int processId;
    private readonly System.Timers.Timer processTimer = new(10000);

    private Guid brunnhildeProcessId = Guid.Parse("6BFB4FE2-E17E-423C-A889-426A0ADF4DF1");
    private Guid monitorForceCompleteId = Guid.Parse("97BD55BA-B039-460F-BDC9-34DAD57920C5");
    private readonly Dictionary<Guid, CancellationTokenSource> tokensCatalog = new();

    // Where this job reads its deposit from; a scratch copy is deleted in Handle's finally (issue #410).
    private DepositRoot? depositRoot;
    /// <summary>
    /// Workspace resolution with the two things that can go wrong turned into what the caller
    /// needs: a cancelled request is rethrown (the job was interrupted, not processed, and another
    /// remote call during shutdown is not wanted); any other exception - resolving the workspace
    /// reads and parses the deposit's METS, and a METS the parser refuses throws - becomes a failed
    /// result. The full exception goes to the log; the result's message stays generic, because an
    /// exception from a storage, filesystem, XML or HTTP layer can carry internal detail.
    /// The deposit is carried out alongside the result even on failure, so the caller can release
    /// its lock without a second fetch that could itself fail; it is null exactly when the deposit
    /// could not be fetched at all - the case where there is nothing to unlock.
    /// </summary>
    private async Task<(Result<WorkspaceManager> Result, Deposit? Deposit)> ResolveWorkspace(
        ExecutePipelineJob request, CancellationToken cancellationToken)
    {
        Deposit? deposit = null;
        try
        {
            var response = await preservationApiClient.GetDeposit(request.DepositId, cancellationToken);
            if (response.Failure || response.Value == null)
            {
                return (Result.FailNotNull<WorkspaceManager>(response.ErrorCode ?? ErrorCodes.UnknownError,
                    $"Could not process pipeline job for job id {request.JobIdentifier} and deposit {request.DepositId} as could not find the deposit."), null);
            }

            deposit = response.Value;
            var workspaceManager = await workspaceManagerFactory.CreateAsync(deposit, true);
            foreach (var warning in workspaceManager.Warnings)
            {
                logger.LogWarning(warning);
            }
            return (Result.OkNotNull(workspaceManager), deposit);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not resolve the workspace for pipeline job {JobIdentifier}, deposit {DepositId}",
                request.JobIdentifier, request.DepositId);
            return (Result.FailNotNull<WorkspaceManager>(ErrorCodes.UnknownError,
                $"Could not process pipeline job for job id {request.JobIdentifier} and deposit {request.DepositId}: "
                + "the deposit workspace could not be resolved (see the Pipeline API log)"), deposit);
        }
    }

    /// <summary>
    /// Records a job that was claimed as Running as completedWithErrors. Best effort: if the
    /// Preservation API cannot be reached to record it even after retrying, the job does stay
    /// Running - there is no queue message left to retry from - so say so, loudly, and let the
    /// caller return the original failure rather than the recording failure.
    /// </summary>
    private async Task RecordFailureBestEffort(ExecutePipelineJob request, string message)
    {
        try
        {
            var recorded = await UpdateTerminalJobStatusWithRetry(request, PipelineJobStates.CompletedWithErrors, message);
            if (recorded.Failure)
            {
                logger.LogCritical("Pipeline job {JobIdentifier} for deposit {DepositId} failed and its failure could NOT be recorded; it will show as Running: {Error}",
                    request.JobIdentifier, request.DepositId, recorded.ErrorMessage);
            }
        }
        catch (Exception recordingException) when (recordingException is not OperationCanceledException)
        {
            logger.LogCritical(recordingException, "Pipeline job {JobIdentifier} for deposit {DepositId} failed and its failure could NOT be recorded; it will show as Running",
                request.JobIdentifier, request.DepositId);
        }
    }

    /// <summary>
    /// Reacquiring a new WorkspaceManager is not expensive, but refreshing the file system is
    /// (e.g., GetCombinedDirectory(true))
    /// </summary>
    /// <param name="request">The Mediatr request</param>
    /// <param name="refresh">Whether to rebuild the CombinedDirectory in the Workspace</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    private async Task<Result<WorkspaceManager>> GetWorkspaceManager(
        ExecutePipelineJob request,
        bool refresh,
        CancellationToken cancellationToken = default)
    {
        var response = await preservationApiClient.GetDeposit(request.DepositId, cancellationToken);
        if (response.Failure || response.Value == null)
        {
            return Result.FailNotNull<WorkspaceManager>(response.ErrorCode ?? ErrorCodes.UnknownError,
                $"Could not process pipeline job for job id {request.JobIdentifier} and deposit {request.DepositId} as could not find the deposit.");
        }

        var deposit = response.Value;
        var workspaceManager = await workspaceManagerFactory.CreateAsync(deposit, refresh);
        foreach (var warning in workspaceManager.Warnings)
        {
            logger.LogWarning(warning);
        }

        return Result.OkNotNull(workspaceManager);
    }

    private async Task<Result<LogPipelineStatusResult>> UpdateJobStatus(
        ExecutePipelineJob request, string status, CancellationToken cancellationToken = default)
    {
        var result = await UpdateJobStatus(request, status, (string?)null, cancellationToken);
        return result;
    }

    private async Task<Result<LogPipelineStatusResult>> UpdateJobStatus(
        ExecutePipelineJob request, string status, Error[]? errors, CancellationToken cancellationToken = default)
    {
        string? error = null;
        if (errors is { Length: > 0 })
        {
            error = string.Join(Environment.NewLine, errors.Select(e => e.Message));
        }
        var result = await UpdateJobStatus(request, status, error, cancellationToken);
        return result;
    }

    private async Task<Result<LogPipelineStatusResult>> UpdateJobStatus(
        ExecutePipelineJob request, string status, string? errors = null, CancellationToken cancellationToken = default,
        List<InfectedFile>? infected = null)
    {
        var result = await UpdateAnyJobStatus(
            request.DepositId, request.JobIdentifier, status, request.GetUserName(), errors, cancellationToken, infected);
        return result;
    }

    private async Task<Result<LogPipelineStatusResult>> UpdateAnyJobStatus(
        string depositId, string jobId, string status, string runUser, string? errors = null, CancellationToken cancellationToken = default,
        List<InfectedFile>? infected = null)
    {
        // Do this directly not by chaining mediatr
        var pipelineDeposit = new PipelineDeposit
        {
            Id = jobId,
            Status = status,
            DepositId = depositId,
            RunUser = runUser,
            Errors = errors,
            Infected = infected
        };
        var updateResult = await preservationApiClient.LogPipelineRunStatus(pipelineDeposit, cancellationToken);

        if (updateResult is { Success: true, Value: not null } && errors.IsNullOrWhiteSpace())
        {
            logger.LogInformation("Job {JobIdentifier} status updated: {Status}", jobId, status);
        }
        else if (updateResult is { Success: true } && errors.HasText())
        {
            logger.LogError("Updated pipeline job {JobIdentifier} to status: {Status}, recording errors {Errors}",
                jobId, status, errors);
        }
        else if (updateResult.ErrorCode == ErrorCodes.Conflict)
        {
            // Since #221 a Conflict here is an ordinary, expected outcome - a duplicate SQS delivery
            // losing the race to claim a job - which Handle detects and handles by design. Logging it
            // at Error would make every correctly-handled duplicate look like a failure to anything
            // watching error rates, and page whoever is on call for the system working as intended.
            logger.LogInformation("Job {JobIdentifier} was not moved to {Status}: {Error}",
                jobId, status, updateResult.CodeAndMessage());
        }
        else
        {
            logger.LogError("Failed to update job {JobIdentifier} status: {Status}; {Error}, was trying to log errors: {Errors}",
                jobId, status, updateResult.CodeAndMessage(), errors);
        }
        return updateResult;
    }

    /// <summary>
    /// Posts a terminal status (Completed/CompletedWithErrors) with retries for a bounded time
    /// (issue #309 adversarial review, a follow-up finding on #299). After #299, this one POST is
    /// the only thing that releases the deposit lock. Before #299, a failed release left the job
    /// Running with the deposit safely unlocked; now a single failed post leaves the deposit
    /// locked, with no queue message left to retry from - Brunnhilde already finished and the
    /// METS is already written, so the run itself is not repeatable either. Retrying is safe even
    /// if an earlier attempt actually landed: the repeat sees wasAlreadyTerminal on the
    /// Preservation API side and releases nothing a second time.
    ///
    /// Always runs on CancellationToken.None, the same as the MetadataCreated post elsewhere in
    /// this handler: a Pipeline API shutdown mid-job (every ECS deploy) can then still post the
    /// terminal status within the stop timeout, rather than failing immediately on an
    /// already-cancelled token.
    ///
    /// Reuses PipelineToolOptions.ReleaseLockAttemptTime (seconds) and the same 1-second delay the
    /// pre-#299 release-retry loop used. A null/unset budget means no retry - one attempt only,
    /// matching today's un-retried behaviour.
    /// </summary>
    private async Task<Result<LogPipelineStatusResult>> UpdateTerminalJobStatusWithRetry(
        ExecutePipelineJob request, string status, string? errors, List<InfectedFile>? infected = null)
    {
        var start = DateTime.Now;
        while (true)
        {
            var result = await UpdateJobStatus(request, status, errors, CancellationToken.None, infected);
            if (result.Success)
            {
                return result;
            }

            if ((DateTime.Now - start).TotalSeconds <= pipelineToolOptions.Value.ReleaseLockAttemptTime)
            {
                // A tight retry loop with no delay just hammers Preservation API's status endpoint
                // as fast as the network round-trip allows, which doesn't give a transient DB blip
                // on that end any time to clear.
                await Task.Delay(TimeSpan.FromSeconds(1), CancellationToken.None);
                continue;
            }

            logger.LogCritical(
                "Could not post terminal status {Status} for pipeline job {JobIdentifier} for deposit {DepositId} " +
                "after retrying for {Seconds}s; the deposit may still be locked. {Error}",
                status, request.JobIdentifier, request.DepositId, pipelineToolOptions.Value.ReleaseLockAttemptTime,
                result.CodeAndMessage());
            return result;
        }
    }

    private Task<Result<LogPipelineStatusResult>> UpdateTerminalJobStatusWithRetry(
        ExecutePipelineJob request, string status, Error[]? errors, List<InfectedFile>? infected = null)
    {
        string? error = null;
        if (errors is { Length: > 0 })
        {
            error = string.Join(Environment.NewLine, errors.Select(e => e.Message));
        }
        return UpdateTerminalJobStatusWithRetry(request, status, error, infected);
    }

    public async Task<Result> Handle(ExecutePipelineJob request, CancellationToken cancellationToken)
    {
        // Claiming the job IS the start: Preservation API moves it out of "waiting" only once, and a
        // Conflict means someone else already did. SQS is at-least-once, so the same start message can
        // be delivered more than once for one job; running it again would re-scan the deposit and
        // append a second virus-scan provenance event for a scan that only ever happened once (#221).
        // Any other failure is treated as it was before - it is far more likely to be a transient
        // problem reaching Preservation API than a duplicate, and there is no retry to fall back on:
        // SqsPipelineQueue.DequeueRequest deletes the message the moment it reads it, before we get
        // here, so a job abandoned on a transient error is abandoned for good. Bailing out on
        // anything short of a definite duplicate would silently strand it.
        var claim = await UpdateJobStatus(request, PipelineJobStates.Running, cancellationToken);
        if (claim.ErrorCode == ErrorCodes.Conflict)
        {
            logger.LogWarning(
                "Abandoning pipeline job {JobIdentifier} for deposit {DepositId}: it is not waiting to be run, " +
                "so this is a repeat delivery. {Error}",
                request.JobIdentifier, request.DepositId, claim.ErrorMessage);

            return Result.FailNotNull<Result>(ErrorCodes.Conflict,
                $"Pipeline job {request.JobIdentifier} for deposit {request.DepositId} has already been started.");
        }

        var (workspaceResult, _) = await ResolveWorkspace(request, cancellationToken);
        if (workspaceResult.Failure || workspaceResult.Value?.Deposit == null)
        {
            var message = workspaceResult.ErrorMessage
                          ?? $"Could not process pipeline job for job id {request.JobIdentifier} and deposit {request.DepositId}: could not find the deposit";
            // The deposit was locked when the run was requested, and no later exit path will ever
            // run for this job. Recording the failure below (a terminal status) is what releases
            // the lock now - Preservation API does it, atomically with the status write, when the
            // status moves into completedWithErrors (issue #299). The job was claimed as Running
            // above, so record the failure, or it stays Running for ever.
            await RecordFailureBestEffort(request, message);
            return Result.Fail(workspaceResult.ErrorCode ?? ErrorCodes.UnknownError, message);
        }

        var workspace = workspaceResult.Value;

        try
        {
            var (forceComplete, _) = await CheckIfForceComplete(request, workspace.Deposit, cancellationToken);
            if (forceComplete)
            {
                logger.LogInformation("Pipeline job run {JobIdentifier} for deposit {DepositId} has been force completed.", request.JobIdentifier, request.DepositId);

                return Result.FailNotNull<Result>(ErrorCodes.UnknownError,
                    $"Pipeline job run {request.JobIdentifier} for deposit {request.DepositId} has been force completed.");
            }

            logger.LogInformation("About to execute Brunnhilde for pipeline job run {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
            var result = await ExecuteBrunnhilde(request, workspace, cancellationToken);

            if (!result.CleanupProcessJob)
                await UpdateTerminalJobStatusWithRetry(request, result.Status, result.Errors, result.Infected);

            logger.LogInformation("Execute Brunnhilde result test {Status} {Errors} ", result.Status, result.Errors);
            return result.Status == PipelineJobStates.Completed
                ? Result.Ok()
                : Result.FailNotNull<Result>(ErrorCodes.UnknownError,
                    $"Could not complete pipeline run {result.Errors?.FirstOrDefault()?.Message}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Caught error in PipelineJob handler for job id {JobIdentifier} and deposit {DepositId}",
                request.JobIdentifier, request.DepositId);

            var pipelineJobsResult = await UpdateTerminalJobStatusWithRetry(
                request, PipelineJobStates.CompletedWithErrors, ex.Message);

            if (pipelineJobsResult.Value?.Errors is { Length: 0 })
                logger.LogInformation("Job {JobIdentifier} Running status CompletedWithErrors logged",
                    request.JobIdentifier);

            return Result.FailNotNull<Result>(ErrorCodes.UnknownError,
                $"Could not publish pipeline job for job id {request.JobIdentifier} and deposit {request.DepositId}: " +
                ex.Message);
        }
        finally
        {
            // The resolved deposit's own slug, not the raw request.DepositId: Preservation.Client's
            // GetDeposit lookup ignores anything after a '#' (HttpClient never sends a URI fragment),
            // so a request.DepositId such as "<real id>#/../.." resolves the real deposit yet still
            // carries its literal, unvalidated text into the path below - workspace.DepositSlug is
            // instead read back off the resolved Deposit's own Id.
            CleanupProcessFolder(workspace.DepositSlug);
            depositFileSource.Release(depositRoot);
            if (workspace.IsBagItLayout)
            {
                CleanupBagitProcessFolder(workspace.DepositSlug);
            }
            await tokensCatalog[monitorForceCompleteId].CancelAsync();

            // processTimer.AutoReset is true, so cancelling the monitor token above is not enough to
            // stop it - CheckIfProcessRunning never inspects that token, and on the normal success path
            // it also short-circuits on processId == 0 before ever reaching a Stop() call. Left running,
            // the timer's Elapsed closure keeps this whole handler instance (and everything it
            // references) alive indefinitely and keeps firing CheckIfForceComplete's HTTP call every 10s
            // forever - one leaked timer per completed job. Stop it here unconditionally so every exit
            // path from this handler actually releases it.
            processTimer.Stop();
            processTimer.Enabled = false;

            // This handler processes one job at a time with a clear idle boundary after each one
            // (SqsPipelineQueue just polls every 10s until the next job), unlike a normal request-
            // handling API where forcing collections mid-stream would be harmful. That idle period
            // turns out not to reliably trigger cleanup on its own - GC isn't time-based, it's
            // allocation-pressure-based, and routine SQS polling/health checks generate far too
            // little garbage to cross the threshold for a full collection. So the large object graphs
            // built while processing this job (the deposit's CombinedDirectory tree, rebuilt many
            // times over per LPII-135, plus Brunnhilde/exif output buffers) can sit uncollected
            // indefinitely, and MemoryUtilized just reflects whatever's currently committed rather
            // than what's actually still live. Force a full, compacting pass now instead of waiting
            // for enough allocation pressure from a future job to trigger one naturally.
            // (GCCollectionMode.Aggressive already forces a blocking, compacting collection of the
            // LOH, so no separate GCSettings.LargeObjectHeapCompactionMode is needed here.)
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true); // NOSONAR: S1215 - deliberate one-off collection at a known job-boundary idle point, not a routine call; see comment above
            GC.WaitForPendingFinalizers();
            GC.Collect(); // NOSONAR: S1215 - second pass to collect finalizable objects freed above; same justification as the call two lines up
        }
    }

    private void CleanupProcessFolder(string? depositName)
    {
        var processFolder = pipelineToolOptions.Value.ProcessFolder;
        if (string.IsNullOrEmpty(processFolder) || string.IsNullOrEmpty(depositName))
            return;

        var separator = pipelineToolOptions.Value.DirectorySeparator;
        var metadataPathForProcessDelete = $"{processFolder}{separator}{depositName}";

        // Defence in depth: depositName is expected to already be the resolved deposit's own slug
        // (see the callers), but this refuses to delete anything outside processFolder regardless of
        // how depositName was constructed.
        if (!PathX.IsUnderRoot(processFolder, metadataPathForProcessDelete))
        {
            logger.LogError(
                "Refusing to clean up process folder for deposit {DepositName}: {Path} is not under {ProcessFolder}",
                depositName, metadataPathForProcessDelete, processFolder);
            return;
        }

        var dir = new DirectoryInfo(metadataPathForProcessDelete);

        logger.LogInformation("In clean up brunnhilde process deposit folder exists {DirExists}", dir.Exists);

        if(dir.Exists)
            Directory.Delete(metadataPathForProcessDelete, true);
    }

    private void CleanupBagitProcessFolder(string? depositName)
    {
        var processFolderBagit = pipelineToolOptions.Value.ProcessFolderBagit;
        if (string.IsNullOrEmpty(processFolderBagit) || string.IsNullOrEmpty(depositName))
            return;

        var separator = pipelineToolOptions.Value.DirectorySeparator;
        var metadataPathForBagitProcessDelete = $"{processFolderBagit}{separator}{depositName}";

        // Defence in depth: see the comment in CleanupProcessFolder.
        if (!PathX.IsUnderRoot(processFolderBagit, metadataPathForBagitProcessDelete))
        {
            logger.LogError(
                "Refusing to clean up BagIt process folder for deposit {DepositName}: {Path} is not under {ProcessFolderBagit}",
                depositName, metadataPathForBagitProcessDelete, processFolderBagit);
            return;
        }

        var dir = new DirectoryInfo(metadataPathForBagitProcessDelete);

        logger.LogInformation("In clean up bagit process deposit folder exists {DirExists}", dir.Exists);

        if (dir.Exists)
            Directory.Delete(metadataPathForBagitProcessDelete, true);
    }

    private async Task<ProcessPipelineResult> ExecuteBrunnhilde(ExecutePipelineJob request,
        WorkspaceManager workspaceManager, CancellationToken cancellationToken)
    {
        var separator = pipelineToolOptions.Value.DirectorySeparator;
        var processFolder = pipelineToolOptions.Value.ProcessFolder;

        var tokenSourceBrunnhilde = new CancellationTokenSource();
        tokensCatalog.Add(brunnhildeProcessId, tokenSourceBrunnhilde);
        var cancellationTokenBrunnhilde = tokenSourceBrunnhilde.Token;

        var tokenSourceMonitor = new CancellationTokenSource();
        tokensCatalog.Add(monitorForceCompleteId, tokenSourceMonitor);
        var cancellationTokenMonitor = tokenSourceMonitor.Token;

        // The mount for the default working bucket, a scratch copy for a caller's own bucket (issue #410).
        var depositSlug = workspaceManager.DepositSlug;
        var depositRootResult = string.IsNullOrEmpty(depositSlug)
            ? Result.FailNotNull<DepositRoot>(ErrorCodes.BadRequest, $"Deposit {request.DepositId} has no slug to locate its files by")
            : await depositFileSource.PrepareAsync(workspaceManager.Deposit.Files, depositSlug, cancellationToken);
        if (depositRootResult.Failure || depositRootResult.Value == null)
        {
            return new ProcessPipelineResult
            {
                Status = PipelineJobStates.CompletedWithErrors,
                Errors = [new Error { Message = depositRootResult.ErrorMessage ?? $"Could not reach the files of deposit {request.DepositId}" }]
            };
        }
        depositRoot = depositRootResult.Value;

        var (metadataPath, metadataProcessPath, objectPath, depositPath) = GetFilePaths(workspaceManager, depositRoot.Path);
        if (!Directory.Exists(objectPath))
        {
            var errorMessage = $"Could not find object folder for deposit {request.DepositId}";
            logger.LogError("Deposit {DepositId} folder and contents could not be found at {ObjectPath}",
                request.DepositId, objectPath);
            return new ProcessPipelineResult
            {
                Status = PipelineJobStates.CompletedWithErrors,
                Errors = [new Error { Message = errorMessage }]
            };
        }

        logger.LogInformation("Metadata folder value: {MetadataPath}", metadataPath);
        logger.LogInformation("Metadata process folder value: {MetadataProcessPath}", metadataProcessPath);
        logger.LogInformation("Object folder path value: {ObjectPath}", objectPath);

        var (forceComplete, cleanupProcessJob) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);

        if (forceComplete)
        {
            return await ForceCompleteReturn(cleanupProcessJob, request, workspaceManager.Deposit, cancellationToken);
        }

        // Computed early - this only depends on IsBagItLayout (known before Brunnhilde runs), not on
        // anything Brunnhilde produces. Doing this now (rather than after Brunnhilde completes) lets us
        // kick off Exif in parallel with Brunnhilde/ClamAV instead of waiting for it to finish first.
        // The resolved deposit's own slug, not the raw request.DepositId - see the comment in Handle's
        // finally block on why the two can differ.
        var metadataPathForProcessFilesAndDirectories = workspaceManager.IsBagItLayout
            ? $"{processFolder}{separator}{workspaceManager.DepositSlug}{separator}data{separator}metadata" //{separator}{BrunnhildeFolderName}
            : $"{processFolder}{separator}{workspaceManager.DepositSlug}{separator}metadata";

        // Same guard the clean-up paths have: the slug is server-minted, but nothing written to disk
        // should depend on that being true for ever.
        if (string.IsNullOrEmpty(processFolder)
            || string.IsNullOrEmpty(workspaceManager.DepositSlug)
            || !PathX.IsUnderRoot(processFolder, metadataPathForProcessFilesAndDirectories))
        {
            logger.LogError("Refusing to run tools for deposit {DepositId}: {Path} is not a per-deposit folder under {ProcessFolder}",
                request.DepositId, metadataPathForProcessFilesAndDirectories, processFolder);
            return new ProcessPipelineResult
            {
                Status = PipelineJobStates.CompletedWithErrors,
                Errors = [new Error { Message = $"Pipeline job run {request.JobIdentifier}: tool output path is not under the process folder" }]
            };
        }

        logger.LogInformation("metadataPathForProcessFilesAndDirectories {MetadataPathForProcessFilesAndDirectories}",
            metadataPathForProcessFilesAndDirectories);
        logger.LogInformation("depositName {DepositId}", request.DepositId);

        using var process = new Process();
        process.StartInfo.FileName = pipelineToolOptions.Value.PathToPython;
        process.StartInfo.Arguments = $"  {pipelineToolOptions.Value.PathToBrunnhilde} --hash sha256 {objectPath} {metadataProcessPath}  --overwrite ";
        process.StartInfo.UseShellExecute = false;
        process.StartInfo.RedirectStandardOutput = true;

        logger.LogInformation("Brunnhilde process about to be started {Date}", DateTime.Now);
        var started = process.Start();

        // Stream stdout line-by-line instead of buffering the whole thing into one string via
        // ReadToEndAsync: for a large run (thousands of files) Brunnhilde/Siegfried/ClamAV can produce
        // many MB of output, and we only ever needed to know whether one marker line was present.
        var brunnhildeExecutionSuccess = false;
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            if (e.Data.Contains("Brunnhilde characterization complete."))
            {
                brunnhildeExecutionSuccess = true;
            }
            logger.LogDebug("Brunnhilde output: {Line}", e.Data);
        };

        if (!started)
        {
            await tokensCatalog[monitorForceCompleteId].CancelAsync();
            logger.LogError("Issue executing Brunnhilde process: process did not start");

            logger.LogError("Caught error in PipelineJob handler for job id {JobIdentifier} and deposit {DepositId}",
                request.JobIdentifier, request.DepositId);

            var (forceCompleteProcessStart, cleanupProcessJobProcessStart) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);
            if (forceCompleteProcessStart)
            {
                return await ForceCompleteReturn(cleanupProcessJobProcessStart, request, workspaceManager.Deposit, cancellationToken);
            }

            return new ProcessPipelineResult
            {
                Status = PipelineJobStates.CompletedWithErrors,
                Errors = [new Error { Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} could not start the Brunnhilde process" }]
            };
        }

        logger.LogInformation("Brunnhilde process started {Date}", DateTime.Now);
        processId = process.Id;
        process.BeginOutputReadLine();

        processTimer.Elapsed += (_, _) => CheckIfProcessRunning(request, workspaceManager.Deposit, cancellationTokenMonitor);
        processTimer.AutoReset = true;
        processTimer.Enabled = true;

        // Exif only reads objectPath and writes to its own "exif" subfolder (a sibling of the
        // "brunnhilde" output folder) - it doesn't touch or depend on anything Brunnhilde produces, so
        // run it concurrently instead of waiting for Brunnhilde/ClamAV to finish first. Its runtime then
        // hides almost entirely behind the much longer Brunnhilde/ClamAV run.
        var exifTask = RunExif(metadataPathForProcessFilesAndDirectories, objectPath);

        logger.LogInformation("Ran exif and now at Brunnhilde process wait for async");
        await process.WaitForExitAsync(cancellationTokenBrunnhilde);
        processId = 0;
        await tokensCatalog[monitorForceCompleteId].CancelAsync();

        logger.LogInformation("Brunnhilde result success: {BrunnhildeExecutionSuccess}", brunnhildeExecutionSuccess);

        if (brunnhildeExecutionSuccess)
        {
            if (workspaceManager.IsBagItLayout)
            {
                // The resolved deposit's own slug, not the raw request.DepositId - see the comment in
                // Handle's finally block on why the two can differ.
                var success = await BagAndCheckObjectFileDigests(workspaceManager, workspaceManager.DepositSlug, metadataPathForProcessFilesAndDirectories, depositPath, cancellationToken);
                if (success)
                {
                    logger.LogInformation("Successfully bagged and validated objects files digests for {DepositId}", request.DepositId);
                }
                else
                {
                    return new ProcessPipelineResult
                    {
                        Status = PipelineJobStates.CompletedWithErrors,
                        Errors =
                        [
                            new Error
                            {
                                Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} had an issue running bagit, bagging and/or validating objects files digests"
                            }
                        ],
                        CleanupProcessJob = false
                    };
                }
            }

            await tokensCatalog[monitorForceCompleteId].CancelAsync();
            logger.LogInformation("Brunnhilde creation successful");

            var (forceCompleteOnSuccess, cleanupProcessJobOnSuccess) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);
            // At this point we have not modified the METS file, the ETag for this workspace is still valid
            if (forceCompleteOnSuccess)
            {
                // Exif was started concurrently alongside Brunnhilde and may still be running - join it
                // before returning so it can't still be writing when the process folder is cleaned up.
                await exifTask;
                return await ForceCompleteReturn(cleanupProcessJobOnSuccess, request, workspaceManager.Deposit, cancellationToken);
            }

            var deleteBrunnhildeResult = await DeleteBrunnhildeFoldersAndFiles(request, workspaceManager);
            if (deleteBrunnhildeResult.Failure)
            {
                logger.LogError("Brunnhilde deletion failed: {Error}", deleteBrunnhildeResult.CodeAndMessage());
                // Do we just go ahead anyway?
            }


            var (forceCompleteAfterDelete, cleanupProcessJobAfterDelete) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);
            // At this point we have not modified the METS file, the ETag for this workspace is still valid
            if (forceCompleteAfterDelete)
            {
                await exifTask;
                return await ForceCompleteReturn(cleanupProcessJobAfterDelete, request, workspaceManager.Deposit, cancellationToken);
            }

            var virusDefinition = await GetVirusDefinition();
            // Add the virus definition file to the metadata folder - only if there is one (issue #507).
            // An empty file says nothing, and the import diff refuses a file of size 0, so writing one
            // left the deposit impossible to preserve.
            if (virusDefinition.Trim().Length > 0)
            {
                var virusDefinitionPath = $"{metadataPathForProcessFilesAndDirectories}{pipelineToolOptions.Value.DirectorySeparator}virus-definition{pipelineToolOptions.Value.DirectorySeparator}virus-definition.txt";
                Directory.CreateDirectory($"{metadataPathForProcessFilesAndDirectories}{pipelineToolOptions.Value.DirectorySeparator}virus-definition");
                await File.WriteAllTextAsync(virusDefinitionPath, virusDefinition, CancellationToken.None);
            }
            else
            {
                logger.LogWarning(
                    "Pipeline job run {JobIdentifier} for {DepositId}: clamscan --version said nothing, so no virus definition is recorded. Is ClamAV installed, and is PathToClamScan right?",
                    request.JobIdentifier, request.DepositId);
            }

            // Join the Exif task kicked off alongside Brunnhilde earlier - its output needs to be on
            // disk before we upload the metadata folder below, but it has likely already finished
            // since it typically runs faster than Brunnhilde/ClamAV.
            await exifTask;

            var (createFolderResultList, uploadFilesResultList, forceCompleteUpload, forceCompleteUploadCleanupProcess) = await UploadFilesToMetadataRecursively(
                request, metadataPathForProcessFilesAndDirectories, depositPath,
                workspaceManager.Deposit, cancellationToken);

            if (!createFolderResultList.Any() && !uploadFilesResultList.Any())
            {
                return new ProcessPipelineResult
                {
                    Status = PipelineJobStates.CompletedWithErrors,
                    Errors = 
                    [
                        new Error
                        {
                            Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} had an issue uploading files to S3"
                        }
                    ],
                    CleanupProcessJob = false
                };
            }

            if (forceCompleteUpload || forceCompleteUploadCleanupProcess)
            {
                return await ForceCompleteReturn(forceCompleteUploadCleanupProcess, request, workspaceManager.Deposit, cancellationToken);
            }

            foreach (var folderResult in createFolderResultList)
            {
                logger.LogInformation("{Context} upload Success: {Success}", folderResult?.Value?.Context,
                    folderResult?.Success);
            }

            foreach (var uploadFileResult in uploadFilesResultList)
            {
                logger.LogInformation("{Context} upload Success: {Success}", uploadFileResult?.Value?.Context,
                    uploadFileResult?.Success);
            }

            if (workspaceManager.IsBagItLayout)
            {
                var (uploadBagitFilesResultList, forceBagitCompleteUpload, forceBagitCompleteUploadCleanupProcess) = await UploadBagitFilesToRoot(request, workspaceManager.Deposit, cancellationToken);

                if (uploadBagitFilesResultList.Count == 0)
                {
                    return new ProcessPipelineResult
                    {
                        Status = PipelineJobStates.CompletedWithErrors,
                        Errors =
                        [
                            new Error
                            {
                                Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} had an issue uploading Bagit root files to S3"
                            }
                        ],
                        CleanupProcessJob = false
                    };
                }
                
                if (forceBagitCompleteUpload || forceBagitCompleteUploadCleanupProcess)
                {
                    return await ForceCompleteReturn(forceBagitCompleteUploadCleanupProcess, request, workspaceManager.Deposit, cancellationToken);
                }

                foreach (var uploadFileResult in uploadBagitFilesResultList)
                {
                    logger.LogInformation("{Context} upload Success: {Success}", uploadFileResult?.Value?.Context, uploadFileResult?.Success);
                }
            }

            var (forceCompleteAfterUploads, cleanupProcessJobAfterUploads) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);
            // At this point we have not modified the METS file, the ETag for this workspace is still valid
            if (forceCompleteAfterUploads)
            {
                return await ForceCompleteReturn(cleanupProcessJobAfterUploads, request, workspaceManager.Deposit, cancellationToken);
            }

            // This is a valid update to happen inside ExecuteBrunnhilde
            var pipelineJobsResult = await UpdateJobStatus(request, PipelineJobStates.MetadataCreated, CancellationToken.None);

            if (pipelineJobsResult.Value?.Errors is { Length: 0 })
                logger.LogInformation("Job {JobIdentifier} and deposit {DepositId} pipeline run metadataCreated status logged",
                    request.JobIdentifier, request.DepositId);

            var (metsResult, infected) = await AddObjectsToMets(request, depositPath);

            // Without this METS update none of the run's outputs (format, PRONOM, virus scan, Exif)
            // are recorded, so the run hasn't succeeded - reporting Completed here would leave the
            // deposit looking finished while the UI shows a mismatch banner for every file.
            // CompletedWithErrors releases the lock just as Completed does (issue #299).
            if (metsResult.Failure)
            {
                logger.LogError("Issue adding objects to METS in pipeline run {JobIdentifier} for deposit {DepositId}: {Error}",
                    request.JobIdentifier, request.DepositId, metsResult.ErrorMessage);
                return new ProcessPipelineResult
                {
                    Status = PipelineJobStates.CompletedWithErrors,
                    Errors =
                    [
                        new Error
                        {
                            Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} could not add its outputs to the METS: {metsResult.ErrorMessage}"
                        }
                    ],
                    CleanupProcessJob = false
                };
            }

            // Issue #507: everything else is recorded, but a virus check that didn't happen must not
            // pass quietly. The METS has no virus check for any file (MetadataReader records one only
            // for a scan that ran), and the run says why.
            var virusCheckProblem = VirusCheckProblem(
                $"{metadataProcessPath}{pipelineToolOptions.Value.DirectorySeparator}logs{pipelineToolOptions.Value.DirectorySeparator}viruscheck-log.txt");
            if (virusCheckProblem != null)
            {
                logger.LogError("Pipeline job run {JobIdentifier} for deposit {DepositId}: {Problem}",
                    request.JobIdentifier, request.DepositId, virusCheckProblem);
                return new ProcessPipelineResult
                {
                    Status = PipelineJobStates.CompletedWithErrors,
                    Errors = [new Error { Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId}: {virusCheckProblem}" }],
                    CleanupProcessJob = false
                };
            }

            // Reporting this status below is what releases the deposit's lock now: Preservation API
            // does it atomically with the status write when the run's own user still holds it
            // (issue #299). There is nothing left for Pipeline API to retry or fail on here.
            logger.LogInformation("Returning a completed status for job {JobIdentifier} for deposit {DepositId}.", request.JobIdentifier, workspaceManager.Deposit.Id);
            if (infected.Count > 0)
            {
                // Still Completed: the scan worked. The job says what it found, so a caller that
                // polls for Completed can't take it to mean clean (#551).
                logger.LogWarning("Pipeline job run {JobIdentifier} for deposit {DepositId} found a virus in {Count} file(s): {Files}",
                    request.JobIdentifier, request.DepositId, infected.Count, string.Join(", ", infected));
            }
            return new ProcessPipelineResult
            {
                Status = PipelineJobStates.Completed,
                Infected = infected.Count > 0 ? infected : null
            };

        }

        // Brunnhilde failed, but Exif was started concurrently alongside it and may still be running -
        // join it here (rather than leaving it orphaned) so it can't still be writing to the process
        // folder when Handle()'s finally block deletes it.
        await exifTask;

        var (forceCompleteOnFailure, cleanupProcessJobOnFailure) = await CheckIfForceComplete(request, workspaceManager.Deposit, cancellationToken);
        // At this point we have not modified the METS file, the ETag for this workspace is still valid
        if (forceCompleteOnFailure)
        {
            return await ForceCompleteReturn(cleanupProcessJobOnFailure, request, workspaceManager.Deposit, cancellationToken);
        }

        return new ProcessPipelineResult
        {
            Status = PipelineJobStates.CompletedWithErrors,
            Errors = [new Error { Message = "Issue producing Brunnhilde files." }]
        };
    }

    private (string, string, string, string) GetFilePaths(WorkspaceManager workspaceManager, string depositPath)
    {
        var depositId = workspaceManager.DepositSlug;
        var separator = pipelineToolOptions.Value.DirectorySeparator;
        var objectFolder = pipelineToolOptions.Value.ObjectsFolder;
        var processFolder = pipelineToolOptions.Value.ProcessFolder;
        string metadataPath;
        string metadataProcessPath;
        string objectPath;

        if (workspaceManager.IsBagItLayout)
        {
            metadataPath = $"{depositPath}{separator}data{separator}metadata";
            metadataProcessPath =
                $"{processFolder}{separator}{depositId}{separator}data{separator}metadata{separator}{BrunnhildeFolderName}";
            objectPath = $"{depositPath}{separator}data{separator}{objectFolder}";
        }
        else
        {
            metadataPath = $"{depositPath}{separator}metadata";
            metadataProcessPath =
                $"{processFolder}{separator}{depositId}{separator}metadata{separator}{BrunnhildeFolderName}";
            objectPath = $"{depositPath}{separator}{objectFolder}";
        }


        if (!Directory.Exists(processFolder) && processFolder != null)
            Directory.CreateDirectory(processFolder);

        if (!Directory.Exists(metadataProcessPath))
            Directory.CreateDirectory(metadataProcessPath);

        return (metadataPath, metadataProcessPath, objectPath, depositPath);
    }

    private async Task<Result<ItemsAffected>> DeleteBrunnhildeFoldersAndFiles(
        ExecutePipelineJob request, WorkspaceManager workspaceManager)
    {
        // This is an expensive operation (refresh=true):
        var root = await workspaceManager.RefreshCombinedDirectory();

        var workingDirectoryResult = await workspaceManager.GetFileSystemWorkingDirectory();

        var workingDirectory = workingDirectoryResult.Value!;

        var (directories, files) = root.Value!.Flatten();
        var deleteSelection = new DeleteSelection
        {
            DeleteFromDepositFiles = true,
            DeleteFromMets = true,
            Deposit = null,
            Items = []
        };

        if (workspaceManager.IsBagItLayout)
        {
            deleteSelection.DeleteFromRoot = true;
            var bagitFiles = workingDirectory.Files.Where(x => !x.LocalPath.Contains("METSlike.json"));

            foreach (var bagitFile in bagitFiles)
            {
                deleteSelection.Items.Add(new MinimalItem
                {
                    IsDirectory = false,
                    RelativePath = bagitFile.LocalPath,
                    Whereabouts = Whereabouts.Both
                });
            }
        }

        var testPath = $"{FolderNames.Metadata}";
        foreach (var directory in directories)
        {
            if (directory.LocalPath!.StartsWith(testPath) && directory.LocalPath.ToLower() != "metadata" && !directory.LocalPath.StartsWith(FolderNames.MetadataAdHoc))
            {
                deleteSelection.Items.Add(new MinimalItem
                {
                    IsDirectory = true,
                    RelativePath = directory.LocalPath,
                    Whereabouts = Whereabouts.Both
                });
            }
        }

        foreach (var file in files)
        {
            if (file.LocalPath!.StartsWith(testPath) && !file.LocalPath.StartsWith(FolderNames.MetadataAdHoc))
            {
                deleteSelection.Items.Add(new MinimalItem
                {
                    IsDirectory = false,
                    RelativePath = file.LocalPath,
                    Whereabouts = Whereabouts.Both
                });
            }
        }

        deleteSelection.ContinueIfFail = pipelineToolOptions.Value.PipelineMetadataFoldersList;
        var resultDelete = await workspaceManager.DeleteItems(deleteSelection, request.GetUserName());
        return resultDelete;
    }


    private async Task<(
        List<Result<CreateFolderResult>?> createSubFolderResult,
        List<Result<SingleFileUploadResult>?> uploadFileResult, bool forceComplete, bool cleanupProcess)> UploadFilesToMetadataRecursively(
            ExecutePipelineJob request,
            string sourcePathForFilesAndDirectories, string depositPath,
            Deposit deposit, CancellationToken cancellationToken) //string sourcePathForFiles,
    {
        try
        {

            var (forceCompleteBeforeUpload, cleanupProcessBeforeUpload) = await CheckIfForceComplete(request, deposit, cancellationToken);
            // At this point we have not modified the METS file, the ETag for this workspace is still valid
            if (forceCompleteBeforeUpload || cleanupProcessBeforeUpload)
            {
                logger.LogInformation("Exited UploadFilesToMetadataRecursively() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                return (createSubFolderResult: [], uploadFileResult: [], forceCompleteBeforeUpload, cleanupProcessBeforeUpload);
            }

            var context = new StringBuilder();
            context.Append("metadata");

            logger.LogInformation("context {Context}", context);

            //create Brunnhilde folder first
            var createSubFolderResult = new List<Result<CreateFolderResult>?>();

            //Now Create all the directories
            foreach (var dirPath in Directory.GetDirectories(sourcePathForFilesAndDirectories, "*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                logger.LogInformation("dir path {DirPath}", dirPath);
                var (forceCompleteDirectoryUpload, cleanupProcessDirectoryUpload) = await CheckIfForceComplete(request, deposit, cancellationToken);
                // At this point we have not modified the METS file, the ETag for this workspace is still valid
                if (forceCompleteDirectoryUpload || cleanupProcessDirectoryUpload)
                {
                    logger.LogInformation("Exited UploadFilesToMetadataRecursively() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                    return (createSubFolderResult: [], uploadFileResult: [], forceCompleteDirectoryUpload, cleanupProcessDirectoryUpload);
                }

                createSubFolderResult.Add(await CreateMetadataSubFolderOnS3(request, dirPath));
            }

            var uploadFileResult = new List<Result<SingleFileUploadResult>?>();

            foreach (var filePath in Directory.GetFiles(sourcePathForFilesAndDirectories, "*.*", SearchOption.AllDirectories)
                         .OrderBy(p => p, StringComparer.Ordinal))
            {
                logger.LogInformation("Upload file path {FilePath}", filePath);
                if (filesToIgnore.Any(filePath.Contains))
                    continue;

                var (forceCompleteFileUpload, cleanupProcessFileUpload) = await CheckIfForceComplete(request, deposit, cancellationToken);
                // At this point we have not modified the METS file, the ETag for this workspace is still valid
                if (forceCompleteFileUpload || cleanupProcessFileUpload)
                {
                    logger.LogInformation("Exited UploadFilesToMetadataRecursively() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                    return (createSubFolderResult: [], uploadFileResult: [], forceCompleteFileUpload, cleanupProcessFileUpload);
                }

                var (uploadFileToS3Result, uploadFileToS3ForcedComplete, uploadFileToS3CleanupProcess) = await UploadFileToDepositOnS3(request, filePath, sourcePathForFilesAndDirectories, deposit, cancellationToken);
                if (uploadFileToS3Result != null && (uploadFileToS3ForcedComplete || uploadFileToS3CleanupProcess || !uploadFileToS3Result.Success))
                {
                    logger.LogInformation("Exited UploadFilesToMetadataRecursively() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                    return (createSubFolderResult: [], uploadFileResult: [], uploadFileToS3ForcedComplete, uploadFileToS3CleanupProcess);
                }

                uploadFileResult.Add(uploadFileToS3Result);
            }

            foreach (var subFolder in createSubFolderResult)
            {
                logger.LogInformation(
                    "subFolder.ErrorMessage {ErrorMessage} , subFolder?.Value?.Context {Context} subFolder?.Value?.Created {Created}",
                    subFolder?.ErrorMessage, subFolder?.Value?.Context, subFolder?.Value?.Created);
            }

            foreach (var uploadFile in uploadFileResult)
            {
                logger.LogInformation(" uploadFile.Value.Context {Context}", uploadFile?.Value?.Context);
            }

            if (createSubFolderResult.Any() && uploadFileResult.Any())
            {
                return (createSubFolderResult, uploadFileResult, false, false);
            }

        }
        catch (Exception ex)
        {
            logger.LogError(ex, " Caught error in copy files recursively from {SourcePathForFilesAndDirectories} to {DepositPath}", sourcePathForFilesAndDirectories, depositPath);
            return (createSubFolderResult: [], uploadFileResult: [], false, false);
        }

        return (createSubFolderResult: [], uploadFileResult: [], false, false);
    }

    private async Task<Result<CreateFolderResult>?> CreateMetadataSubFolderOnS3(ExecutePipelineJob request, string dirPath)
    {
        // refresh: false - a fresh Deposit/METS ETag is still fetched every call (necessary, since
        // each successful CreateFolder writes to METS and changes its ETag - the next call needs the
        // new one or its own write fails an optimistic-concurrency precondition check), but this skips
        // the expensive full S3 file-system walk. CreateFolder (via Storage.AddToDepositFileSystem)
        // incrementally keeps the deposit's cached file-system snapshot accurate as each item is
        // created, so GetDeposit + a cheap cached-JSON read is sufficient here - a full walk of the
        // whole deposit on every single folder/file call was costing ~40s each on a large deposit,
        // repeated 20+ times for one job's metadata upload alone (LPII-135).
        var workspaceResult = await GetWorkspaceManager(request, false);
        var workspaceManager = workspaceResult.Value!;

        var context = new StringBuilder();
        var metadataContext = "metadata";
        context.Append(metadataContext);
        var di = new DirectoryInfo(dirPath);
        if (di.Parent?.Name.ToLower() == BrunnhildeFolderName &&
            !context.ToString().Contains($"/{BrunnhildeFolderName}")) //TODO
            context.Append($"/{BrunnhildeFolderName}");

        logger.LogInformation("BrunnhildeFolderName {BrunnhildeFolderName}", BrunnhildeFolderName);
        logger.LogInformation("di.Name {DirectoryName} context {Context}", di.Name, context);
        var result = await workspaceManager.CreateFolder(
            di.Name, context.ToString(), false, request.GetUserName(), false);

        if (!result.Success)
        {
            logger.LogError("Error code for dir path {DirPath}: {ErrorCode}", dirPath, result.ErrorCode);
            logger.LogError("Error message for dir path {DirPath}: {ErrorMessage}", dirPath, result.ErrorMessage);
            logger.LogError("Error failure for dir path {DirPath}: {Failure}", dirPath, result.Failure);
        }

        return result;
    }

    private async Task<(Result<SingleFileUploadResult>?, bool, bool)> UploadFileToDepositOnS3(ExecutePipelineJob request, string filePath,
        string? sourcePath, Deposit deposit, CancellationToken cancellationToken, bool bagitFile = false)
    {
        var context = new StringBuilder();
        var metadataContext =  bagitFile ? string.Empty : "metadata";
        context.Append(metadataContext);

        var (forceCompleteUploadS3, cleanupProcessUploadS3) = await CheckIfForceComplete(request, deposit, cancellationToken);

        if (forceCompleteUploadS3 || cleanupProcessUploadS3)
        {
            logger.LogInformation("Exited UploadFileToDepositOnS3() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
            return (null, forceCompleteUploadS3, cleanupProcessUploadS3);
        }

        if (!string.IsNullOrWhiteSpace(sourcePath) &&
            !IsPipelineOutput(filePath, sourcePath, pipelineToolOptions.Value.PipelineMetadataFoldersList))
        {
            if(!bagitFile)
                return (null, false, false);
        }


        var fi = new FileInfo(filePath);

        if (fi.Directory == null)
        {
            return (null, false, false);
        }

        var contextPath = string.Empty;

        if (!bagitFile && !string.IsNullOrWhiteSpace(sourcePath))
        {
            contextPath = metadataContext + "/" + Path.GetRelativePath(
                sourcePath,
                fi.Directory.FullName).Replace(@"\", "/");
        }


        if (fi.Directory.Name.ToLower() == BrunnhildeFolderName &&
            !context.ToString().Contains($"/{BrunnhildeFolderName}"))
            context.Append($"/{BrunnhildeFolderName}");

        var checksum = Checksum.Sha256FromFile(fi);

        // A failure, not a skip (issue #507): skipping the ClamAV log would leave the METS with no
        // virus check while the run reported success.
        if (string.IsNullOrEmpty(checksum))
            return (Result.FailNotNull<SingleFileUploadResult>(ErrorCodes.UnknownError, $"Could not compute a checksum for {filePath}"), false, false);

        var stream = GetFileStream(filePath);
        var result = await UploadFileToBucketDeposit(request, stream, filePath, contextPath, checksum, bagitFile);


        if (!result.Success)
        {
            logger.LogError("Error code for file path {FilePath}: {ErrorCode}", filePath, result.ErrorCode);
            logger.LogError("Error message for file path {FilePath}: {ErrorMessage}", filePath, result.ErrorMessage);
            logger.LogError("Error failure for file path {FilePath}: {Failure}", filePath, result.Failure);
        }
        else
        {
            logger.LogInformation("uploaded file {Uploaded} with context {Context}", result.Value?.Uploaded, result.Value?.Context);
        }

        await stream.DisposeAsync();
        return (result, false, false);
    }

    private async Task<Result<SingleFileUploadResult>> UploadFileToBucketDeposit(
        ExecutePipelineJob request, Stream stream, string filePath, string? contextPath, string checksum, bool bagitFile = false)
    {
        // refresh: false - see the comment on CreateMetadataSubFolderOnS3's equivalent call: this
        // still fetches a fresh Deposit/METS ETag (required, since each successful upload writes to
        // METS and changes its ETag) via a cheap GetDeposit + cached-JSON read, without repeating the
        // expensive full S3 file-system walk on every single file upload (LPII-135).
        var fi = new FileInfo(filePath);
        try
        {
            MimeTypes.TryGetMimeType(filePath.GetSlug(), out var contentType);

            if (string.IsNullOrEmpty(contentType))
                return Result.FailNotNull<SingleFileUploadResult>(ErrorCodes.UnknownError,
                    "Could not find file content type");

            var workspaceManagerResult = await GetWorkspaceManager(request, false);

            var result = await workspaceManagerResult.Value!.UploadSingleSmallFile(
                stream, stream.Length, fi.Name, checksum, fi.Name, contentType, contextPath, request.GetUserName(), true, bagitFile); //bagit file

            return result;
        }
        catch (Exception ex)
        {
            return Result.FailNotNull<SingleFileUploadResult>(ErrorCodes.UnknownError, ex.Message);
        }
    }

    private static Stream GetFileStream(string filePath)
    {
        if (!File.Exists(filePath)) throw new Exception($"{filePath} file not found.");
        Stream result = File.OpenRead(filePath);
        if (result.Length > 0)
        {
            result.Seek(0, SeekOrigin.Begin);
        }

        return result;
    }

    /// <summary>
    /// Force the objects/ folder contents to be re-processed - PATCH the METS
    /// </summary>
    /// <param name="request"></param>
    /// <param name="depositPath"></param>
    /// <returns>
    /// The result of the METS update, and the files in which the scan found a virus (#551), read
    /// from the same refreshed view of the deposit that the METS is updated from.
    /// </returns>
    private async Task<(Result<ItemsAffected>, List<InfectedFile>)> AddObjectsToMets(ExecutePipelineJob request, string depositPath)
    {
        // refresh: false here too - a fresh Deposit/METS ETag is needed (the folder/file creation
        // above has since changed it), but the file-system tree itself gets rebuilt unconditionally
        // just below via RefreshCombinedDirectory() regardless, so there's no point paying for two
        // full S3 walks back to back.
        var workspaceManagerResult = await GetWorkspaceManager(request, false);
        var workspaceManager = workspaceManagerResult.Value!;
        var (_, _, objectPath, _) = GetFilePaths(workspaceManager, depositPath);
        var minimalItems = new List<MinimalItem>();

        if (workspaceManager.IsBagItLayout)
            depositPath += "/data";

        foreach (var filePath in Directory.GetFiles(objectPath, "*.*", SearchOption.AllDirectories)
                     .OrderBy(p => p, StringComparer.Ordinal))
        {
            var relativePath = Path.GetRelativePath(
                depositPath,
                filePath).Replace(@"\", "/");

            minimalItems.Add(
                new MinimalItem
                {
                    RelativePath = relativePath,
                    IsDirectory = false,
                    Whereabouts = Whereabouts.Both
                });

        }

        var combinedResult = await workspaceManager.RefreshCombinedDirectory();
        if (combinedResult is not { Success: true, Value: not null })
        {
            logger.LogError("Could not read deposit file system.");
        }

        var contentRoot = combinedResult.Value!;
        var wbsToAdd = minimalItems
            .Select(m => m.ResolveFromContentRoot(contentRoot))
            .OfType<WorkingBase>()
            .ToList();

        return (await workspaceManager.AddItemsToMets(wbsToAdd, request.GetUserName()), contentRoot.GetInfectedFiles());
    }


    private async Task<(bool, bool)> CheckIfForceComplete(ExecutePipelineJob request, Deposit deposit, CancellationToken cancellationToken)
    {
        var depositPipelineResults = await preservationApiClient.GetPipelineJobResultsForDeposit(
            request.DepositId, CancellationToken.None);

        if (depositPipelineResults.Value == null) return (false, false);
        var job = depositPipelineResults.Value.FirstOrDefault(
            x => x.JobId == request.JobIdentifier && x.Status == PipelineJobStates.CompletedWithErrors);
        var forceComplete = job != null;

        var cleanupProcessJob = job is { Errors: not null } &&
                                job.Errors.Any(x => x.Message.Contains("Cleaned up as previous processing did not complete"));

        // No lock release here: a job only reaches completedWithErrors, which is what forceComplete
        // detects, by way of a terminal status report - and Preservation API releases the lock
        // itself, atomically with that status write, the moment it lands (issue #299). By the time
        // this method observes forceComplete == true, the lock is already gone.
        return (forceComplete, cleanupProcessJob);
    }

    private async void CheckIfProcessRunning(ExecutePipelineJob request, Deposit deposit, CancellationToken cancellationToken)
    {
        try
        {
            if (processId == 0)
                return;

            var (forceComplete, _) = await CheckIfForceComplete(request, deposit, cancellationToken);
            if (forceComplete)
            {
                logger.LogInformation("This job {JobId} was force completed and thus attempting kill the Brunnhilde process", request.JobIdentifier);

                var process = Process.GetProcessById(processId);

                if (!string.IsNullOrEmpty(process.ProcessName))
                {
                    Process[] pname = Process.GetProcessesByName(process.ProcessName);

                    if (pname.Length > 0 && !process.HasExited)
                    {
                        process.Kill(true);

                        logger.LogInformation("Process killed for job id {JobId}", request.JobIdentifier);
                        processTimer.Stop();
                        processTimer.Enabled = false;

                        await tokensCatalog[monitorForceCompleteId].CancelAsync();
                    }
                }

                processTimer.Stop();
                processTimer.Enabled = false;
            }
        }
        catch (ArgumentException e)
        {
            logger.LogError(e, "Process is not running for job {JobId} and process id {ProcessId}", request.JobIdentifier, processId);
            processTimer.Stop();
            processTimer.Enabled = false;
        }
        catch (Exception e)
        {
            logger.LogError(e, "Attempted to kill process for job {JobId}", request.JobIdentifier);
            processTimer.Stop();
            processTimer.Enabled = false;
        }
    }

    // No longer async: it no longer awaits anything (see the comment below), but stays Task-returning
    // so every "return await ForceCompleteReturn(...)" call site is unaffected.
    private Task<ProcessPipelineResult> ForceCompleteReturn(bool cleanupProcessJob, ExecutePipelineJob request,
        Deposit deposit, CancellationToken cancellationToken)
    {
        // No lock release here either, for the same reason as CheckIfForceComplete above: the lock
        // is already gone by the time this is called.
        if (!cleanupProcessJob)
        {
            logger.LogInformation(
                "Exited as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId} has been force completed.",
                request.JobIdentifier, request.DepositId);
            return Task.FromResult(new ProcessPipelineResult
            {
                Status = PipelineJobStates.CompletedWithErrors,
                Errors =
                [
                    new Error
                    {
                        Message = $"Pipeline job run {request.JobIdentifier} for {request.DepositId} was force completed"
                    }
                ]
            });
        }

        logger.LogInformation(
            "Exited as the pipeline job run has been cleaned up as previous processing did not complete {JobIdentifier} for deposit {DepositId}.",
            request.JobIdentifier, request.DepositId);

        return Task.FromResult(new ProcessPipelineResult
        {
            Status = PipelineJobStates.CompletedWithErrors,
            Errors = [new Error { Message = "Cleaned up as previous processing did not complete" }],
            CleanupProcessJob = true
        });
    }

    // "clamscan --version" (via clamscan-shim.sh -> clamdscan) normally returns
    // "ClamAV <engine-version>/<daily-db-version>/<date>", recording which signature database a
    // scan ran against - the part of this provenance that actually matters for preservation. If
    // clamd's VERSION command is disabled, clamdscan instead prints just "ClamAV <engine-version>"
    // (digital-preservation#363: the distro's clamav-daemon default, not a scan failure - scans
    // themselves are unaffected). internal, not private, so Pipeline.API.Tests can exercise the
    // parsing without spawning clamscan.
    internal static readonly Regex VirusDefinitionWithSignatureDatabaseVersion =
        new(@"ClamAV [\d.]+/\d+/", RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    internal static bool HasSignatureDatabaseVersion(string virusDefinition) =>
        VirusDefinitionWithSignatureDatabaseVersion.IsMatch(virusDefinition);

    /// <summary>
    /// Null when Brunnhilde's ClamAV log shows a scan that ran; otherwise what went wrong, for the
    /// run's errors (issue #507).
    /// </summary>
    internal static string? VirusCheckProblem(string clamLogPath)
    {
        // "This run": a file can still carry a virus check from an earlier run, which is left alone.
        const string check = "Check that ClamAV is installed, that clamd is running, and that it has its signature database.";
        if (!File.Exists(clamLogPath))
        {
            return $"the virus check didn't run: ClamAV left no log, so this run recorded no virus check. {check}";
        }
        var log = File.ReadAllText(clamLogPath);
        if (!MetadataReader.ScanRan(log))
        {
            return $"the virus check didn't run: ClamAV's log shows no completed scan, so this run recorded no virus check. {check}";
        }
        var errors = MetadataReader.ScanErrors(log);
        if (errors.Count > 0)
        {
            var first = errors[0];
            return $"ClamAV couldn't scan {errors.Count} path(s), so files there are recorded as not scanned: " +
                   $"{first.Path} ({first.Message.Trim()}){(errors.Count > 1 ? " and others" : "")}.";
        }
        return null;
    }

    private async Task<string> GetVirusDefinition()
    {
        try
        {
            var clamScanPath = pipelineToolOptions.Value.PathToClamScan.HasText()
                ? pipelineToolOptions.Value.PathToClamScan
                : "clamscan";

            using var process = new Process()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = clamScanPath,
                    Arguments = "--version",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            process.Start();
            // clamd can be mid-scan and holding every MaxThreads worker when this "--version" call
            // comes in (it queues behind the scan on the same clamd thread pool via clamscan-shim.sh),
            // so this can block for as long as a large deposit's scan takes. A synchronous
            // ReadToEnd()/WaitForExit() here would tie up a real .NET thread-pool thread for that
            // whole time, which starves the process (including unrelated HttpClient calls and the
            // ASP.NET Core health check) - see LPII-135.
            string result = await process.StandardOutput.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (result.HasText() && !HasSignatureDatabaseVersion(result))
            {
                logger.LogWarning(
                    "Virus-check provenance is missing the signature database version: {VirusDefinition}. " +
                    "clamd's VERSION command is likely disabled (digital-preservation#363) - scans " +
                    "are unaffected, but preservation provenance no longer records which signature " +
                    "database was used.", result.Trim());
            }
            return result;
        }
        catch (Exception e)
        {
            // Not silently: an empty definition used to become an empty file (issue #507).
            logger.LogWarning(e, "Could not run clamscan --version for the virus definition");
            return string.Empty;
        }

    }

    private async Task RunExif(string processPath, string objectPath)
    {
        logger.LogInformation("About to run exif");
        var exifToolLocation = pipelineToolOptions.Value.ExifToolLocation;
        var separator = pipelineToolOptions.Value.DirectorySeparator;
        logger.LogInformation("Exif tool location {Location}", exifToolLocation);

        try
        {
            using var process = new Process()
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = exifToolLocation,
                    Arguments = $" -a -r {objectPath}",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };

            logger.LogInformation("object path for exif command {ObjectPath}", objectPath);
            logger.LogInformation("About to start exif process.");

            var exifPath = $"{processPath}{separator}exif";
            logger.LogInformation("Exif output path {OutputPath}", exifPath);
            logger.LogInformation("Exif process path {ProcessPath}", processPath);
            Directory.CreateDirectory(exifPath);

            process.Start();

            // Stream ExifTool's stdout straight to disk instead of buffering the whole combined
            // output (tens of MB for a large deposit with thousands of files) into one in-memory
            // string. The old ReadToEndAsync + logging-the-whole-string + WriteAllTextAsync pattern
            // held multiple full copies of this text in memory at once and contributed to an OOM
            // kill (exitCode 137) while processing a real deposit - see LPII-135. CopyToAsync on the
            // raw BaseStream also avoids the ~2x memory cost of decoding to a .NET (UTF-16) string
            // first, and the CloudWatch per-event size limit that the old single giant log line risked.
            var outputFilePath = $"{exifPath}{separator}exif_output.txt";
            await using (var fileStream = new FileStream(
                             outputFilePath, FileMode.Create, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
            {
                await process.StandardOutput.BaseStream.CopyToAsync(fileStream);
            }

            var outputLength = new FileInfo(outputFilePath).Length;
            logger.LogInformation("Exif output written to {OutputPath} ({Length} bytes)", outputFilePath, outputLength);

            await process.WaitForExitAsync();
        }
        catch(Exception e)
        {
            logger.LogError(e, "Issue running exif tool for objects in the object path {ObjectPath} error {Exception}", objectPath, e.Message);
        }
    }

    private async Task<bool> BagAndCheckObjectFileDigests(
        WorkspaceManager workspaceManager,
        string? depositId,
        string metadataPathForProcessFilesAndDirectories,
        string depositPath,
        CancellationToken cancellationToken)
    {
        try
        {
            var separator = pipelineToolOptions.Value.DirectorySeparator;
            var bagitRoot = pipelineToolOptions.Value.ProcessFolderBagit;
            var processFolderBagitDeposit = $"{bagitRoot}{separator}{depositId}";
            if (string.IsNullOrEmpty(bagitRoot)
                || string.IsNullOrEmpty(depositId)
                || !PathX.IsUnderRoot(bagitRoot, processFolderBagitDeposit))
            {
                // Without a slug the path would be the shared BagIt root itself, and concurrent jobs
                // would bag over each other. Fail this job instead.
                logger.LogError("Refusing to bag deposit {DepositId}: {Path} is not a per-deposit folder under {Root}",
                    depositId, processFolderBagitDeposit, pipelineToolOptions.Value.ProcessFolderBagit);
                return false;
            }

            logger.LogInformation("metadataPathForProcessFilesAndDirectories {MetadataPathForProcessFilesAndDirectories}", metadataPathForProcessFilesAndDirectories);
            logger.LogInformation("depositPath {DepositPath}", depositPath);
            logger.LogInformation("processFolderBagitDeposit {ProcessFolderBagitDeposit}", processFolderBagitDeposit);
            logger.LogInformation("separator {Separator}", separator);

            PrepareBagitWorkspace(
                metadataPathForProcessFilesAndDirectories,
                depositPath,
                processFolderBagitDeposit,
                separator);

            if (!await RunBagItProcess(processFolderBagitDeposit, cancellationToken))
            {
                return false;
            }

            return await VerifyObjectDigests(
                workspaceManager,
                depositPath,
                processFolderBagitDeposit,
                separator,
                cancellationToken);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Issue running the bagit process for deposit {Deposit}", depositId);
            return false;
        }
    }

    //--------------------------------------------------------------

    private void PrepareBagitWorkspace(
        string metadataPath,
        string depositPath,
        string processFolder,
        string separator)
    {
        logger.LogInformation("in PrepareBagitWorkspace");

        CopyDirectory(metadataPath, $"{processFolder}{separator}metadata", true);
        CopyDirectory(
            $"{depositPath}{separator}data{separator}objects",
            $"{processFolder}{separator}objects",
            true);

    }
    //----------------------------------------------------------------

    private async Task<bool> RunBagItProcess(
        string processFolderBagitDeposit,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("in RunBagItProcess");
        try
        {
            logger.LogInformation("pipelineToolOptions.Value.BagitProcessFilename: {BagitProcessFilename}", pipelineToolOptions.Value.BagitProcessFilename);
            logger.LogInformation("pipelineToolOptions.Value.BagitScript: {BagitScript}", pipelineToolOptions.Value.BagitScript);
            logger.LogInformation("processFolderBagitDeposit {DepositInProcessFolder}", processFolderBagitDeposit);

            using var processBagit = new Process
            {
                StartInfo =
                {
                    FileName = pipelineToolOptions.Value.BagitProcessFilename,
                    Arguments =
                        $" {pipelineToolOptions.Value.BagitScript}  {processFolderBagitDeposit} ",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                }
            };

            processBagit.Start();
            await processBagit.WaitForExitAsync(cancellationToken);

            logger.LogInformation("RunBagItProcess exit code {ExitCode}", processBagit.ExitCode);
            return processBagit.ExitCode == 0;
        }
        catch (Exception e)
        {
            logger.LogError(e, "exception caught in RunBagItProcess");
            return false;
        }
    }
    //---------------------------------------------------------------------
    private async Task<bool> VerifyObjectDigests(
        WorkspaceManager workspaceManager,
        string depositPath,
        string processFolderBagitDeposit,
        string separator,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("in VerifyObjectDigests");

        try
        {
            var root = (await workspaceManager.RefreshCombinedDirectory()).Value!;
            var (_, files) = root.Flatten();

            var objectsFiles = files
                .Where(x => x.LocalPath?.StartsWith(FolderNames.Objects) == true)
                .ToList();

            var oldManifestPath = $"{depositPath}{separator}manifest-sha256.txt";

            if (!File.Exists(oldManifestPath))
            {
                logger.LogError("Could not find old manifest file");
                return true;
            }

            var oldManifestBytes = await File.ReadAllBytesAsync(oldManifestPath, cancellationToken);

            if (oldManifestBytes.Length == 0)
            {
                logger.LogError("Old manifest file is empty");
                return true;
            }

            var oldBagItSha256Values =
                await BagItManifest.ParseAsync(new MemoryStream(oldManifestBytes));

            if (objectsFiles.Count == 0)
            {
                return true;
            }

            var newManifestPath =
                $"{processFolderBagitDeposit}{separator}manifest-sha256.txt";

            var newBagItSha256Values =
                await BagItManifest.ParseAsync(
                    new MemoryStream(
                        await File.ReadAllBytesAsync(newManifestPath, cancellationToken)));

            return CompareObjectDigests(
                oldBagItSha256Values,
                newBagItSha256Values,
                objectsFiles);
        }
        catch (Exception e)
        {
            logger.LogError(e, "exception caught in VerifyObjectDigests");
            return false;
        }

    }
    //-------------------------------------------------------
    private bool CompareObjectDigests(
        Dictionary<string, string> oldDigests,
        Dictionary<string, string> newDigests,
        List<CombinedFile> objectsFiles)
    {
        logger.LogInformation("in CompareObjectDigests");
        try
        {
            foreach (var (key, newDigest) in newDigests)
            {
                if (!key.StartsWith($"{FolderNames.BagItData}/{FolderNames.Objects}"))
                {
                    continue;
                }

                if (oldDigests.TryGetValue(key, out var oldDigest) &&
                    oldDigest == newDigest)
                {
                    continue;
                }

                logger.LogInformation(
                    "new objects file {EntryKey} digest doesn't match with old manifest digest value",
                    key);

                var metsFile = objectsFiles.FirstOrDefault(
                    x => x.LocalPath == key.RemoveStart($"{FolderNames.BagItData}/"));

                var digestInMets = metsFile?.FileInMets?.Digest;

                if (digestInMets == newDigest)
                {
                    continue;
                }

                logger.LogError(
                    "Digest mismatch - METS file and Bagit disagree on digest for file {EntryKey}",
                    key);
                return false;
            }

            return true;
        }
        catch (Exception e)
        {
            logger.LogError(e, "exception caught in CompareObjectDigests");
            return false;
        }

    }


    private void CopyDirectory(string sourceDir, string destinationDir, bool recursive)
    {
        try
        {
            // Get information about the source directory
            var dir = new DirectoryInfo(sourceDir);

            var dirExists = dir.Exists;
            logger.LogInformation("Directory exists {DirExists}", dirExists);
            logger.LogInformation("line 1324 sourceDir {SourceDir}", sourceDir);

            // Check if the source directory exists
            if (!dir.Exists)
                throw new DirectoryNotFoundException($"Source directory not found: {dir.FullName}");

            // Cache directories before we start copying
            var dirs = dir.GetDirectories();

            if (!Directory.Exists(destinationDir))
                // Create the destination directory
                Directory.CreateDirectory(destinationDir);

            // Get the files in the source directory and copy to the destination directory
            foreach (var file in dir.GetFiles())
            {
                logger.LogInformation("source file {SourceFile}", file);
                var targetFilePath = Path.Combine(destinationDir, file.Name);
                logger.LogInformation("target file {TargetFile}", targetFilePath);
                var fileCopied = file.CopyTo(targetFilePath);
                logger.LogInformation("file copied {FileCopied}", fileCopied.Name);
            }

            // If recursive and copying subdirectories, recursively call this method
            if (!recursive) return;
            foreach (var subDir in dirs)
            {
                logger.LogInformation("destinationDir: {DestinationDir}", destinationDir);
                logger.LogInformation("subDir.Name: {SubDirName}", subDir.Name);
                var newDestinationDir = Path.Combine(destinationDir, subDir.Name);
                logger.LogInformation("newDestinationDir: {NewDestinationDir}", newDestinationDir);

                CopyDirectory(subDir.FullName, newDestinationDir, true);
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "error in CopyDirectory");
        }

    }

    private async Task<(List<Result<SingleFileUploadResult>?> uploadFileResult, bool forceComplete, bool cleanupProcess)> UploadBagitFilesToRoot(
        ExecutePipelineJob request, Deposit deposit, CancellationToken cancellationToken)
    {
        var separator = pipelineToolOptions.Value.DirectorySeparator;
        // The resolved deposit's own slug, not the raw request.DepositId - see the comment in Handle's
        // finally block on why the two can differ.
        var processFolderBagitDeposit = $"{pipelineToolOptions.Value.ProcessFolderBagit}{separator}{deposit.Id?.GetSlug()}";

        try
        {
            var (forceCompleteBeforeUpload, cleanupProcessBeforeUpload) = await CheckIfForceComplete(request, deposit, cancellationToken);
            // At this point we have not modified the METS file, the ETag for this workspace is still valid
            if (forceCompleteBeforeUpload || cleanupProcessBeforeUpload)
            {
                logger.LogInformation("Exited UploadBagitFilesToRoot() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                return (uploadFileResult: [], forceCompleteBeforeUpload, cleanupProcessBeforeUpload);
            }

            var uploadFileResult = new List<Result<SingleFileUploadResult>?>();

            foreach (var filePath in Directory.GetFiles($"{processFolderBagitDeposit}", "*.*", SearchOption.TopDirectoryOnly))
            {
                logger.LogInformation("Upload file path {FilePath}", filePath);
                if (filesToIgnore.Any(filePath.Contains))
                    continue;

                var (forceCompleteFileUpload, cleanupProcessFileUpload) = await CheckIfForceComplete(request, deposit, cancellationToken);
                // At this point we have not modified the METS file, the ETag for this workspace is still valid
                if (forceCompleteFileUpload || cleanupProcessFileUpload)
                {
                    logger.LogInformation("Exited UploadBagitFilesToRoot() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                    return (uploadFileResult: [], forceCompleteFileUpload, cleanupProcessFileUpload);
                }

                var (uploadFileToS3Result, uploadFileToS3ForcedComplete, uploadFileToS3CleanupProcess) = await UploadFileToDepositOnS3(request, filePath, processFolderBagitDeposit, deposit, cancellationToken, true);
                if (uploadFileToS3Result != null && (uploadFileToS3ForcedComplete || uploadFileToS3CleanupProcess || !uploadFileToS3Result.Success))
                {
                    logger.LogInformation("Exited UploadBagitFilesToRoot() method as the pipeline job run has been forced complete {JobIdentifier} for deposit {DepositId}", request.JobIdentifier, request.DepositId);
                    return (uploadFileResult: [], uploadFileToS3ForcedComplete, uploadFileToS3CleanupProcess);
                }

                uploadFileResult.Add(uploadFileToS3Result);
            }

            foreach (var uploadFile in uploadFileResult)
            {
                logger.LogInformation(" uploadFile.Value.Context {Context}", uploadFile?.Value?.Context);
            }

            if (uploadFileResult.Count > 0)
                return (uploadFileResult, false, false);

        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Caught error in copying files recursively from {ProcessFolderBagitDeposit} to {DepositId}", processFolderBagitDeposit, deposit.Id);
            return (uploadFileResult: [], false, false);
        }

        return (uploadFileResult: [], false, false);
    }

}


