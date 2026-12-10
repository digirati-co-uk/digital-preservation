using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Preservation.API.Data;
using Preservation.API.Data.Entities;
using Preservation.API.Mutation;
using Deposit = DigitalPreservation.Common.Model.PreservationApi.Deposit;

namespace Preservation.API.Features.InfectedFiles.Requests;

/// <summary>
/// Records that the caller means these infected files to be preserved as they are (#551). Each
/// one has to be a file in the deposit that has that detection recorded against it now: nobody can
/// acknowledge in advance, or acknowledge something other than what the scan found. Whether the
/// caller is allowed to is the controller's check, before this is sent.
/// </summary>
public class AcknowledgeInfectedFiles(Deposit deposit, List<InfectedFile> files, ClaimsPrincipal principal)
    : IRequest<Result<List<InfectedFile>>>
{
    public Deposit Deposit { get; } = deposit;
    public List<InfectedFile> Files { get; } = files;
    public ClaimsPrincipal Principal { get; } = principal;
}

public class AcknowledgeInfectedFilesHandler(
    WorkspaceManagerFactory workspaceManagerFactory,
    PreservationContext dbContext,
    ResourceMutator resourceMutator,
    ILogger<AcknowledgeInfectedFilesHandler> logger) : IRequestHandler<AcknowledgeInfectedFiles, Result<List<InfectedFile>>>
{
    public async Task<Result<List<InfectedFile>>> Handle(AcknowledgeInfectedFiles request, CancellationToken cancellationToken)
    {
        if (WhyNotAcceptable(request.Files) is { } notAcceptable)
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.BadRequest, notAcceptable);
        }

        var workspace = await workspaceManagerFactory.CreateAsync(request.Deposit);
        var combinedResult = workspace.GetRootCombinedDirectory();
        if (combinedResult is not { Success: true, Value: not null })
        {
            return Result.FailNotNull<List<InfectedFile>>(combinedResult.ErrorCode!, combinedResult.ErrorMessage);
        }

        var (asRecorded, notAsRecorded) = MatchToRecorded(request.Files, combinedResult.Value.GetInfectedFiles());
        if (notAsRecorded.Count > 0)
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.Unprocessable,
                "Only a file in this deposit with that virus recorded against it can be acknowledged. Not so for: " +
                $"{string.Join(", ", notAsRecorded)}. Get the deposit's import job diff again for the current list.");
        }
        if (WithoutKnownContent(asRecorded) is { } contentUnknown)
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.Unprocessable, contentUnknown);
        }

        return await Record(request.Deposit.Id!.GetSlug()!, asRecorded, request.Principal.GetCallerIdentity(), cancellationToken);
    }

    /// <summary>
    /// Stores an acknowledgement for each file that doesn't have one, and returns all of the
    /// deposit's. One already there is left as it is: the first record stands.
    /// </summary>
    /// <param name="files">As the deposit records them now: it is their digest that is stored.</param>
    internal async Task<Result<List<InfectedFile>>> Record(
        string depositId, List<InfectedFile> files, string callerIdentity, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var existing = await dbContext.InfectedFileAcknowledgements
            .Where(a => a.Deposit == depositId)
            .ToListAsync(cancellationToken);
        var added = new List<InfectedFileAcknowledgement>();
        foreach (var file in files.DistinctBy(Key))
        {
            if (existing.Exists(a => (a.Path, a.VirusFound, a.Digest) == Key(file)))
            {
                continue; // already acknowledged: the first record stands
            }
            added.Add(new InfectedFileAcknowledgement
            {
                Deposit = depositId,
                Path = file.Path,
                VirusFound = Found(file),
                Digest = file.Digest ?? string.Empty,
                AcknowledgedBy = callerIdentity,
                Acknowledged = now
            });
        }

        // One at a time, so that losing a race for one file (someone else acknowledged it between
        // the read above and here) doesn't lose the others. Theirs is then the record that stands.
        foreach (var row in added)
        {
            dbContext.InfectedFileAcknowledgements.Add(row);
            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                // Loudly: this is someone choosing to preserve a file with a virus.
                logger.LogWarning("Infected file {Path} ({VirusFound}) in deposit {DepositId} acknowledged for preservation by {Caller}",
                    row.Path, row.VirusFound, depositId, callerIdentity);
            }
            catch (DbUpdateException e) when (IsAlreadyAcknowledged(e))
            {
                dbContext.Entry(row).State = EntityState.Detached;
            }
        }

        var rows = await dbContext.InfectedFileAcknowledgements
            .AsNoTracking()
            .Where(a => a.Deposit == depositId)
            .OrderBy(a => a.Acknowledged).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        return Result.OkNotNull(rows.Select(row => GetInfectedFileAcknowledgementsHandler.ToModel(row, resourceMutator)).ToList());
    }

    private static bool IsAlreadyAcknowledged(DbUpdateException e) =>
        e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && pg.ConstraintName == PreservationContext.InfectedFileAcknowledgementIndexName;

    /// <summary>Why a posted list can't be read as files to acknowledge, or null when it can.</summary>
    internal static string? WhyNotAcceptable(List<InfectedFile?>? files)
    {
        if (files is not { Count: > 0 })
        {
            return "No files to acknowledge were given.";
        }
        return files.Exists(f => f is null || f.Path.IsNullOrWhiteSpace())
            ? "Every file to acknowledge needs a path."
            : null;
    }

    /// <summary>
    /// Why these files can't be acknowledged yet because their content isn't pinned down, or null
    /// when every one has a single digest. A file has none when the deposit and the METS disagree,
    /// typically because it was replaced after the pipeline ran: it is still infected (either
    /// source is enough), but an acknowledgement then would be of no particular content and would
    /// cover whatever was put at that path next. (Brian's review of #555.)
    /// </summary>
    internal static string? WithoutKnownContent(IEnumerable<InfectedFile> recorded)
    {
        var unknown = recorded.Where(f => !f.Digest.HasText()).Select(f => f.Path).Distinct().ToList();
        return unknown.Count == 0
            ? null
            : $"The content of {string.Join(", ", unknown)} has changed since it was scanned, so it isn't known what would be " +
              "acknowledged. Run the pipeline again, then acknowledge.";
    }

    /// <summary>What an acknowledgement stores and compares for "what was found": trimmed, never null.</summary>
    internal static string Found(InfectedFile file) => file.VirusFound?.Trim() ?? string.Empty;

    /// <summary>What an acknowledgement is of: this path, with this found in it, with this content.</summary>
    private static (string Path, string Found, string Digest) Key(InfectedFile file) =>
        (file.Path, Found(file), file.Digest ?? string.Empty);

    /// <summary>
    /// Whether an acknowledgement, or a file a caller asks to acknowledge, is of this infected file
    /// as the deposit has it now. A caller needn't send the digest, and then acknowledges the
    /// content that is there; one that does send it (the UI does) has to be right, so it can't
    /// acknowledge content it wasn't shown. A stored acknowledgement always has the digest.
    /// </summary>
    private static bool IsOf(InfectedFile candidate, InfectedFile infectedNow, bool digestRequired) =>
        candidate.Path == infectedNow.Path
        && Found(candidate) == Found(infectedNow)
        && (candidate.Digest.HasText() || digestRequired
            ? (candidate.Digest ?? string.Empty) == (infectedNow.Digest ?? string.Empty)
            : true);

    /// <summary>
    /// Splits what a caller asked to acknowledge into the deposit's own records of those files
    /// (with their digests), and the ones that aren't infected in the deposit now as described.
    /// </summary>
    internal static (List<InfectedFile> AsRecorded, List<InfectedFile> NotAsRecorded) MatchToRecorded(
        IEnumerable<InfectedFile> asked, IReadOnlyCollection<InfectedFile> infectedNow)
    {
        var asRecorded = new List<InfectedFile>();
        var notAsRecorded = new List<InfectedFile>();
        foreach (var file in asked)
        {
            var recorded = infectedNow.FirstOrDefault(now => IsOf(file, now, digestRequired: false));
            if (recorded is null)
            {
                notAsRecorded.Add(file);
            }
            else
            {
                asRecorded.Add(recorded);
            }
        }
        return (asRecorded, notAsRecorded);
    }

    /// <summary>
    /// Marks each infected file that has been acknowledged, with who and when, and returns the ones
    /// that haven't been.
    /// </summary>
    internal static List<InfectedFile> MarkAcknowledged(IEnumerable<InfectedFile> infected, IReadOnlyCollection<InfectedFile> acknowledgements)
    {
        var unacknowledged = new List<InfectedFile>();
        foreach (var file in infected)
        {
            var acknowledgement = acknowledgements.FirstOrDefault(a => IsOf(a, file, digestRequired: true));
            file.AcknowledgedBy = acknowledgement?.AcknowledgedBy;
            file.Acknowledged = acknowledgement?.Acknowledged;
            if (acknowledgement == null)
            {
                unacknowledged.Add(file);
            }
        }
        return unacknowledged;
    }
}
