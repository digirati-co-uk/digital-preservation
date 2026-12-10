using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using MediatR;
using Preservation.Client;

namespace DigitalPreservation.UI.Features.Preservation.Requests;

/// <summary>
/// The person ticked the box to preserve these files, which the diff listed as having a virus
/// (#551). Recorded against the deposit, with who they are; the API refuses an import job that
/// includes an infected file nobody has acknowledged.
/// </summary>
public class AcknowledgeInfectedFiles(string depositId, List<InfectedFile> files) : IRequest<Result<List<InfectedFile>>>
{
    public string DepositId { get; } = depositId;
    public List<InfectedFile> Files { get; } = files;
}

public class AcknowledgeInfectedFilesHandler(IPreservationApiClient preservationApiClient)
    : IRequestHandler<AcknowledgeInfectedFiles, Result<List<InfectedFile>>>
{
    public Task<Result<List<InfectedFile>>> Handle(AcknowledgeInfectedFiles request, CancellationToken cancellationToken) =>
        preservationApiClient.AcknowledgeInfectedFiles(request.DepositId, request.Files, cancellationToken);
}
