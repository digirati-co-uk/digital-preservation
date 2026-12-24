using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using Preservation.API.Data;
using Storage.Client;

namespace Preservation.API.Features.Deposits.Requests;

public static class ArchivalGroupRequestValidator
{
    /// <param name="dbContext"></param>
    /// <param name="storageApiClient"></param>
    /// <param name="deposit"></param>
    /// <param name="mintedId">The deposit's own id, when it already exists</param>
    /// <param name="isWrite">
    /// True when the deposit is being created or changed. False when it is only being read: a failure then
    /// would make the deposit unreadable, so the rules about what it may be given are left out - no other
    /// active deposit for the group, and no group at the repository root (issue #525).
    /// </param>
    public static async Task<(bool?, Result<Deposit?>)> ValidateArchivalGroup(
        PreservationContext dbContext,
        IStorageApiClient storageApiClient,
        Deposit deposit, 
        string? mintedId = null,
        bool isWrite = true)
    {
        if (deposit.ArchivalGroup == null)
        {
            return (false, Result.Ok(deposit));
        }
        var archivalGroupPathUnderRoot = deposit.ArchivalGroup.GetPathUnderRoot(true);
        var validPathResult = PreservedResource.ValidPath(archivalGroupPathUnderRoot);
        if (validPathResult.Failure)
        {
            return (false, Result.Fail<Deposit?>(ErrorCodes.BadRequest, $"Archive path '{archivalGroupPathUnderRoot}' contains invalid characters. {validPathResult.ErrorMessage}"));
        }
        if (isWrite)
        {
            var insideContainer = PreservedResource.ArchivalGroupIsInsideContainer(archivalGroupPathUnderRoot);
            if (insideContainer.Failure)
            {
                return (false, Result.Fail<Deposit?>(insideContainer.ErrorCode!, insideContainer.ErrorMessage));
            }
        }
        if (isWrite && dbContext.Deposits.Any(d => d.Active && d.ArchivalGroupPathUnderRoot == archivalGroupPathUnderRoot && d.MintedId != mintedId))
        {
            return (null, Result.Fail<Deposit?>(ErrorCodes.Conflict,
                "An Active Deposit already exists for this archivalGroup (" + archivalGroupPathUnderRoot + ")"));
        }
        var agTypeResult = await storageApiClient.GetResourceType(deposit.ArchivalGroup.AbsolutePath);
        if (agTypeResult.Success)
        {
            if (agTypeResult.Value == nameof(ArchivalGroup))
            {
                return (true, Result.Ok<Deposit?>(deposit));
            }

            return (false, Result.Fail<Deposit?>(ErrorCodes.Conflict,
                $"The resource at {archivalGroupPathUnderRoot} is a {agTypeResult.Value}, not an ArchivalGroup"));
        }

        if (agTypeResult.ErrorCode == ErrorCodes.NotFound)
        {
            return (false, Result.Ok<Deposit?>(deposit));
        }

        return (null, Result.Fail<Deposit?>(agTypeResult.ErrorCode!, 
            "Cannot examine Archival Group: " + agTypeResult.ErrorMessage));
    }
}