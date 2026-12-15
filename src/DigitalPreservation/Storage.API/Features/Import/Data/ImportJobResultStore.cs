using System.Text.Json;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.ChangeDiscovery;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Storage.API.Data;
using Storage.API.Fedora.Model;

namespace Storage.API.Features.Import.Data;

using Activity = DigitalPreservation.Common.Model.ChangeDiscovery.Activity;
using ImportJobEntity = Storage.API.Data.Entities.ImportJob;

public class ImportJobResultStore(
    StorageContext dbContext,
    ILogger<ImportJobResultStore> logger,
    IOptions<ImportJobOptions> importJobOptions,
    Converters converters) : IImportJobResultStore
{
    // A job whose processor crashed or was killed mid-run (e.g. an ECS task restart) stops sending
    // heartbeats, which would otherwise wedge its Archival Group's imports behind a 409 Conflict
    // forever. Treat a running job (one that has sent at least one heartbeat) whose heartbeat is
    // older than this as abandoned. Configurable mainly so a long local debugging session (where a
    // breakpoint pauses the heartbeat loop too) can widen it rather than get reaped mid-pause.
    private TimeSpan HeartbeatWindow =>
        TimeSpan.FromMinutes(importJobOptions.Value.HeartbeatWindowMinutes);


    public async Task<Result<int>> GetTotalImportJobs(CancellationToken cancellationToken)
    {
        try
        {
            var total = await dbContext.ImportJobs
                .Where(j => j.EndTime != null)
                .CountAsync(cancellationToken: cancellationToken);
            return Result.Ok(total); 
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.FailNotNull<int>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<List<Activity>>> GetActivityPageOfResults(int page, int pageSize, CancellationToken cancellationToken)
    {
        try
        {
            var entities = await dbContext.ImportJobs
                .AsNoTracking() // see the comment on the equivalent query in GetActiveJobsForArchivalGroup
                .Where(j => j.EndTime != null)
                .OrderBy(j => j.EndTime)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync(cancellationToken);

            var importJobs = entities
                .Select(MakeActivity)
                .ToList();
            return Result.OkNotNull(importJobs); 
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.FailNotNull<List<Activity>>(ErrorCodes.UnknownError, e.Message);
        }
    }

    internal static Activity MakeActivity(API.Data.Entities.ImportJob importJob)
    {
        // A job that created the Archival Group leaves SourceVersion null (ExecuteImportJob only
        // ever sets it for an update) and NewVersion set on success - the same distinction
        // Preservation API's own stream makes. A failed job (NewVersion null too) and a row with no
        // stored result both fall through to Update, since there is nothing to show was created.
        var activityType = ActivityTypes.Update;
        if (importJob.ImportJobResultJson != null)
        {
            var importJobResult = JsonSerializer.Deserialize<ImportJobResult>(importJob.ImportJobResultJson);
            if (importJobResult is { SourceVersion: null, NewVersion: not null })
            {
                activityType = ActivityTypes.Create;
            }
        }

        return new Activity
        {
            Type = activityType,
            Object = new ActivityObject
            {
                Id = importJob.ImportJobResultUri!,
                Type = nameof(ImportJobResult),
                SeeAlso =
                [
                    new ActivityObject
                    {
                        Id = importJob.ArchivalGroup,
                        Type = nameof(ArchivalGroup)
                    }
                ]
            },
            StartTime = importJob.Received,
            EndTime = importJob.EndTime!.Value
        };
    }

    public async Task<Result<List<string>>> GetActiveJobsForArchivalGroup(Uri? archivalGroup, CancellationToken cancellationToken)
    {
        try
        {
            // AsNoTracking: this read never mutates these entities via SaveChanges (reaping is a
            // raw conditional UPDATE below, invisible to the change tracker by design). Tracking
            // them here would plant a stale snapshot in this DbContext's identity map - any later
            // query on the same context (same request/scope) for a row this method just reaped
            // would then see pre-reap values instead of what the raw UPDATE actually wrote.
            var activeJobs = await dbContext.ImportJobs
                .AsNoTracking()
                .Where(ij => ij.ArchivalGroup == archivalGroup && ij.Active)
                .ToListAsync(cancellationToken);

            var jobIds = new List<string>();
            foreach (var job in activeJobs)
            {
                // A null heartbeat means the job has never started executing, i.e. it is still
                // queued - it is never reaped here by age. SQS retains a message for up to 14 days,
                // so it may simply not have been picked up yet; the dead-letter case (it never will
                // be) needs an operator path, not an automatic one, since nothing here can tell the
                // two apart. In-process mode's equivalent (the queue itself is lost on restart) is
                // handled separately, once, at startup - see FailOrphanedWaitingJobs.
                if (job.LastHeartbeat != null && await TryReapStaleRunningJob(job, cancellationToken))
                {
                    continue;
                }
                jobIds.Add(job.Id);
            }
            return Result.OkNotNull(jobIds);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.FailNotNull<List<string>>(ErrorCodes.UnknownError, e.Message);
        }
    }

    /// <summary>
    /// See the interface doc comment (issue #366). Only touches a row that is currently Active with
    /// no heartbeat, via a single conditional UPDATE guarded by both conditions, so it can't race a
    /// heartbeat that starts arriving between the checks below and this write.
    /// </summary>
    public async Task<Result<ImportJobResult>> CancelStuckImportJob(string jobIdentifier, string reason, CancellationToken cancellationToken)
    {
        try
        {
            // AsNoTracking: see the comment on the equivalent query in GetActiveJobsForArchivalGroup.
            var job = await dbContext.ImportJobs.AsNoTracking()
                .SingleOrDefaultAsync(ij => ij.Id == jobIdentifier, cancellationToken);
            if (job == null)
            {
                return Result.FailNotNull<ImportJobResult>(ErrorCodes.NotFound, $"Import job {jobIdentifier} could not be found");
            }
            if (!job.Active)
            {
                return Result.FailNotNull<ImportJobResult>(ErrorCodes.Conflict, $"Import job {jobIdentifier} is not active; there is nothing to cancel");
            }
            if (job.LastHeartbeat != null)
            {
                return Result.FailNotNull<ImportJobResult>(ErrorCodes.Conflict,
                    $"Import job {jobIdentifier} has a heartbeat (last seen {job.LastHeartbeat:O}); if it has genuinely " +
                    "stalled the automatic reap will clear it. This operator path is only for a job that never sent one at all.");
            }

            var cancelledResult = BuildCancelledResult(job, reason);
            var resultJson = JsonSerializer.Serialize(cancelledResult);

            var rowsAffected = await dbContext.ImportJobs
                .Where(ij => ij.Id == jobIdentifier && ij.Active && ij.LastHeartbeat == null)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(ij => ij.Active, false)
                        .SetProperty(ij => ij.ImportJobResultJson, resultJson)
                        .SetProperty(ij => ij.EndTime, cancelledResult.DateFinished)
                        .SetProperty(ij => ij.ImportJobResultUri, cancelledResult.Id),
                    cancellationToken);

            if (rowsAffected == 0)
            {
                // A heartbeat arrived, or the job otherwise changed state, between the checks above
                // and this write - report the conflict rather than a result that no longer holds.
                return Result.FailNotNull<ImportJobResult>(ErrorCodes.Conflict,
                    $"Import job {jobIdentifier} changed state while being cancelled; it may have started running or already finished.");
            }

            logger.LogWarning(
                "Operator cancelled stuck import job {JobId} for Archival Group {ArchivalGroup}: {Reason}",
                jobIdentifier, job.ArchivalGroup, reason);
            return Result.OkNotNull(cancelledResult);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.FailNotNull<ImportJobResult>(ErrorCodes.UnknownError, e.Message);
        }
    }

    /// <summary>
    /// Builds the completedWithErrors result for <see cref="CancelStuckImportJob"/>. Prefers the
    /// job's own last-known stored result, same as <see cref="BuildAbandonedResult"/>, but falls
    /// back to synthesising a minimal one from the originally submitted ImportJob (which
    /// <see cref="SaveImportJob"/> always stores) when there is no stored result at all - true of
    /// the oldest rows (issue #245's May/June 2025 residue), which predate the "waiting" result
    /// that QueueImportJob now writes at queue time, and which this operator path exists for.
    /// </summary>
    private ImportJobResult BuildCancelledResult(ImportJobEntity job, string reason)
    {
        var existing = BuildAbandonedResult(job, reason);
        if (existing != null)
        {
            return existing;
        }

        var originalImportJob = JsonSerializer.Deserialize<ImportJob>(job.ImportJobJson)!;
        var now = DateTime.UtcNow;
        return new ImportJobResult
        {
            Id = converters.GetStorageImportJobResultId(job.ArchivalGroup.GetPathUnderRoot()!, job.Id),
            Status = ImportJobStates.CompletedWithErrors,
            ArchivalGroup = job.ArchivalGroup,
            ImportJob = originalImportJob.Id ?? job.ArchivalGroup,
            OriginalImportJob = originalImportJob.OriginalId,
            Created = job.Received ?? now,
            CreatedBy = originalImportJob.LastModifiedBy,
            LastModified = now,
            LastModifiedBy = originalImportJob.LastModifiedBy,
            DateFinished = now,
            Errors = [new Error { Message = reason }]
        };
    }

    /// <summary>
    /// Periodic sweep across every Archival Group, not just the one a caller happens to be queuing
    /// into right now - <see cref="GetActiveJobsForArchivalGroup"/> alone leaves a group whose only
    /// job was abandoned blocked forever, because nothing then asks about that group again until a
    /// human intervenes (issue #354 review). Driven by <c>ImportJobReapService</c> on a timer.
    /// </summary>
    public async Task<Result<int>> ReapAllStaleRunningJobs(CancellationToken cancellationToken)
    {
        try
        {
            // AsNoTracking: see the comment on the equivalent query in GetActiveJobsForArchivalGroup.
            var activeJobs = await dbContext.ImportJobs
                .AsNoTracking()
                .Where(ij => ij.Active && ij.LastHeartbeat != null)
                .ToListAsync(cancellationToken);

            var reapedCount = 0;
            foreach (var job in activeJobs)
            {
                if (await TryReapStaleRunningJob(job, cancellationToken))
                {
                    reapedCount++;
                }
            }
            return Result.Ok(reapedCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.Fail<int>(ErrorCodes.UnknownError, e.Message);
        }
    }

    /// <summary>
    /// Attempts to reap one running job via a single conditional UPDATE guarded by the database's
    /// own clock (not this process's), so it cannot race a heartbeat or the runner's own final write
    /// landing between the read above and this write: if either already happened, the WHERE clause
    /// simply matches no rows, and this is a no-op rather than a lost update.
    /// </summary>
    /// <remarks>Internal for tests: the SQL's own <c>commit_started IS NULL</c> guard covers a commit that
    /// started after <paramref name="job"/> was read, which the check below can't see.</remarks>
    internal async Task<bool> TryReapStaleRunningJob(ImportJobEntity job, CancellationToken cancellationToken)
    {
        if (job.CommitStarted != null)
        {
            // Issue #444: Fedora may have finished this job's commit after its importer died, so it
            // isn't failed here. ImportJobCommitReconciler decides its outcome; until then it stays
            // Active and keeps blocking its Archival Group.
            return false;
        }

        var abandonedResult = BuildAbandonedResult(job, $"abandoned: no heartbeat since {job.LastHeartbeat:O}");
        if (abandonedResult == null)
        {
            logger.LogError(
                "Cannot reap stale active import job {JobId}: no storable result to fail it with", job.Id);
            return false;
        }

        var resultJson = JsonSerializer.Serialize(abandonedResult);
        var rowsAffected = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE import_jobs
            SET active = false,
                import_job_result_json = {resultJson},
                end_time = {abandonedResult.DateFinished},
                import_job_result_uri = {abandonedResult.Id}
            WHERE id = {job.Id}
              AND active
              AND commit_started IS NULL
              AND last_heartbeat < now() - {HeartbeatWindow}
            """, cancellationToken);

        if (rowsAffected > 0)
        {
            logger.LogWarning(
                "Reaped stale active import job {JobId} for Archival Group {ArchivalGroup}: no heartbeat since {LastHeartbeat}",
                job.Id, job.ArchivalGroup, job.LastHeartbeat);
            return true;
        }
        return false;
    }

    public async Task<Result<int>> FailOrphanedWaitingJobs(string reason, CancellationToken cancellationToken)
    {
        try
        {
            var orphaned = await dbContext.ImportJobs
                .AsNoTracking() // see the comment on the equivalent query in GetActiveJobsForArchivalGroup
                .Where(ij => ij.Active && ij.LastHeartbeat == null)
                .ToListAsync(cancellationToken);

            var failedCount = 0;
            foreach (var job in orphaned)
            {
                var result = BuildAbandonedResult(job, reason);
                if (result == null)
                {
                    logger.LogError(
                        "Cannot fail orphaned waiting import job {JobId}: no storable result to fail it with", job.Id);
                    continue;
                }
                var resultJson = JsonSerializer.Serialize(result);
                var rowsAffected = await dbContext.ImportJobs
                    .Where(ij => ij.Id == job.Id && ij.Active)
                    .ExecuteUpdateAsync(setters => setters
                            .SetProperty(ij => ij.Active, false)
                            .SetProperty(ij => ij.ImportJobResultJson, resultJson)
                            .SetProperty(ij => ij.EndTime, result.DateFinished)
                            .SetProperty(ij => ij.ImportJobResultUri, result.Id),
                        cancellationToken);
                if (rowsAffected > 0)
                {
                    failedCount++;
                    logger.LogWarning("Failed orphaned waiting import job {JobId} at startup: {Reason}", job.Id, reason);
                }
            }
            return Result.Ok(failedCount);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.Fail<int>(ErrorCodes.UnknownError, e.Message);
        }
    }

    /// <summary>
    /// Builds a completedWithErrors result from a job's own last-known stored result (so it keeps
    /// the real ArchivalGroup/Deposit/CreatedBy/Id etc.), for recording an abandoned job. Null if
    /// there is nothing to build from - a job with no result on file at all, which SaveImportJob's
    /// paired initial write should always have produced, but a method with external callers should
    /// not assume.
    /// </summary>
    private static ImportJobResult? BuildAbandonedResult(ImportJobEntity job, string reason)
    {
        if (job.ImportJobResultJson == null)
        {
            return null;
        }
        var result = JsonSerializer.Deserialize<ImportJobResult>(job.ImportJobResultJson);
        if (result == null)
        {
            return null;
        }
        result.Status = ImportJobStates.CompletedWithErrors;
        result.DateFinished = DateTime.UtcNow;
        result.Errors = [.. result.Errors ?? [], new Error { Message = reason }];
        return result;
    }

    public async Task<Result<bool>> RecordCommitStarted(
        string jobIdentifier, ImportJobResult importJobResult, Uri transaction, CancellationToken cancellationToken)
    {
        try
        {
            var resultJson = JsonSerializer.Serialize(importJobResult);
            var transactionUri = transaction.ToString();
            // The database's own clock, as for the heartbeat.
            var rowsAffected = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE import_jobs
                SET import_job_result_json = {resultJson},
                    commit_started = now(),
                    commit_transaction = {transactionUri}
                WHERE id = {jobIdentifier} AND active
                """, cancellationToken);
            return Result.Ok(rowsAffected > 0);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Recording the commit start of import job {JobId} failed", jobIdentifier);
            return Result.Fail<bool>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<List<StaleCommittingJob>>> GetStaleCommittingJobs(CancellationToken cancellationToken)
    {
        try
        {
            // The staleness test is on the database's clock, like the reap's.
            var staleIds = await dbContext.Database.SqlQuery<string>($"""
                SELECT id AS "Value" FROM import_jobs
                WHERE active
                  AND commit_started IS NOT NULL
                  AND last_heartbeat < now() - {HeartbeatWindow}
                """).ToListAsync(cancellationToken);
            if (staleIds.Count == 0)
            {
                return Result.OkNotNull(new List<StaleCommittingJob>());
            }

            // AsNoTracking: see the comment on the equivalent query in GetActiveJobsForArchivalGroup.
            var entities = await dbContext.ImportJobs.AsNoTracking()
                .Where(ij => staleIds.Contains(ij.Id))
                .ToListAsync(cancellationToken);

            var jobs = new List<StaleCommittingJob>();
            foreach (var entity in entities)
            {
                var importJob = JsonSerializer.Deserialize<ImportJob>(entity.ImportJobJson);
                var result = entity.ImportJobResultJson == null
                    ? null
                    : JsonSerializer.Deserialize<ImportJobResult>(entity.ImportJobResultJson);
                if (importJob == null || result == null || entity.CommitStarted == null || entity.CommitTransaction == null)
                {
                    logger.LogError("Cannot reconcile import job {JobId}: its stored job, result or commit record is missing", entity.Id);
                    continue;
                }
                jobs.Add(new StaleCommittingJob(entity.Id, importJob, result, entity.CommitStarted.Value, entity.CommitTransaction));
            }
            return Result.OkNotNull(jobs);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Finding stale import jobs whose commit had started failed");
            return Result.FailNotNull<List<StaleCommittingJob>>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<bool>> SaveReconciledImportJobResult(
        string jobIdentifier, ImportJobResult importJobResult, CancellationToken cancellationToken)
    {
        try
        {
            var resultJson = JsonSerializer.Serialize(importJobResult);
            var rowsAffected = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE import_jobs
                SET active = false,
                    import_job_result_json = {resultJson},
                    end_time = {importJobResult.DateFinished},
                    import_job_result_uri = {importJobResult.Id}
                WHERE id = {jobIdentifier}
                  AND active
                  AND commit_started IS NOT NULL
                  AND last_heartbeat < now() - {HeartbeatWindow}
                """, cancellationToken);
            return Result.Ok(rowsAffected > 0);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Saving the reconciled result of import job {JobId} failed", jobIdentifier);
            return Result.Fail<bool>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result> Heartbeat(string jobIdentifier, CancellationToken cancellationToken)
    {
        try
        {
            // The database's own clock, not this process's: the importer writing the beat and the
            // Storage API comparing it later may be on different machines.
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE import_jobs
                SET last_heartbeat = now()
                WHERE id = {jobIdentifier} AND active
                """, cancellationToken);
            return Result.Ok();
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.Fail(ErrorCodes.UnknownError, e.Message);
        }
    }

    // Any fixed key will do: it only has to be the same for every admission (issues #446 and #461).
    private const long StagingAdmissionLockKey = 446_461;

    public async Task<Result<StagingAdmissionResult>> TryAdmit(
        string jobIdentifier, long estimateBytes, long? stagingBudgetBytes, CancellationToken cancellationToken)
    {
        try
        {
            await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
            // Postgres's default isolation (read committed) would let two admissions both see room for
            // the last space; the lock makes them take turns, across every importer.
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock({StagingAdmissionLockKey})", cancellationToken);

            var job = await dbContext.ImportJobs
                .AsNoTracking()
                .Where(ij => ij.Id == jobIdentifier)
                .Select(ij => new { ij.Active, ij.LastHeartbeat, ij.Received })
                .SingleOrDefaultAsync(cancellationToken);
            if (job == null || !job.Active || job.LastHeartbeat != null)
            {
                await transaction.CommitAsync(cancellationToken);
                return Result.OkNotNull(new StagingAdmissionResult(StagingAdmission.NotClaimable));
            }

            long reservedByOthers = 0;
            var olderJobWaiting = false;
            if (stagingBudgetBytes.HasValue)
            {
                reservedByOthers = await dbContext.ImportJobs
                    .Where(ij => ij.Active && ij.Id != jobIdentifier && ij.StagingReservedBytes != null)
                    .SumAsync(ij => ij.StagingReservedBytes ?? 0, cancellationToken);
                // First come, first served: without this, a stream of small jobs could keep a large
                // one waiting for ever.
                olderJobWaiting = job.Received != null && await dbContext.ImportJobs
                    .AnyAsync(ij => ij.Active && ij.Id != jobIdentifier
                                    && ij.LastHeartbeat == null && ij.StagingWaitingSince != null
                                    && ij.Received < job.Received, cancellationToken);

                if (olderJobWaiting || reservedByOthers + estimateBytes > stagingBudgetBytes.Value)
                {
                    // The time of this refusal, not the first: the sweep for lost re-sends then only
                    // finds a job that no delivery has tried for twice the delay. First come, first
                    // served orders by Received, so it doesn't need the first refusal's time.
                    await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                        UPDATE import_jobs
                        SET staging_waiting_since = now()
                        WHERE id = {jobIdentifier} AND active
                        """, cancellationToken);
                    await transaction.CommitAsync(cancellationToken);
                    return Result.OkNotNull(new StagingAdmissionResult(
                        StagingAdmission.WaitForStaging, reservedByOthers, olderJobWaiting));
                }
            }

            // The reservation and the first heartbeat together: from here the job is running, so a
            // second delivery of its message finds it NotClaimable above.
            var claimed = await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE import_jobs
                SET staging_reserved_bytes = {estimateBytes},
                    staging_reserved_at = now(),
                    staging_waiting_since = NULL,
                    last_heartbeat = now()
                WHERE id = {jobIdentifier} AND active AND last_heartbeat IS NULL
                """, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return Result.OkNotNull(new StagingAdmissionResult(
                claimed > 0 ? StagingAdmission.Admitted : StagingAdmission.NotClaimable, reservedByOthers));
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not admit import job {JobIdentifier}: {Message}", jobIdentifier, e.Message);
            return Result.FailNotNull<StagingAdmissionResult>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<List<string>>> TakeStaleStagingWaits(TimeSpan olderThan, CancellationToken cancellationToken)
    {
        try
        {
            var seconds = olderThan.TotalSeconds;
            var ids = await dbContext.Database.SqlQuery<string>($"""
                UPDATE import_jobs
                SET staging_waiting_since = now()
                WHERE active AND last_heartbeat IS NULL
                  AND staging_waiting_since IS NOT NULL
                  AND staging_waiting_since < now() - make_interval(secs => {seconds})
                RETURNING id AS "Value"
                """).ToListAsync(cancellationToken);
            return Result.OkNotNull(ids);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not take stale staging waits: {Message}", e.Message);
            return Result.FailNotNull<List<string>>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<bool>> SaveFinalImportJobResult(
        string jobIdentifier, ImportJobResult importJobResult, CancellationToken cancellationToken)
    {
        try
        {
            var resultJson = JsonSerializer.Serialize(importJobResult);
            var rowsAffected = await dbContext.ImportJobs
                .Where(ij => ij.Id == jobIdentifier && ij.Active)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(ij => ij.Active, false)
                        .SetProperty(ij => ij.ImportJobResultJson, resultJson)
                        .SetProperty(ij => ij.EndTime, importJobResult.DateFinished)
                        .SetProperty(ij => ij.ImportJobResultUri, importJobResult.Id),
                    cancellationToken);
            return Result.Ok(rowsAffected > 0);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.Fail<bool>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<bool>> SaveRunningImportJobResult(
        string jobIdentifier, ImportJobResult importJobResult, CancellationToken cancellationToken)
    {
        try
        {
            var resultJson = JsonSerializer.Serialize(importJobResult);
            // Deliberately does not SetProperty(Active, true): the row is either already Active (the
            // common case - this just records progress) or it was reaped out from under this job
            // between dequeue and here, in which case the WHERE below matches no rows and this must
            // stay a no-op rather than resurrecting it.
            var rowsAffected = await dbContext.ImportJobs
                .Where(ij => ij.Id == jobIdentifier && ij.Active)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(ij => ij.ImportJobResultJson, resultJson),
                    cancellationToken);
            return Result.Ok(rowsAffected > 0);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.Fail<bool>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result> SaveImportJob(string jobIdentifier, ImportJob importJob, CancellationToken cancellationToken)
    {
        if (importJob.ArchivalGroup == null)
        {
            return Result.Fail(ErrorCodes.BadRequest, "Ingest Job must specify an archival group");
        }

        try
        {
            await dbContext.ImportJobs.AddAsync(
                new API.Data.Entities.ImportJob
                {
                    Id = jobIdentifier, 
                    ArchivalGroup = importJob.ArchivalGroup,
                    ImportJobJson = JsonSerializer.Serialize(importJob),
                    Active = true,
                    Received = DateTime.UtcNow
                }, 
                cancellationToken);
            await dbContext.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
        catch (DbUpdateException e) when (IsOneActiveJobPerArchivalGroupViolation(e))
        {
            // The caller's check for an active job raced another request for the same Archival
            // Group, and that one inserted first (issue #460). Stop tracking the rejected row, so a
            // later save on this context doesn't try to insert it again.
            foreach (var entry in e.Entries)
            {
                entry.State = EntityState.Detached;
            }
            logger.LogWarning(e, "Import job {JobId} for Archival Group {ArchivalGroup} lost a race to another active job",
                jobIdentifier, importJob.ArchivalGroup);
            return Result.Fail(ErrorCodes.Conflict,
                $"There is already an active import job for Archival Group {importJob.ArchivalGroup}");
        }
        catch (Exception e)
        {
            return Result.Fail(ErrorCodes.UnknownError, e.Message);
        }
    }

    private static bool IsOneActiveJobPerArchivalGroupViolation(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && pg.ConstraintName == StorageContext.OneActiveImportJobPerArchivalGroupIndexName;

    public async Task<Result> SaveImportJobResult(
        string jobIdentifier, 
        ImportJobResult importJobResult, 
        bool active, 
        bool ended,
        CancellationToken cancellationToken)
    {
        try
        {
            var entity = await dbContext.ImportJobs.FindAsync([jobIdentifier], cancellationToken);
            if (entity == null)
            {
                return Result.Fail(ErrorCodes.NotFound, $"Import job {jobIdentifier} could not be found");
            }
            entity.ImportJobResultJson = JsonSerializer.Serialize(importJobResult);
            entity.Active = active;
            if (ended)
            {
                entity.EndTime = importJobResult.DateFinished!;
                entity.ImportJobResultUri = importJobResult.Id;
            }
            await dbContext.SaveChangesAsync(cancellationToken);
            return Result.Ok();
        }
        catch (Exception e)
        {
            return Result.Fail(ErrorCodes.UnknownError, e.Message);
        }
    }


    public async Task<Result<ImportJob?>> GetImportJob(string jobIdentifier, CancellationToken cancellationToken)
    {
        try
        {
            var entity = await dbContext.ImportJobs.AsNoTracking().SingleOrDefaultAsync(ij => ij.Id == jobIdentifier, cancellationToken);
            if (entity == null)
            {
                return Result.Fail<ImportJob>(ErrorCodes.NotFound, $"Import job {jobIdentifier} could not be found");
            }
            var importJob = JsonSerializer.Deserialize<ImportJob>(entity.ImportJobJson);
            if (importJob == null)
            {
                return Result.Fail<ImportJob>(ErrorCodes.UnknownError, $"Import job {jobIdentifier} has no JSON body in storage.");
            }
            return Result.Ok(importJob);
        }
        catch (Exception e)
        {
            return Result.Fail<ImportJob>(ErrorCodes.UnknownError, e.Message);
        }
    }

    public async Task<Result<ImportJobResult?>> GetImportJobResult(string jobIdentifier, CancellationToken cancellationToken)
    {        
        try
        {
            var entity = await dbContext.ImportJobs.AsNoTracking().SingleOrDefaultAsync(ij => ij.Id == jobIdentifier, cancellationToken);
            if (entity == null)
            {
                return Result.Fail<ImportJobResult>(ErrorCodes.NotFound, $"Import job {jobIdentifier} could not be found");
            }
            if (entity.ImportJobResultJson == null)
            {
                return Result.Fail<ImportJobResult>(ErrorCodes.UnknownError, $"Result for Import Job {jobIdentifier} has no JSON body in storage.");
            }
            var importJobResult = JsonSerializer.Deserialize<ImportJobResult>(entity.ImportJobResultJson);
            if (importJobResult == null)
            {
                return Result.Fail<ImportJobResult>(ErrorCodes.UnknownError, $"Result for Import Job {jobIdentifier} could not be deserialised.");
            }
            return Result.Ok(importJobResult);
        }
        catch (Exception e)
        {
            return Result.Fail<ImportJobResult>(ErrorCodes.UnknownError, e.Message);
        }
    }
}