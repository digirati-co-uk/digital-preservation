using DigitalPreservation.Common.Model;
using System.Net;
using Amazon.S3;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Utils;
using Storage.API.Fedora;
using Storage.API.Fedora.Vocab;

namespace Storage.API.Features.Import;

public enum CommitVerification
{
    /// <summary>S3 shows the new version, and Fedora agrees.</summary>
    Confirmed,

    /// <summary>S3 was read and the version never moved: the commit didn't happen.</summary>
    ConfirmedNotCommitted,

    /// <summary>No trustworthy read was ever made.</summary>
    CouldNotConfirm,

    /// <summary>
    /// S3 shows the new version but Fedora doesn't (issue #459): Fedora died between OCFL committing and
    /// its own database committing. The version exists, but the group needs repair before its next import.
    /// </summary>
    FedoraDisagrees
}

/// <param name="Outcome">What the check concluded.</param>
/// <param name="NewVersion">The head version S3 reported, once a read succeeded.</param>
/// <param name="Message">For <see cref="CommitVerification.FedoraDisagrees"/>, what disagreed.</param>
public record CommitVerificationResult(CommitVerification Outcome, string? NewVersion = null, string? Message = null);

/// <summary>
/// Decides whether a commit whose own response can't be trusted actually happened. Used by
/// <see cref="Requests.ExecuteImportJobHandler"/> after a connection error, a gateway status or a
/// cancelled commit PUT (issue #383), and by <see cref="ImportJobCommitReconciler"/> after the importer
/// died mid-commit (issue #444). Every caller must already have waited for the transaction to finish.
///
/// It asks S3 first, as #383 did: the OCFL root inventory's head version. When that shows the new
/// version, it then asks Fedora too (issue #459): S3 can show a version that Fedora's database doesn't,
/// if Fedora died after writing the root inventory and before its own commit. Fedora must list the same
/// number of versions, and one resource the job added must be there, or one it deleted gone.
/// </summary>
public class CommitOutcomeVerifier(
    IFedoraClient fedoraClient,
    ILogger logger,
    Func<TimeSpan, CancellationToken, Task>? delayOverride = null)
{
    /// <summary>
    /// Exponential backoff between attempts (2s, 4s, 8s, 16s - about 30s in all) gives Fedora time to
    /// finish a commit that was still running when the PUT's own response became untrustworthy.
    /// </summary>
    public const int MaxAttempts = 5;

    public const string RunbookPointer =
        "The Archival Group needs checking: see docs/internals/wedged-archival-group.md, state 3 (#447)";

    /// <summary>
    /// For a commit confirmed not to have happened. Nothing changed in Fedora, but a commit cut short
    /// during its upload can leave files in S3 that block the next attempt. For an update, that's an
    /// orphaned version directory (state 1), and the next import fails with a 409. For a create,
    /// it's a half-created object (state 2), and creating the group again fails with a 500. Both
    /// the importer and the reconciler add this, so the job's own error says what to check
    /// (#447: rehearsed on dev, where the job said "confirmed not committed" and nothing more).
    /// </summary>
    public static string NotCommittedRunbookPointer(bool isUpdate) => isUpdate
        ? "If the Archival Group's next import fails with a 409 from the commit, the interrupted commit may have " +
          "left an orphaned version directory in S3: see docs/internals/wedged-archival-group.md, state 1 (#447)"
        : "If creating the Archival Group again fails with a 500, the interrupted commit may have left a " +
          "half-created object in S3: see docs/internals/wedged-archival-group.md, state 2 (#447)";

    private readonly Func<TimeSpan, CancellationToken, Task> delay = delayOverride ?? Task.Delay;

    /// <summary>
    /// Polls with backoff. A cheap version check each time (issue #244: a full read of a wide group can
    /// take 10-30 minutes), never anything read before the commit. A new group existing at all, with a
    /// version, is committed; an update needs its version to have moved past <paramref name="sourceVersion"/>.
    ///
    /// Any exception from a read is an unconfirmed attempt. The one exception: for a create, S3 saying
    /// the group doesn't exist is evidence the create never committed, because the transaction has
    /// already finished, so there is nothing left for a retry to wait out (issue #383).
    ///
    /// CancellationToken.None for the delays: by now work may be committed to Fedora, and a caller
    /// shutting down must not cut the check short.
    /// </summary>
    public async Task<CommitVerificationResult> Verify(
        string archivalGroupPathUnderRoot, bool isUpdate, string? sourceVersion, ImportJobResult changes)
    {
        var check = new VerificationCheck(archivalGroupPathUnderRoot, isUpdate, sourceVersion, changes);
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var settled = await Attempt(check, attempt);
            if (settled != null)
            {
                return settled;
            }
            if (attempt < MaxAttempts)
            {
                await delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), CancellationToken.None);
            }
        }
        return Conclusion(check);
    }

    /// <summary>What one call to <see cref="Verify"/> has learned so far, across its attempts.</summary>
    private sealed class VerificationCheck(
        string archivalGroupPathUnderRoot, bool isUpdate, string? sourceVersion, ImportJobResult changes)
    {
        public string ArchivalGroupPath { get; } = archivalGroupPathUnderRoot;
        public bool IsUpdate { get; } = isUpdate;
        public string? SourceVersion { get; } = sourceVersion;
        public ImportJobResult Changes { get; } = changes;
        public bool EverReadSuccessfully { get; set; }
        public string? LastSeenVersion { get; set; }
        public string? LastDisagreement { get; set; }
    }

    /// <summary>One attempt: the outcome if it settles the question, or null to try again.</summary>
    private async Task<CommitVerificationResult?> Attempt(VerificationCheck check, int attempt)
    {
        try
        {
            return await ReadAndCompare(check, attempt);
        }
        catch (AmazonS3Exception ex) when (!check.IsUpdate && ex.StatusCode == HttpStatusCode.NotFound)
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                logger.LogInformation(ex,
                    "(TX) Commit verification attempt {Attempt}/{MaxAttempts} for {ArchivalGroupPath}: the Archival Group still doesn't exist in S3, and the transaction has already finished, so the create never committed",
                    attempt, MaxAttempts, check.ArchivalGroupPath);
            }
            return new CommitVerificationResult(CommitVerification.ConfirmedNotCommitted);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "(TX) Commit verification attempt {Attempt}/{MaxAttempts} for {ArchivalGroupPath} threw",
                attempt, MaxAttempts, check.ArchivalGroupPath);
            return null;
        }
    }

    private async Task<CommitVerificationResult?> ReadAndCompare(VerificationCheck check, int attempt)
    {
        var versionResult = await fedoraClient.GetArchivalGroupVersion(check.ArchivalGroupPath);
        if (versionResult is not { Success: true, Value: not null })
        {
            logger.LogWarning(
                "(TX) Commit verification attempt {Attempt}/{MaxAttempts} for {ArchivalGroupPath}: {CodeAndMessage}",
                attempt, MaxAttempts, check.ArchivalGroupPath, versionResult.CodeAndMessage());
            return null;
        }

        check.EverReadSuccessfully = true;
        var newVersion = versionResult.Value.OcflVersion;
        check.LastSeenVersion = newVersion;
        if (!HasMoved(check, newVersion))
        {
            return null;
        }

        check.LastDisagreement = await FedoraDisagreementOrReadFailure(check.ArchivalGroupPath, newVersion!, check.Changes);
        if (check.LastDisagreement == null)
        {
            return new CommitVerificationResult(CommitVerification.Confirmed, newVersion);
        }
        logger.LogWarning(
            "(TX) Commit verification attempt {Attempt}/{MaxAttempts} for {ArchivalGroupPath}: S3 shows {Version} but {Disagreement}",
            attempt, MaxAttempts, check.ArchivalGroupPath, newVersion, check.LastDisagreement);
        return null;
    }

    /// <summary>
    /// A new group existing at all, with a version, is committed; an update needs its version to have
    /// moved past the source version.
    /// </summary>
    private static bool HasMoved(VerificationCheck check, string? newVersion) =>
        newVersion.HasText() && (!check.IsUpdate || newVersion != check.SourceVersion);

    /// <summary>The outcome once every attempt has been used without settling the question.</summary>
    private static CommitVerificationResult Conclusion(VerificationCheck check)
    {
        if (check.LastDisagreement != null)
        {
            return new CommitVerificationResult(CommitVerification.FedoraDisagrees, check.LastSeenVersion,
                $"S3 shows version {check.LastSeenVersion} of {check.ArchivalGroupPath}, but {check.LastDisagreement}. {RunbookPointer}");
        }
        return check.EverReadSuccessfully
            ? new CommitVerificationResult(CommitVerification.ConfirmedNotCommitted, check.LastSeenVersion)
            : new CommitVerificationResult(CommitVerification.CouldNotConfirm);
    }

    /// <summary>
    /// <see cref="FedoraDisagreement"/>, with a Fedora read that throws counted as a disagreement too: a
    /// 500 from Fedora, a 502 or 503 from the load balancer, a connection failure, or a body that isn't
    /// JSON. S3 has already shown the new version by now, so the outcome must never fall back to
    /// <see cref="CommitVerification.ConfirmedNotCommitted"/>: an exception escaping to the generic
    /// catch in <see cref="Attempt"/> would leave the disagreement unrecorded, and five such attempts
    /// would report a commit that landed as one that didn't (#501 review).
    /// </summary>
    private async Task<string?> FedoraDisagreementOrReadFailure(string archivalGroupPathUnderRoot, string ocflVersion, ImportJobResult changes)
    {
        try
        {
            return await FedoraDisagreement(archivalGroupPathUnderRoot, ocflVersion, changes);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "(TX) Reading Fedora to compare with S3's {Version} of {ArchivalGroupPath} threw",
                ocflVersion, archivalGroupPathUnderRoot);
            return $"Fedora couldn't be read ({ex.GetType().Name}: {ex.Message})";
        }
    }

    /// <summary>
    /// Null when Fedora agrees with S3's <paramref name="ocflVersion"/>, otherwise what differs. A Fedora
    /// read that fails also counts as a disagreement for this attempt: the caller retries, and only the
    /// last attempt's answer is reported.
    /// </summary>
    private async Task<string?> FedoraDisagreement(string archivalGroupPathUnderRoot, string ocflVersion, ImportJobResult changes)
    {
        if (!TryParseVersionNumber(ocflVersion, out var ocflVersionNumber))
        {
            return $"its version {ocflVersion} can't be compared with Fedora's";
        }

        var fedoraVersions = await fedoraClient.GetFedoraVersionCount(archivalGroupPathUnderRoot);
        if (fedoraVersions.Failure)
        {
            return $"Fedora's versions couldn't be read ({fedoraVersions.CodeAndMessage()})";
        }
        if (fedoraVersions.Value != ocflVersionNumber)
        {
            return $"Fedora lists {fedoraVersions.Value} version(s)";
        }

        return await ChangedResourceDisagreement(changes);
    }

    /// <summary>
    /// Checks one resource the job changed, in this order: one it added (must be there), one it deleted
    /// (must be gone), one it renamed (must carry its new name), one it patched (must have its new
    /// digest). A rename-only or patch-only job therefore gets a resource check too (#501 review).
    ///
    /// One resource is enough: Fedora's index commits in a single database transaction, so either
    /// everything the job did is there or none of it is.
    /// </summary>
    private async Task<string?> ChangedResourceDisagreement(ImportJobResult changes)
    {
        var added = changes.BinariesAdded.Select(b => b.Id)
            .Concat(changes.ContainersAdded.Select(c => c.Id))
            .FirstOrDefault(id => id != null);
        if (added != null)
        {
            return await AddedDisagreement(added.GetPathUnderRoot()!);
        }

        var deleted = changes.BinariesDeleted.Select(b => b.Id)
            .Concat(changes.ContainersDeleted.Select(c => c.Id))
            .FirstOrDefault(id => id != null);
        if (deleted != null)
        {
            return await DeletedDisagreement(deleted.GetPathUnderRoot()!);
        }

        var renamed = changes.BinariesRenamed.Cast<PreservedResource>()
            .Concat(changes.ContainersRenamed)
            .FirstOrDefault(r => r.Id != null);
        if (renamed != null)
        {
            return await RenamedDisagreement(renamed);
        }

        var patched = changes.BinariesPatched.FirstOrDefault(b => b.Id != null);
        return patched == null ? null : await PatchedDisagreement(patched);
    }

    private async Task<string?> AddedDisagreement(string path)
    {
        var type = await fedoraClient.GetResourceType(path);
        return type.Success && type.Value != RepositoryTypes.Tombstone
            ? null
            : $"{path}, which the import added, isn't in Fedora";
    }

    private async Task<string?> DeletedDisagreement(string path)
    {
        var type = await fedoraClient.GetResourceType(path);
        var gone = type.ErrorCode == ErrorCodes.NotFound || (type.Success && type.Value == RepositoryTypes.Tombstone);
        return gone ? null : $"{path}, which the import deleted, is still in Fedora";
    }

    private async Task<string?> RenamedDisagreement(PreservedResource renamed)
    {
        var path = renamed.Id!.GetPathUnderRoot();
        var current = await fedoraClient.GetResourceLightweight(path, null);
        return current is { Success: true, Value: not null } && current.Value.Name == renamed.Name
            ? null
            : $"{path}, which the import renamed to \"{renamed.Name}\", doesn't have that name in Fedora";
    }

    /// <summary>Without a recorded digest, only that the binary is still there.</summary>
    private async Task<string?> PatchedDisagreement(Binary patched)
    {
        var path = patched.Id!.GetPathUnderRoot();
        var current = await fedoraClient.GetResourceLightweight(path, null);
        var hasNewContent = current is { Success: true, Value: Binary binary }
                            && (patched.Digest == null || string.Equals(binary.Digest, patched.Digest, StringComparison.OrdinalIgnoreCase));
        return hasNewContent ? null : $"{path}, which the import replaced, doesn't have its new content in Fedora";
    }

    internal static bool TryParseVersionNumber(string ocflVersion, out int number)
    {
        number = 0;
        return ocflVersion.Length > 1
               && ocflVersion[0] is 'v' or 'V'
               && int.TryParse(ocflVersion.AsSpan(1), out number);
    }
}
