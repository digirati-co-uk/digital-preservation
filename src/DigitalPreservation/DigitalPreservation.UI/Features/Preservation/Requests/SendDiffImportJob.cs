using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using MediatR;
using Preservation.Client;

namespace DigitalPreservation.UI.Features.Preservation.Requests;

public class SendDiffImportJob(string depositId, bool suppressActivityStreamEvent = false, bool acknowledgeInfected = false)
    : IRequest<Result<ImportJobResult>>
{
    public string DepositId { get; } = depositId;

    /// <summary>
    /// Keep the version this creates out of the published Activity Stream. Offered in the UI only
    /// for the METS ID migration, which changes how an object is recorded rather than what it holds.
    /// </summary>
    public bool SuppressActivityStreamEvent { get; } = suppressActivityStreamEvent;

    /// <summary>
    /// The person ticked the box to preserve the files the diff listed as having a virus (#551).
    /// The API refuses the job without it.
    /// </summary>
    public bool AcknowledgeInfected { get; } = acknowledgeInfected;
}

public class SendDiffImportJobHandler(IPreservationApiClient preservationApiClient) : IRequestHandler<SendDiffImportJob, Result<ImportJobResult>>
{
    public Task<Result<ImportJobResult>> Handle(SendDiffImportJob request, CancellationToken cancellationToken)
    {
        return preservationApiClient.SendDiffImportJob(
            request.DepositId, request.SuppressActivityStreamEvent, request.AcknowledgeInfected, cancellationToken);
    }
}
