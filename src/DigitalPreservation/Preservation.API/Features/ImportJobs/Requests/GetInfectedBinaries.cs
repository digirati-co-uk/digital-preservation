using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using MediatR;

namespace Preservation.API.Features.ImportJobs.Requests;

/// <summary>
/// For an import job a caller posted in full, and not as a reference to the diff: which of the
/// binaries it would add or patch have a virus recorded against their file in the deposit (#551).
/// The job's own <c>infected</c> list came from the caller, so it isn't used.
/// </summary>
public class GetInfectedBinaries(Deposit deposit, ImportJob importJob) : IRequest<Result<List<InfectedFile>>>
{
    public Deposit Deposit { get; } = deposit;
    public ImportJob ImportJob { get; } = importJob;
}

public class GetInfectedBinariesHandler(WorkspaceManagerFactory workspaceManagerFactory)
    : IRequestHandler<GetInfectedBinaries, Result<List<InfectedFile>>>
{
    public async Task<Result<List<InfectedFile>>> Handle(GetInfectedBinaries request, CancellationToken cancellationToken)
    {
        var binaries = request.ImportJob.BinariesToAdd.Concat(request.ImportJob.BinariesToPatch).ToList();
        if (binaries.Count == 0)
        {
            return Result.OkNotNull(new List<InfectedFile>());
        }

        // Not refreshed from S3, unlike the diff. A virus is only ever recorded by a pipeline run or
        // by the deposit's METS, and both are in the stored view of the deposit, so a second walk
        // of the bucket for every posted job would find nothing more.
        var workspace = await workspaceManagerFactory.CreateAsync(request.Deposit);
        var combinedResult = workspace.GetRootCombinedDirectory();
        if (combinedResult is not { Success: true, Value: not null })
        {
            return Result.FailNotNull<List<InfectedFile>>(combinedResult.ErrorCode!, combinedResult.ErrorMessage);
        }

        return Result.OkNotNull(InfectedAmong(binaries, combinedResult.Value, request.Deposit.ArchivalGroup!));
    }

    internal static List<InfectedFile> InfectedAmong(IEnumerable<Binary> binaries, CombinedDirectory combined, Uri archivalGroup)
    {
        var infected = new List<InfectedFile>();
        foreach (var binary in binaries)
        {
            var relativeLocalPath = binary.Id?.LocalPath.GetPathBelow(archivalGroup.LocalPath)?.UnEscapePathElementsNoHashes();
            if (relativeLocalPath is null)
            {
                continue; // not in this Archival Group: JobDoesNotBelongToDeposit refuses the job
            }
            if (combined.FindFile(relativeLocalPath)?.GetVirusMetadata() is { HasVirus: true } virus)
            {
                infected.Add(new InfectedFile { Id = binary.Id, Path = relativeLocalPath, VirusFound = virus.VirusFound?.Trim() });
            }
        }
        return infected;
    }
}
