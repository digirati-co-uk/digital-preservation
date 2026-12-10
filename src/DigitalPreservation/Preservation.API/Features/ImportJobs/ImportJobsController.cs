using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.LogHelpers;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Core.Web;
using DigitalPreservation.Mets;
using DigitalPreservation.Utils;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Preservation.API.Features.Deposits.Requests;
using Preservation.API.Features.ImportJobs.Requests;
using Preservation.API.Features.InfectedFiles.Requests;
using Preservation.API.Mutation;

namespace Preservation.API.Features.ImportJobs;


[Route("deposits/{depositId}/[controller]")]
[ApiController]
public class ImportJobsController(
    ILogger<ImportJobsController> logger,
    IMediator mediator,
    ResourceMutator resourceMutator,
    IConfiguration configuration) : ControllerBase
{
    [HttpGet("diff", Name = "GetDiffImportJob")]
    [ProducesResponseType<ImportJob>(200, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    public async Task<IActionResult> GetDiffImportJob([FromRoute] string depositId)
    {
        var depositResult = await mediator.Send(new GetDeposit(depositId));
        if (depositResult.Failure)
        {
            return this.StatusResponseFromResult(depositResult);
        }
        var validationResult = await ValidateDeposit(depositResult.Value!, 0);
        if (validationResult != null) return this.StatusResponseFromResult(validationResult);
        
        var result = await mediator.Send(new GetDiffImportJob(depositResult.Value!, User));
        if (result is { Success: true, Value: not null })
        {
            result.Value.OriginalId = GetDiffUri(depositId);
            // Who has acknowledged each infected file, so the diff shows what would still stop it.
            var marked = await MarkAcknowledged(result.Value, depositId, HttpContext.RequestAborted);
            if (marked.Failure)
            {
                return this.StatusResponseFromResult(marked);
            }
            logger.LogInformation("Controller returning import job: {ImportJobSummary}", result.Value.LogSummary());
        }
        else
        {
            logger.LogError("Failed to get diff import job: {ErrorDetail}", result.CodeAndMessage());
        }
        return this.StatusResponseFromResult(result);
    }

    private Uri? GetDiffUri(string depositId)
    {
        Uri? diffUri = null;
        // Set the originally requested diff URL
        var presUri = resourceMutator.PreservationUri;
        var hostWithPort = presUri.Host;
        if (presUri.Port != 80 && presUri.Port != 443)
        {
            hostWithPort = presUri.Host + ":" + presUri.Port;
        }
        var diffRoute = Url.RouteUrl("GetDiffImportJob", 
            new { depositId }, presUri.Scheme, hostWithPort);
        if (diffRoute.HasText())
        {
            diffUri = new Uri(diffRoute.ToLowerInvariant());
        }

        return diffUri;
    }

    [HttpPost(Name = "ExecuteImportJob")]
    [ProducesResponseType<ImportJobResult>(201, "application/json")]
    [ProducesResponseType<ProblemDetails>(400, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    [ProducesResponseType<ProblemDetails>(409, "application/json")]
    public async Task<IActionResult> ExecuteImportJob([FromRoute] string depositId, [FromBody] ImportJob importJob,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("Import Jobs Controller: Executing Import Job {ImportJobSummary}", importJob.LogSummary());

        if (importJob.SuppressActivityStreamEvent
            && !configuration.GetValue<bool>("FeatureFlags:EnableMetsIdNormalisation"))
        {
            // Suppression keeps a preserved version out of the published Activity Stream, which
            // means IIIF and every other consumer is never told to rebuild. That is right for a
            // METS ID migration and wrong for almost anything else, so the flag is only honoured
            // while the migration machinery it belongs to is switched on - and a caller asking for
            // it anywhere else is refused loudly rather than silently published, which is also
            // what protects a newer client against an older API that has never heard of the flag.
            var message = "suppressActivityStreamEvent requires FeatureFlags:EnableMetsIdNormalisation "
                          + "on this API. It exists for maintenance that changes how an object is "
                          + "recorded rather than what it holds; ordinary changes must be announced.";
            logger.LogWarning("{Message} (deposit {DepositId})", message, depositId);
            return this.ProblemFor(ErrorCodes.BadRequest, message);
        }
        var depositResult = await mediator.Send(new GetDeposit(depositId), cancellationToken);
        if (depositResult.Failure)
        {
            logger.LogError("Unable to fetch deposit {DepositId}", depositId);
            return this.StatusResponseFromResult(depositResult);
        }

        var deposit = depositResult.Value!;
        var validationResult = await ValidateDeposit(deposit, 0);
        if (validationResult != null) return this.StatusResponseFromResult(validationResult);
        
        var isDiffReference = IsPostedDiffReference(importJob, Request.Path);
        if (isDiffReference)
        {
            logger.LogInformation("Submitted import job is a diff reference, creating job...");
            // The posted body is about to be replaced by a freshly generated diff, so anything the
            // caller asked for that the generator does not know about has to be carried across.
            var suppressActivityStreamEvent = importJob.SuppressActivityStreamEvent;
            var diffImportJobResult = await mediator.Send(new GetDiffImportJob(deposit, User), cancellationToken);
            if (diffImportJobResult is { Success: true, Value: not null })
            {
                importJob = diffImportJobResult.Value;
                importJob.OriginalId = GetDiffUri(depositId);
                importJob.SuppressActivityStreamEvent = suppressActivityStreamEvent;
            }
            else
            {
                logger.LogError("Unable to fetch diff import job for deposit {ErrorDetail}", diffImportJobResult.CodeAndMessage());
                return this.StatusResponseFromResult(diffImportJobResult);
            }
        }

        if (InvalidSlugRefusal(importJob) is { } invalidSlugRefusal)
        {
            // Judges the job that would actually run, so it comes after the diff-reference
            // expansion and before SuppressedButNotMetsOnly.
            return invalidSlugRefusal;
        }

        if (SuppressedButNotMetsOnly(importJob, deposit.ArchivalGroup!) is { } refusal)
        {
            // The feature flag says WHEN suppression may be used; this says WHAT FOR. Until now
            // that rule lived only in the migration tool's client-side gate, which left a window
            // between generating a diff and executing it - and left the UI checkbox trusting the
            // operator to tick it only on the right kind of job. It runs here, after the deposit
            // is known, for two reasons: a diff reference's content only exists once the diff has
            // been generated (which also closes the window between a caller looking at a
            // METS-only diff and the deposit changing underneath them before they post it), and
            // the scaffold-folder allowance is judged against the deposit's own Archival Group,
            // never the one a caller-supplied job claims. The deliberate cost: a posted job that
            // was always going to be refused now pays for the deposit fetch and validation first.
            return refusal;
        }

        if (JobDoesNotBelongToDeposit(importJob, depositId, deposit) is { } mismatch)
        {
            return mismatch;
        }

        if (await RefusalForInfectedFiles(importJob, deposit, depositId, isDiffReference, cancellationToken) is { } infectedRefusal)
        {
            return infectedRefusal;
        }

        var executeImportJobResult = await mediator.Send(new ExecuteImportJob(importJob, User), cancellationToken);
        return this.StatusResponseFromResult(executeImportJobResult, 201, executeImportJobResult.Value?.Id);
    }
    
    [HttpGet("results", Name = "GetImportJobResults")]
    [ProducesResponseType<List<ImportJobResult>>(200, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    public async Task<IActionResult> GetImportJobResults([FromRoute] string depositId)
    {
        var result = await mediator.Send(new GetImportJobResultsForDeposit(depositId));
        return this.StatusResponseFromResult(result);
    }


    /// <summary>
    /// Get the status of an existing ImportJobResult - the result of executing an ImportJob
    /// </summary>
    /// <param name="depositId">Deposit depositId import job is for</param>
    /// <param name="importJobId">Unique import job identifier</param>
    /// <param name="cancellationToken"></param>
    /// <returns>Status of ImportJobResult</returns>
    [HttpGet("results/{importJobId}", Name = "GetImportJobResult")]
    [ProducesResponseType<ImportJobResult>(200, "application/json")]
    [ProducesResponseType<ProblemDetails>(404, "application/json")]
    [ProducesResponseType<ProblemDetails>(401, "application/json")]
    public async Task<IActionResult> GetImportJobResult([FromRoute] string depositId, [FromRoute] string importJobId,
        CancellationToken cancellationToken)
    {
        var importJobResultResult = await mediator.Send(new GetImportJobResult(depositId, importJobId), cancellationToken);
        return this.StatusResponseFromResult(importJobResultResult);
    }
    
    
    private async Task<Result?> ValidateDeposit(Deposit existingDeposit, int maxCompleted)
    {
        logger.LogInformation("Validating deposit {DepositId} with maxCompleted {MaxCompleted}", existingDeposit.Id, maxCompleted);
        if (existingDeposit.Status == DepositStates.Exporting)
        {
            logger.LogWarning("Invalid: Deposit is being exported - {DepositId}", existingDeposit.Id);
            return Result.Fail(ErrorCodes.BadRequest, "Deposit is being exported");
        }
        if (existingDeposit.ArchivalGroup == null)
        {
            logger.LogWarning("Invalid: Deposit has no Archival Group - {DepositId}", existingDeposit.Id);
            return Result.Fail(ErrorCodes.BadRequest, "Deposit requires Archival Group");
        }

        var existingImportJobResultsResult = await mediator.Send(new GetImportJobResultsForDeposit(existingDeposit.Id!.GetSlug()!));
        if (existingImportJobResultsResult.Failure || existingImportJobResultsResult.Value == null)
        {
            logger.LogError("Cannot check for existing import job results - {DepositId} - {ErrorDetail}", existingDeposit.Id, existingImportJobResultsResult.CodeAndMessage());
            return Result.Fail(ErrorCodes.UnknownError, "Could not look for existing import jobs");
        }
        var notErrors = existingImportJobResultsResult.Value.Count(ijr => ijr.Status != ImportJobStates.CompletedWithErrors);
        if (notErrors > maxCompleted)
        {
            logger.LogWarning("Invalid: there are {NotErrors} existing non-error import jobs for {DepositId}", notErrors, existingDeposit.Id);
            return Result.Fail(ErrorCodes.Conflict, "There are existing import jobs for this deposit");
        }
        logger.LogInformation("Deposit {DepositId} is considered valid", existingDeposit.Id);
        return null;
    }
    
    /// <summary>
    /// The refusal to return when a job's ContainersToAdd or BinariesToAdd contains an invalid
    /// slug (issue #298); null when the job is fine. Previously this was only checked client-side,
    /// by the diff page, which hides Execute for it - a caller posting a job directly was sent to
    /// Fedora unchecked. Runs after the diff-reference expansion, so a diff reference is judged on
    /// the job that would actually run.
    /// </summary>
    private ActionResult? InvalidSlugRefusal(ImportJob importJob)
    {
        var (_, message) = importJob.ItemsWithInvalidSlugs();
        if (message is null)
        {
            return null;
        }
        logger.LogWarning("{Message} ({ImportJobSummary})", message, importJob.LogSummary());
        return this.ProblemFor(ErrorCodes.BadRequest, message);
    }

    /// <summary>
    /// The refusal to return when a job asks for Activity Stream suppression but is not the one
    /// kind of job suppression exists for; null when the job is fine.
    /// </summary>
    /// <remarks>
    /// Suppression means "this version changes how the object is recorded, not what it holds" -
    /// a METS ID migration, and nothing else. So a suppressed job must be exactly one binary
    /// patch, of a METS file, with nothing added, deleted or renamed. This is the migration
    /// tool's own client-side gate, enforced where it can no longer be raced or forgotten: a
    /// suppressed content change would preserve a real new version that IIIF is never told to
    /// rebuild from.
    /// <para>
    /// One allowance: the platform's own empty scaffold folders, <c>metadata</c> and
    /// <c>metadata/ad-hoc</c>. Creating a deposit against an Archival Group preserved before
    /// LPII-9 writes those folders into its METS (CreateDepositBase / GetDepositBase), so the
    /// migration's diff for such a group is the METS patch plus those containers - it cannot be
    /// a pure METS patch, and refusing it would leave every pre-LPII-9 group unmigrated. They
    /// hold nothing, no consumer derives anything from them, and they would be added on the
    /// group's next preservation anyway: that is bookkeeping about how the object is recorded,
    /// not a change to what it holds. Nothing else in ContainersToAdd is tolerated, and the
    /// folders are judged relative to <paramref name="archivalGroup"/> - the deposit's, which
    /// the platform knows - not to whatever Archival Group a caller-supplied job claims.
    /// </para>
    /// </remarks>
    private ActionResult? SuppressedButNotMetsOnly(ImportJob importJob, Uri archivalGroup)
    {
        if (!importJob.SuppressActivityStreamEvent)
        {
            return null;
        }

        string? problem = null;
        if (importJob.BinariesToAdd.Count > 0 || importJob.BinariesToDelete.Count > 0
            || importJob.BinariesToRename.Count > 0
            || importJob.ContainersToDelete.Count > 0 || importJob.ContainersToRename.Count > 0)
        {
            problem = "it adds, deletes or renames content";
        }
        else if (importJob.ContainersToAdd.Exists(c => !IsPlatformScaffoldFolder(archivalGroup, c)))
        {
            problem = "it adds content";
        }
        else if (importJob.BinariesToPatch.Count != 1)
        {
            problem = $"it patches {importJob.BinariesToPatch.Count} binaries rather than exactly one";
        }
        else if (importJob.BinariesToPatch[0].Id?.GetSlug() is not { } slug
                 || !MetsUtils.IsMetsFile(slug))
        {
            problem = $"the binary it patches ({importJob.BinariesToPatch[0].Id}) is not a METS file";
        }

        if (problem is null)
        {
            return null;
        }
        var message = "suppressActivityStreamEvent is only for changes to how an object is "
                      + "recorded - a single METS patch, plus at most the platform's own empty "
                      + $"metadata folders - but {problem}. "
                      + "Content changes must be announced in the Activity Stream.";
        logger.LogWarning("{Message} ({ImportJobSummary})", message, importJob.LogSummary());
        return this.ProblemFor(ErrorCodes.BadRequest, message);
    }

    /// <summary>
    /// Whether a container to add is one of the platform's own scaffold folders (metadata,
    /// metadata/ad-hoc), judged by its path relative to <paramref name="archivalGroup"/>.
    /// </summary>
    /// <remarks>
    /// Deliberately literal: same scheme and host as the Archival Group, and the still-escaped
    /// path below it must be exactly one of the two names. No unescaping (so a single segment
    /// named <c>metadata%2Fad-hoc</c> is not two), and no BagIt <c>data/</c> stripping - the
    /// repository never carries that prefix, WorkspaceManager makes the data folder the apparent
    /// root - so this matches the migration tool's own gate exactly.
    /// </remarks>
    private static bool IsPlatformScaffoldFolder(Uri archivalGroup, Container container)
    {
        if (container.Id is null
            || Uri.Compare(archivalGroup, container.Id, UriComponents.SchemeAndServer,
                UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) != 0)
        {
            return false;
        }
        return container.Id.AbsolutePath.GetPathBelow(archivalGroup.AbsolutePath)
            is FolderNames.Metadata or FolderNames.MetadataAdHoc;
    }

    /// <summary>
    /// Compared by repository path rather than by URI, so that a job which names the group on the
    /// Storage API host is not refused for a difference that is not one.
    /// </summary>
    /// <remarks>
    /// The path is compared exactly as escaped, like <see cref="IsPlatformScaffoldFolder"/>, because
    /// that is the form the Storage API resolves in Fedora (<c>GetPathUnderRoot()</c> with no
    /// decoding, in ExecuteImportJob and QueueImportJob). <c>%</c> is a legal slug character, so
    /// a one-segment group <c>foo%2Fbar</c> and a two-segment <c>foo/bar</c> are different objects;
    /// decoding before comparing would let a job for one through against a deposit for the other.
    /// </remarks>
    private static bool SameArchivalGroup(Uri jobArchivalGroup, Uri? depositArchivalGroup) =>
        depositArchivalGroup is not null &&
        string.Equals(
            jobArchivalGroup.GetPathUnderRoot()?.TrimEnd('/'),
            depositArchivalGroup.GetPathUnderRoot()?.TrimEnd('/'),
            StringComparison.Ordinal);

    /// <summary>
    /// Whether a resource id lies strictly below the Archival Group - compared by repository path, as
    /// <see cref="SameArchivalGroup"/> does, so the host does not matter. Strictly below: a job may not
    /// name the group itself as a binary or container, which is what a file uploaded under the name
    /// ".." would otherwise produce.
    /// </summary>
    private static bool IsWithinArchivalGroup(Uri resourceId, Uri archivalGroup) =>
        resourceId.GetPathUnderRoot() is { } resourcePath
        && archivalGroup.GetPathUnderRoot() is { } groupPath
        && resourcePath.IsStrictlyBelow(groupPath);

    /// <summary>
    /// Works out which files the job would preserve have a virus, and refuses the job while any of
    /// them hasn't been acknowledged on the deposit (#551). Null when the job can run.
    /// </summary>
    private async Task<IActionResult?> RefusalForInfectedFiles(
        ImportJob importJob, Deposit deposit, string depositId, bool isDiffReference, CancellationToken cancellationToken)
    {
        if (!isDiffReference)
        {
            // A job posted in full: its infected list is the caller's, so work it out from the
            // deposit. Last of the checks, because it reads the deposit's files, and only now is
            // the job known to belong to this deposit.
            var infectedResult = await mediator.Send(new GetInfectedBinaries(deposit, importJob), cancellationToken);
            if (infectedResult.Failure)
            {
                return this.StatusResponseFromResult(infectedResult);
            }
            importJob.Infected = infectedResult.Value is { Count: > 0 } ? infectedResult.Value : null;
        }
        if (importJob.Infected is not { Count: > 0 })
        {
            return null;
        }

        var unacknowledgedResult = await MarkAcknowledged(importJob, depositId, cancellationToken);
        if (unacknowledgedResult.Failure)
        {
            return this.StatusResponseFromResult(unacknowledgedResult);
        }
        if (InfectedRefusal(importJob.Infected, unacknowledgedResult.Value!) is { } refusal)
        {
            logger.LogWarning("{Message} (deposit {DepositId}, caller {Caller})",
                refusal, depositId, User.GetCallerIdentity());
            return this.ProblemFor(ErrorCodes.Unprocessable, refusal);
        }
        // Loudly: files with a virus are about to be preserved. Who decided that is on each one.
        logger.LogWarning(
            "Import job for {ArchivalGroup} from deposit {DepositId}, sent by {Caller}, will preserve {Count} file(s) with a virus: {Files}",
            importJob.ArchivalGroup, depositId, User.GetCallerIdentity(), importJob.Infected.Count,
            string.Join(", ", importJob.Infected.Select(f => $"{f}, acknowledged by {f.AcknowledgedBy}")));
        return null;
    }

    /// <summary>
    /// Sets who acknowledged each of the job's infected files, from the deposit's acknowledgements,
    /// and gives back the ones nobody has.
    /// </summary>
    private async Task<Result<List<InfectedFile>>> MarkAcknowledged(ImportJob importJob, string depositId, CancellationToken cancellationToken)
    {
        if (importJob.Infected is not { Count: > 0 })
        {
            return Result.OkNotNull(new List<InfectedFile>());
        }
        var acknowledgements = await mediator.Send(new GetInfectedFileAcknowledgements(depositId), cancellationToken);
        if (acknowledgements.Failure)
        {
            return acknowledgements;
        }
        return Result.OkNotNull(AcknowledgeInfectedFilesHandler.MarkAcknowledged(importJob.Infected, acknowledgements.Value ?? []));
    }

    /// <summary>
    /// Why an import job that would add or patch files with a virus can't run, or null when it can
    /// (#551): every one of them has to have been acknowledged on the deposit.
    /// </summary>
    internal static string? InfectedRefusal(List<InfectedFile>? infected, List<InfectedFile> unacknowledged)
    {
        if (infected is not { Count: > 0 } || unacknowledged.Count == 0)
        {
            return null;
        }
        const int shown = 10;
        var files = string.Join(", ", unacknowledged.Take(shown))
                    + (unacknowledged.Count > shown ? $", and {unacknowledged.Count - shown} more" : "");
        return $"A virus was found in {infected.Count} file(s) this import job would preserve, and {unacknowledged.Count} of them " +
               $"haven't been acknowledged: {files}. Remove or replace them in the deposit and run the pipeline again, or, " +
               "to preserve them as they are, acknowledge them first: POST them to the deposit's infectedfiles/acknowledgements.";
    }

    /// <summary>
    /// The refusal to return when the posted job's content is not the deposit's own - it names a
    /// different Deposit, no Deposit at all, a different Archival Group, or binaries from outside
    /// the deposit's file area; null when everything belongs.
    /// </summary>
    private ActionResult? JobDoesNotBelongToDeposit(ImportJob importJob, string depositId, Deposit deposit)
    {
        string? message = null;
        var resourceIds = importJob.AllResourceIds().ToList();
        // The IsAbsoluteUri guards below are load-bearing, not tidiness: a bare string in the JSON
        // ("invalid-id") deserialises as a RELATIVE Uri, and AbsolutePath / GetPathUnderRoot /
        // IsBaseOf all throw on a relative Uri — turning a job that must be refused with 400 into
        // an unhandled 500.
        if (importJob.Deposit is null)
        {
            message = "Import job must declare which Deposit it is for.";
        }
        else if (!importJob.Deposit.IsAbsoluteUri || importJob.Deposit.AbsolutePath != "/deposits/" + depositId)
        {
            message = "Import job Deposit does not match the Deposit it was submitted to.";
        }
        else if (importJob.ArchivalGroup is null)
        {
            message = "Import job must declare which Archival Group it is for.";
        }
        else if (!importJob.ArchivalGroup.IsAbsoluteUri || !SameArchivalGroup(importJob.ArchivalGroup, deposit.ArchivalGroup))
        {
            message = $"Import job Archival Group {importJob.ArchivalGroup} does not match the Deposit's Archival Group {deposit.ArchivalGroup}.";
        }
        else if (importJob.BinariesToAdd.Union(importJob.BinariesToPatch)
                     .FirstOrDefault(binary => binary.Origin is not { IsAbsoluteUri: true } origin
                                               || !deposit.Files!.IsBaseOf(origin)) is { } invalidBinary)
        {
            message = $"Binary origin {invalidBinary.Origin} is not a child of deposit file location {deposit.Files}.";
        }
        else if (resourceIds.Any(id => id is not { IsAbsoluteUri: true }))
        {
            message = "Every binary and container in an Import Job must have an id, as an absolute URI.";
        }
        else if (resourceIds.FirstOrDefault(id => !IsWithinArchivalGroup(id!, importJob.ArchivalGroup)) is { } strayId)
        {
            message = $"Import job names {strayId}, which is not within its Archival Group {importJob.ArchivalGroup}.";
        }

        if (message is null)
        {
            return null;
        }
        logger.LogWarning("{Message}", message);
        return this.ProblemFor(ErrorCodes.BadRequest, message);
    }

    private static bool IsPostedDiffReference(ImportJob importJob, PathString path)
    {
        // This is when the API caller posts a reference to the diff import job rather than an _actual_ job
        // means we have to build the diff now.
        // We may want to be more flexible that this, e.g., allowing the DigitalObject to be set as part of the immediate diff execution
        // Null-safe: a body with no Id at all is not a diff reference, and flows on to the
        // "must declare which Deposit" 400 rather than a NullReferenceException 500.
        if(importJob.Id is not null && importJob.Id.ToString().EndsWith(path + "/diff", StringComparison.OrdinalIgnoreCase)
           && importJob.ContainersToAdd.Count == 0
           && importJob.ContainersToDelete.Count == 0
           && importJob.BinariesToAdd.Count == 0
           && importJob.BinariesToDelete.Count == 0
           && importJob.BinariesToPatch.Count == 0
           && importJob.ContainersToRename.Count == 0
           && importJob.BinariesToRename.Count == 0)
        {
            return true;
        }
        return false;
    }
}