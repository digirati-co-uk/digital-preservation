using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Preservation.API.Data;
using Preservation.API.Data.Entities;
using Preservation.API.Mutation;

namespace Preservation.API.Features.InfectedFiles.Requests;

/// <summary>
/// The infected files that have been acknowledged for a deposit (#551): each with its path, what
/// was found, who acknowledged it and when. Oldest first.
/// </summary>
public class GetInfectedFileAcknowledgements(string depositId) : IRequest<Result<List<InfectedFile>>>
{
    public string DepositId { get; } = depositId;
}

public class GetInfectedFileAcknowledgementsHandler(
    PreservationContext dbContext,
    ResourceMutator resourceMutator) : IRequestHandler<GetInfectedFileAcknowledgements, Result<List<InfectedFile>>>
{
    public async Task<Result<List<InfectedFile>>> Handle(GetInfectedFileAcknowledgements request, CancellationToken cancellationToken)
    {
        var rows = await dbContext.InfectedFileAcknowledgements
            .Where(a => a.Deposit == request.DepositId)
            .OrderBy(a => a.Acknowledged).ThenBy(a => a.Id)
            .ToListAsync(cancellationToken);
        return Result.OkNotNull(rows.Select(row => ToModel(row, resourceMutator)).ToList());
    }

    internal static InfectedFile ToModel(InfectedFileAcknowledgement row, ResourceMutator resourceMutator) => new()
    {
        Path = row.Path,
        VirusFound = row.VirusFound.Length > 0 ? row.VirusFound : null,
        Digest = row.Digest.Length > 0 ? row.Digest : null,
        AcknowledgedBy = resourceMutator.GetAgentUri(row.AcknowledgedBy),
        Acknowledged = row.Acknowledged
    };
}
