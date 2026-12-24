namespace Storage.API.Features.Import;

/// <summary>
/// Configuration for import job execution, bound once (in Storage.API.Infrastructure.ServiceCollectionX.AddStorageCore)
/// instead of read as raw keys, with their defaults repeated, in up to two places each
/// (<see cref="ImportJobRunner"/>, <see cref="Data.ImportJobResultStore"/>, <see cref="ImportJobReapService"/>
/// and the old <c>ImportJobHeartbeatSettings</c> all carried their own copy of a default - issue #388).
/// </summary>
public class ImportJobOptions
{
    public const string SectionName = "ImportJobs";

    /// <summary>
    /// How often the heartbeat loop writes, not how long a missed heartbeat is tolerated for (that's
    /// <see cref="HeartbeatWindowMinutes"/>) - deliberately two separate knobs. Whichever host
    /// actually runs <see cref="ImportJobRunner"/> - the Storage API in in-process mode, or the
    /// separate SQS Importer in deployed environments - reads this from its own configuration.
    /// </summary>
    public int HeartbeatIntervalSeconds { get; set; } = 60;

    /// <summary>
    /// A running job (one that has sent at least one heartbeat) whose heartbeat is older than this is
    /// treated as abandoned. Checked by <see cref="Data.ImportJobResultStore"/>, which always runs in
    /// the Storage API regardless of which host executes jobs.
    /// </summary>
    public int HeartbeatWindowMinutes { get; set; } = 10;

    /// <summary>
    /// How often <see cref="ImportJobReapService"/> sweeps for stale running jobs across every
    /// Archival Group, not just one a caller happens to be touching right now.
    /// </summary>
    public int ReapSweepIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// How long <see cref="ImportJobCommitReconciler"/> waits for Fedora to finish an interrupted
    /// commit before recording that its outcome couldn't be confirmed (issue #444). Long: our largest
    /// measured commit took 22 minutes, and nothing in Fedora aborts a slow one.
    /// </summary>
    public int CommitReconcileGiveUpMinutes { get; set; } = 12 * 60;

    /// <summary>
    /// How long <see cref="ImportJobCommitReconciler"/> waits for Fedora to answer one GET of an
    /// interrupted commit's transaction. A GET past the transaction's expiry blocks until the commit
    /// ends, so not answering in time means it is still committing: the job is checked again next
    /// sweep. Keeps one long commit from holding up the sweep (#501 review).
    /// </summary>
    public int CommitReconcileTransactionCheckSeconds { get; set; } = 60;

    /// <summary>
    /// If the interval were ever configured at or above the window, a live job's own gaps between
    /// heartbeats could be mistaken for abandonment - checked at startup (via ValidateOnStart, where
    /// this is registered) rather than discovered later as jobs failing inexplicably mid-run (issue
    /// #354 review: the Storage API checking only its own two settings missed a misconfigured
    /// importer interval in SQS mode - now both hosts validate the same bound options, unconditionally
    /// regardless of which one actually executes jobs, the same as the static Validate it replaces did).
    /// </summary>
    public bool HeartbeatIntervalIsSafelyBelowWindow() => HeartbeatIntervalSeconds < HeartbeatWindowMinutes * 60;

    /// <summary>
    /// How many import jobs one importer runs at once, each for a different Archival Group (issue
    /// #446; one active job per group is enforced when a job is queued, #460). 1, the default, is
    /// the behaviour before #446. Above 1, <see cref="StagingBudgetBytes"/> must be set: concurrent
    /// jobs are what can fill Fedora's staging disk (issue #461).
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    /// <summary>
    /// The bytes of Fedora's staging disk that admitted import jobs may reserve between them (issue
    /// #461). Null, the default, admits every job without counting. Set it per environment from the
    /// size of Fedora's staging volume, below the staging-disk alarm's threshold: 75% of the
    /// filesystem is suggested. A configured number, not a free-space reading, so that admission
    /// decisions taken by several importers at once agree.
    /// </summary>
    public long? StagingBudgetBytes { get; set; }

    /// <summary>
    /// Added to a job's staging estimate for each resource it touches, for Fedora's header files and
    /// filesystem block rounding. Measured at about 14 KB per file on dev (issue #461); 64 KiB leaves
    /// room.
    /// </summary>
    public long StagingAllowancePerResourceBytes { get; set; } = 64 * 1024;

    /// <summary>
    /// How long a job that doesn't fit the staging budget waits before it is tried again. At most
    /// 900, SQS's longest message delay. The reap sweep re-queues a job left waiting for twice this,
    /// in case an importer died between taking its message and re-sending it.
    /// </summary>
    public int StagingWaitDelaySeconds { get; set; } = 300;

    /// <summary>Checked at startup, like the heartbeat settings above.</summary>
    public bool ConcurrencyIsSafelyConfigured() =>
        MaxConcurrentJobs >= 1
        && (MaxConcurrentJobs == 1 || StagingBudgetBytes is > 0)
        && StagingBudgetBytes is null or > 0
        && StagingAllowancePerResourceBytes >= 0
        && StagingWaitDelaySeconds is >= 1 and <= 900;
}
