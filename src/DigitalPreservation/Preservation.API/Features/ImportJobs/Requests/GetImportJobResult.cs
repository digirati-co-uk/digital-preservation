using System.Text.Json;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.LogHelpers;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Utils;
using MediatR;
using Preservation.API.Data;
using Preservation.API.Mutation;
using Storage.Client;

namespace Preservation.API.Features.ImportJobs.Requests;

public class GetImportJobResult(string depositId, string importJobId) : IRequest<Result<ImportJobResult>>
{
    public string DepositId { get; } = depositId;
    public string ImportJobId { get; } = importJobId;
}

public class GetImportJobResultHandler(
    ILogger<GetImportJobResultHandler> logger,
    PreservationContext dbContext,
    IStorageApiClient storageApi,
    ResourceMutator resourceMutator) : IRequestHandler<GetImportJobResult, Result<ImportJobResult>>
{
    public async Task<Result<ImportJobResult>> Handle(GetImportJobResult request, CancellationToken cancellationToken)
    {
        logger.LogInformation("GetImportJobResult {ImportJobId}", request.ImportJobId);
        // get the preservation one out of the DB by id
        var entity = dbContext.ImportJobs.SingleOrDefault(j => j.Id == request.ImportJobId && j.Deposit == request.DepositId);
        if (entity == null)
        {
            logger.LogWarning("No import job found in DB for {ImportJobId}", request.ImportJobId);
            return Result.FailNotNull<ImportJobResult>(ErrorCodes.NotFound, "No import job found");
        }
        
        logger.LogDebug("Import Job EB status: {Status}", entity.Status);

        if (ImportJobStates.IsComplete(entity.Status))
        {
            if (entity.LatestPreservationApiResultJson.HasText())
            {
                var jobResult = JsonSerializer.Deserialize<ImportJobResult>(entity.LatestPreservationApiResultJson);
                if (jobResult != null)
                {
                    // A result stored before issue #265 was fixed still has a Storage API host baked
                    // into ImportJob; repair it on read rather than migrating the stored JSON.
                    resourceMutator.RepairStoredImportJobResult(jobResult);
                    logger.LogDebug("returning DB stored LatestPreservationApiResultJson: {JobResultSummary}", jobResult.LogSummary());
                    return Result.OkNotNull(jobResult);
                }
            }
            // It's marked complete but there is no JSON
            // Is this ever a valid place or is it an error?
            // We could construct an ImportJobResult from entity
            // TODO: Fail for now 
            logger.LogWarning("Job {ImportJobId} Complete but no LatestPreservationApiResultJson", request.ImportJobId);
            return Result.FailNotNull<ImportJobResult>(ErrorCodes.UnknownError, "Job Complete but no LatestPreservationApiResultJson");
        }
        
        logger.LogDebug("ImportJobResult is Not complete");
        // It's not complete: ask the storage API for its version, get its status
        var importJobResultResult = await storageApi.GetImportJobResult(entity.StorageImportJobResultId);
        if (importJobResultResult.Success)
        {
            var storageApiImportJobResult = importJobResultResult.Value!;
            logger.LogDebug("Received import job result from storage API {ImportJobResultSummary}", storageApiImportJobResult.LogSummary());
            var preservationApiImportJobResult = Duplicate(storageApiImportJobResult);
            resourceMutator.MutateStorageImportJobResult(preservationApiImportJobResult, entity.Deposit, entity.Id);
            logger.LogDebug("Mutated to Preservation API {ImportJobResultSummary}", preservationApiImportJobResult.LogSummary());
            
            logger.LogInformation("Updating DB record for job result in Preservation API");
            // update the entity
            bool wasComplete = ImportJobStates.IsComplete(entity.Status);
            logger.LogDebug("storageApiImportJobResult.Status={Status}", storageApiImportJobResult.Status);
            entity.Status = storageApiImportJobResult.Status;
            bool isComplete = ImportJobStates.IsComplete(entity.Status);
            
            // If status is a change to Completed we could do something more
            if (storageApiImportJobResult.Errors != null && storageApiImportJobResult.Errors.Length != 0)
            {
                entity.Errors = string.Join("; ", storageApiImportJobResult.Errors.Select(e => e.Message));
            }
            entity.DateBegun = storageApiImportJobResult.DateBegun;
            entity.DateFinished = storageApiImportJobResult.DateFinished;
            entity.NewVersion = storageApiImportJobResult.NewVersion;
            entity.SourceVersion = storageApiImportJobResult.SourceVersion;
            entity.LatestStorageApiResultJson = JsonSerializer.Serialize(storageApiImportJobResult);

            var originalImportJob = JsonSerializer.Deserialize<ImportJob>(entity.ImportJobJson);
            if (originalImportJob != null)
            {
                logger.LogDebug("IJR-06: originalImportJob.OriginalId={OriginalId}", originalImportJob.OriginalId);
                preservationApiImportJobResult.OriginalImportJob = originalImportJob.OriginalId;
            }
            entity.LatestPreservationApiResultJson = JsonSerializer.Serialize(preservationApiImportJobResult);

            if (isComplete && !wasComplete)
            {
                logger.LogDebug("IJR-07: isComplete && !wasComplete");
                var deposit = dbContext.Deposits.SingleOrDefault(d => d.MintedId == request.DepositId);
                if (deposit != null)
                {
                    if (storageApiImportJobResult.Status == ImportJobStates.Completed && entity.Errors.IsNullOrWhiteSpace())
                    {
                        deposit.Status = DepositStates.Preserved;
                        // Only a job that succeeded preserved a version. A failed one leaves whatever an
                        // earlier job from this deposit preserved (issue #584).
                        deposit.VersionPreserved = storageApiImportJobResult.NewVersion;
                    }
                    else
                    {
                        deposit.Status = DepositStates.Error;
                    }
                    deposit.Active = false; // even if completedWithErrors, I think. Should not be a regular occurrence.
                    deposit.Preserved = storageApiImportJobResult.DateFinished;
                    deposit.PreservedBy = storageApiImportJobResult.CreatedBy!.GetSlug()!.UnEscapeFromUri();
                    deposit.LastModified = deposit.Preserved!.Value;
                    deposit.LastModifiedBy = deposit.PreservedBy;
                }
                else
                {
                    logger.LogDebug("No deposit {DepositId} in DB.", request.DepositId);
                }
            }
            
            logger.LogDebug("IJR-08: Saving changes");
            await dbContext.SaveChangesAsync(cancellationToken);
            
            return Result.OkNotNull(preservationApiImportJobResult);
        }

        logger.LogDebug("IJR-03: {CodeAndMessage}", importJobResultResult.CodeAndMessage());

        return importJobResultResult;
    }
    
    
    private static ImportJobResult Duplicate(ImportJobResult importJobResult)
    {
        var serialized = JsonSerializer.Serialize(importJobResult);
        return JsonSerializer.Deserialize<ImportJobResult>(serialized)!;
    }
}