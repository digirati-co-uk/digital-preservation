using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Mets;
using DigitalPreservation.Utils;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Preservation.API.Data;
using Preservation.API.Mutation;
using Storage.Client;

namespace Preservation.API.Features.Deposits.Requests;

public class PatchDeposit(Deposit deposit, ClaimsPrincipal principal) : IRequest<Result<Deposit>>
{
    public Deposit? Deposit { get; } = deposit;
    public ClaimsPrincipal Principal { get; } = principal;
}

public class PatchDepositHandler(
    ILogger<PatchDepositHandler> logger,
    PreservationContext dbContext,
    IStorageApiClient storageApiClient,
    ResourceMutator resourceMutator,
    IMetsParser metsParser) : IRequestHandler<PatchDeposit, Result<Deposit>>
{
    public async Task<Result<Deposit>> Handle(PatchDeposit request, CancellationToken cancellationToken)
    {
        if (request.Deposit is null)
        {
            return Result.FailNotNull<Deposit>(ErrorCodes.BadRequest, "No Deposit provided");
        }
        var callerIdentity = request.Principal.GetCallerIdentity();
        logger.LogInformation("Patching deposit {Id} for user {User}", request.Deposit.Id, callerIdentity);
        try
        {
            bool? archivalGroupExists = null;
            var mintedId = request.Deposit.Id!.GetSlug();

            var entityReturn = await GetAndValidateDeposit(mintedId, callerIdentity, cancellationToken);
            if (entityReturn.Result != null && entityReturn.Result.Failure)
            {
                return entityReturn.Result;
            }

            var entity = entityReturn.Value!;

            // Archiving is the Deposit Archiver's step, after it has removed the deposit's files. It
            // only applies to a preserved, inactive Deposit, and it changes nothing else: any other
            // fields sent with it are ignored, so archiving can't be used to skip the Archival Group
            // checks below. An `archived` value sent for a Deposit that is already archived (the UI
            // sends the whole Deposit back) is ignored, and the rest is an ordinary patch.
            if (request.Deposit.Archived.HasValue && !entity.Archived.HasValue)
            {
                if (entity.Status != DepositStates.Preserved || entity.Active)
                {
                    return Result.FailNotNull<Deposit>(ErrorCodes.Conflict,
                        $"Only a preserved, inactive Deposit can be archived; this one is {entity.Status}" +
                        (entity.Active ? " and active" : ""));
                }
                entity.Archived = request.Deposit.Archived.Value;
                entity.Status = DepositStates.Archived;
            }
            else
            {
                var (agExists, validateAgResult) = await ArchivalGroupRequestValidator
                    .ValidateArchivalGroup(dbContext, storageApiClient, request.Deposit, mintedId);

                if (agExists.HasValue) archivalGroupExists = agExists.Value;

                if (validateAgResult.Failure)
                {
                    return Result.FailNotNull<Deposit>(validateAgResult.ErrorCode!, validateAgResult.ErrorMessage);
                }

                // there are only some patchable fields
                if (request.Deposit.SubmissionText.HasText())
                {
                    entity.SubmissionText = request.Deposit.SubmissionText;
                }
                if (request.Deposit.ArchivalGroup != null)
                {
                    entity.ArchivalGroupPathUnderRoot = request.Deposit.ArchivalGroup.GetPathUnderRoot(true);
                }
                if (request.Deposit.ArchivalGroupName.HasText())
                {
                    entity.ArchivalGroupName = request.Deposit.ArchivalGroupName;
                }
                entity.LastModifiedBy = callerIdentity;
                entity.LastModified = DateTime.UtcNow;
            }

            await dbContext.SaveChangesAsync(cancellationToken);

            // Now recover:
            var storedEntity = dbContext.Deposits.Single(d => d.MintedId == entity.MintedId);
            var patchedDeposit = resourceMutator.MutateDeposit(storedEntity);
            if (archivalGroupExists is true)
            {
                patchedDeposit.ArchivalGroupExists = true;
            }

            // Best effort, same as CreateDepositBase: this patch has already succeeded, so a failed
            // ETag read must not fail the response (issue #264).
            await metsParser.SetMetsETagBestEffort(patchedDeposit, logger);

            return Result.OkNotNull(patchedDeposit);
        }
        catch (Exception e)
        {
            logger.LogError(e, e.Message);
            return Result.FailNotNull<Deposit>(ErrorCodes.UnknownError, e.Message);
        }
    }

    private async Task<(bool Success, Data.Entities.Deposit? Value, Result<Deposit>? Result)> GetAndValidateDeposit(string? mintedId, string callerIdentity, CancellationToken token)
    {
        if(string.IsNullOrEmpty(mintedId))
            return (false, null, Result.FailNotNull<Deposit>(ErrorCodes.BadRequest, "Invalid Deposit Id"));

        var entity = await dbContext.Deposits.SingleAsync(
            d => d.MintedId == mintedId,
            cancellationToken: token);

        if (entity.Status == DepositStates.Exporting)
        {
            return (
                false,
                null,
                Result.FailNotNull<Deposit>(
                    ErrorCodes.Conflict,
                    "Deposit is being exported"));
        }

        logger.LogInformation("Deposit.LockedBy is {LockedBy}", entity.LockedBy);

        var otherLockOwner = Deposit.GetOtherLockOwner(entity.LockedBy, callerIdentity);
        if (otherLockOwner is not null)
        {
            logger.LogWarning(
                "Deposit is locked by {OtherLockOwner}, returning Conflict",
                otherLockOwner);

            return (
                false,
                null,
                Result.FailNotNull<Deposit>(
                    ErrorCodes.Conflict,
                    "Deposit is locked by another user: " + otherLockOwner));
        }

        return (true, entity, null);
    }

}
