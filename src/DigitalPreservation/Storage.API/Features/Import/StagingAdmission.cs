using DigitalPreservation.Common.Model.Import;

namespace Storage.API.Features.Import;

/// <summary>
/// What an import job will stage on Fedora's disk before its commit (issue #461): every byte it adds
/// or replaces, plus an allowance for each resource it touches. Measured on dev, Fedora stages the
/// content's size plus about 14 KB a file, and doesn't double it at commit.
/// </summary>
public static class StagingEstimate
{
    public static long Bytes(ImportJob importJob, long allowancePerResourceBytes)
    {
        var content = importJob.BinariesToAdd.Sum(b => Math.Max(0, b.Size))
                      + importJob.BinariesToPatch.Sum(b => Math.Max(0, b.Size));
        var resources = importJob.ContainersToAdd.Count + importJob.BinariesToAdd.Count
                        + importJob.BinariesToPatch.Count
                        + importJob.ContainersToRename.Count + importJob.BinariesToRename.Count
                        + importJob.ContainersToDelete.Count + importJob.BinariesToDelete.Count;
        return content + resources * Math.Max(0, allowancePerResourceBytes);
    }
}

public enum StagingAdmission
{
    /// <summary>Reserved, and the job is claimed: its first heartbeat is written. Run it.</summary>
    Admitted,

    /// <summary>
    /// Doesn't fit beside the jobs already admitted, or an older job is waiting first. Nothing is
    /// reserved; the job is marked as waiting, and should be tried again after a delay.
    /// </summary>
    WaitForStaging,

    /// <summary>
    /// Not this caller's to run: the job has already started (a duplicate delivery of its message,
    /// which SQS allows), or has already ended.
    /// </summary>
    NotClaimable
}

public record StagingAdmissionResult(StagingAdmission Outcome, long ReservedByOthersBytes = 0, bool OlderJobWaiting = false);
