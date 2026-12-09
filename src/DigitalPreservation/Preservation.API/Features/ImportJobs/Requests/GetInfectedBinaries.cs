using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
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

        return Result.OkNotNull(InfectedAmong(binaries, combinedResult.Value, request.Deposit.Files!));
    }

    /// <summary>
    /// The binaries whose <b>origin</b> is an infected file in the deposit. By origin and not by
    /// id, because the origin is where the Storage API copies the bytes from: a posted job can
    /// give a binary any id in the Archival Group, so the id says nothing about what the bytes are.
    /// </summary>
    internal static List<InfectedFile> InfectedAmong(IEnumerable<Binary> binaries, CombinedDirectory combined, Uri depositFiles)
    {
        var infected = new List<InfectedFile>();
        foreach (var binary in binaries)
        {
            // LocalPath is the key, unescaped, which is also how the Storage API reads an origin.
            // A BagIt deposit keeps its files under data/, which the combined tree leaves out.
            var pathInDeposit = FolderNames.RemovePathPrefix(binary.Origin?.LocalPath.GetPathBelow(depositFiles.LocalPath));
            if (pathInDeposit is null)
            {
                continue; // not in this deposit: JobDoesNotBelongToDeposit refuses the job
            }
            if (combined.FindFile(pathInDeposit)?.AsInfectedFile(binary.Id) is { } infectedFile)
            {
                infected.Add(infectedFile);
            }
        }
        return infected;
    }
}
