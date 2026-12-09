using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Preservation.API.Data;
using Preservation.API.Data.Entities;
using Deposit = DigitalPreservation.Common.Model.PreservationApi.Deposit;
using Preservation.API.Mutation;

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
        if (request.Files.Count == 0)
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.BadRequest, "No files to acknowledge were given.");
        }
        if (request.Files.Any(f => f.Path.IsNullOrWhiteSpace()))
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.BadRequest, "Every file to acknowledge needs a path.");
        }

        var workspace = await workspaceManagerFactory.CreateAsync(request.Deposit);
        var combinedResult = workspace.GetRootCombinedDirectory();
        if (combinedResult is not { Success: true, Value: not null })
        {
            return Result.FailNotNull<List<InfectedFile>>(combinedResult.ErrorCode!, combinedResult.ErrorMessage);
        }

        var notAsRecorded = NotAsRecorded(request.Files, combinedResult.Value.GetInfectedFiles());
        if (notAsRecorded.Count > 0)
        {
            return Result.FailNotNull<List<InfectedFile>>(ErrorCodes.Unprocessable,
                "Only a file in this deposit with that virus recorded against it can be acknowledged. Not so for: " +
                $"{string.Join(", ", notAsRecorded)}. Get the deposit's import job diff again for the current list.");
        }

        return await Record(request.Deposit.Id!.GetSlug()!, request.Files, request.Principal.GetCallerIdentity(), cancellationToken);
    }

    /// <summary>
    /// Stores an acknowledgement for each file that doesn't have one, and returns all of the
    /// deposit's. One already there is left as it is: the first record stands.
    /// </summary>
    internal async Task<Result<List<InfectedFile>>> Record(
        string depositId, List<InfectedFile> files, string callerIdentity, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        var existing = await dbContext.InfectedFileAcknowledgements
            .Where(a => a.Deposit == depositId)
            .ToListAsync(cancellationToken);
        foreach (var file in files.DistinctBy(f => (f.Path, Found(f))))
        {
            if (existing.Exists(a => a.Path == file.Path && a.VirusFound == Found(file)))
            {
                continue; // already acknowledged: the first record stands
            }
            dbContext.InfectedFileAcknowledgements.Add(new InfectedFileAcknowledgement
            {
                Deposit = depositId,
                Path = file.Path,
                VirusFound = Found(file),
                AcknowledgedBy = callerIdentity,
                Acknowledged = now
            });
            // Loudly: this is someone choosing to preserve a file with a virus.
            logger.LogWarning("Infected file {Path} ({VirusFound}) in deposit {DepositId} acknowledged for preservation by {Caller}",
                file.Path, Found(file), depositId, callerIdentity);
        }
        await dbContext.SaveChangesAsync(cancellationToken);

        var rows = await dbContext.InfectedFileAcknowledgements
            .Where(a => a.Deposit == depositId)
            .OrderBy(a => a.Acknowledged).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        return Result.OkNotNull(rows.Select(row => GetInfectedFileAcknowledgementsHandler.ToModel(row, resourceMutator)).ToList());
    }

    /// <summary>What an acknowledgement stores and compares for "what was found": trimmed, never null.</summary>
    internal static string Found(InfectedFile file) => file.VirusFound?.Trim() ?? string.Empty;

    /// <summary>The files asked for that aren't infected in the deposit now, with that detection.</summary>
    internal static List<InfectedFile> NotAsRecorded(IEnumerable<InfectedFile> asked, IReadOnlyCollection<InfectedFile> infectedNow) =>
        asked.Where(file => !infectedNow.Any(now => now.Path == file.Path && Found(now) == Found(file))).ToList();

    /// <summary>
    /// Marks each infected file that has been acknowledged, with who and when, and returns the ones
    /// that haven't been.
    /// </summary>
    internal static List<InfectedFile> MarkAcknowledged(IEnumerable<InfectedFile> infected, IReadOnlyCollection<InfectedFile> acknowledgements)
    {
        var unacknowledged = new List<InfectedFile>();
        foreach (var file in infected)
        {
            var acknowledgement = acknowledgements.FirstOrDefault(a => a.Path == file.Path && Found(a) == Found(file));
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
