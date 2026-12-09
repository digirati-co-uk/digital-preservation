using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Core.Web;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Preservation.API.Features.Deposits.Requests;
using Preservation.API.Features.InfectedFiles.Requests;

namespace Preservation.API.Features.InfectedFiles;

/// <summary>
/// The decisions to preserve a deposit's infected files as they are (#551). They live here, on the
/// deposit, and not on the import job, which stays a description of what changes in the repository.
/// </summary>
[Route("deposits/{depositId}/infectedfiles/acknowledgements")]
[ApiController]
public class InfectedFilesController(
    IMediator mediator,
    IConfiguration configuration,
    ILogger<InfectedFilesController> logger) : ControllerBase
{
    [HttpGet(Name = "GetInfectedFileAcknowledgements")]
    [ProducesResponseType<List<InfectedFile>>(200, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    public async Task<IActionResult> Get([FromRoute] string depositId, CancellationToken cancellationToken)
    {
        var depositResult = await mediator.Send(new GetDeposit(depositId), cancellationToken);
        if (depositResult.Failure)
        {
            return this.StatusResponseFromResult(depositResult);
        }
        return this.StatusResponseFromResult(
            await mediator.Send(new GetInfectedFileAcknowledgements(depositId), cancellationToken));
    }

    /// <summary>
    /// Acknowledge infected files: the body is a list of them, each with the <c>path</c> and
    /// <c>virusFound</c> the diff or the pipeline job gave, and its <c>digest</c> if the caller
    /// wants to be held to the content it saw. A person may. A machine caller may only
    /// if its KnownClients entry has AllowInfectedFiles, which is off unless set.
    /// </summary>
    [HttpPost(Name = "AcknowledgeInfectedFiles")]
    [ProducesResponseType<List<InfectedFile>>(200, "application/json")]
    [ProducesResponseType<ProblemDetails>(400, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    [ProducesResponseType<ProblemDetails>(403, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(409, "application/json")]
    [ProducesResponseType<ProblemDetails>(422, "application/json")]
    public async Task<IActionResult> Post(
        [FromRoute] string depositId, [FromBody] List<InfectedFile> files, CancellationToken cancellationToken)
    {
        var mayAcknowledge = configuration.GetValue<bool>("FeatureFlags:DisableAuth")
            || CallerResolver.MayPreserveInfectedFiles(User, HttpContext.RequestServices?.GetService<IClientDirectory>());
        if (!mayAcknowledge)
        {
            logger.LogWarning("Caller {Caller} tried to acknowledge infected files in deposit {DepositId} and isn't allowed to",
                User.GetCallerIdentity(), depositId);
            return new ObjectResult(new ProblemDetails
            {
                Status = 403,
                Title = "Forbidden",
                Detail = "This caller isn't allowed to acknowledge infected files for preservation."
            }) { StatusCode = 403 };
        }

        var depositResult = await mediator.Send(new GetDeposit(depositId), cancellationToken);
        if (depositResult.Failure)
        {
            return this.StatusResponseFromResult(depositResult);
        }
        // The same rule as running the import job: not on a deposit somebody else has locked.
        // Otherwise one person could acknowledge on another's deposit, who would then never be asked.
        if (depositResult.Value!.GetOtherLockOwner(User.GetCallerIdentity()) is { } otherLockOwner)
        {
            return this.ProblemFor(ErrorCodes.Conflict, "Deposit is locked by another user: " + otherLockOwner);
        }
        return this.StatusResponseFromResult(
            await mediator.Send(new AcknowledgeInfectedFiles(depositResult.Value!, files, User), cancellationToken));
    }
}
