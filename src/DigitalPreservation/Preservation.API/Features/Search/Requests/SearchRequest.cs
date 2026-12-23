using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Identity;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Search;
using LeedsDlipServices.Identity;
using MediatR;
using Preservation.API.Data;
using Preservation.API.Mutation;
using Storage.Client;

namespace Preservation.API.Features.Search.Requests;

public class SearchRequest(string text, int page = 0, int pageSize = 20, SearchType type = SearchType.All, int otherPage = 0) : IRequest<Result<SearchCollection?>>
{
    public string Text { get; } = text;
    public int Page { get; } = page;
    public int PageSize { get; } = pageSize;
    public SearchType Type { get; } = type;
    public int OtherPage { get; } = otherPage;

}


public class SearchRequestHandler(
    IStorageApiClient storageApiClient,
    PreservationContext dbContext,
    IIdentityService identityService,
    ResourceMutator resourceMutator) : IRequestHandler<SearchRequest, Result<SearchCollection?>>
{
    public async Task<Result<SearchCollection?>> Handle(SearchRequest request, CancellationToken cancellationToken)
    {
        var returnValue = new SearchCollection();
        var fedoraResult = await GetFedoraResults(request);
        var (identifier, identifierError) = await GetIdentifier(request, cancellationToken);
        var depositSearch = await GetDeposits(request);
        
        returnValue.FedoraSearch = fedoraResult;
        returnValue.DepositSearch = depositSearch;
        returnValue.Identifier = identifier;
        returnValue.IdentifierError = identifierError;
        returnValue.text = request.Text;
        returnValue.SearchType = request.Type;

        return Result.Ok(returnValue);
    }

    private async Task<SearchCollectiveFedora?> GetFedoraResults(SearchRequest request)
    {
        var page = request.Type is SearchType.Fedora or SearchType.All ? request.Page : request.OtherPage;
        var fedoraResult = await storageApiClient.FedoraSearch(request.Text, page, request.PageSize);
        return fedoraResult is { Success: true, Value: not null } ? fedoraResult.Value : null;
    }

    /// <summary>
    /// The identifier the text names: a PID, or else a CatIRN. When neither matches, the error is set if
    /// the identity service didn't answer either lookup, so a slow or unavailable service isn't shown as
    /// "no results" (issue #589). Any other failure is an answer (several matches, or a 4xx for text that
    /// isn't an identifier): IdentityService logs it, and trying again wouldn't help.
    /// </summary>
    private async Task<(Identifier? Identifier, string? Error)> GetIdentifier(SearchRequest request, CancellationToken cancellationToken)
    {
        var sv = new SchemaAndValue
        {
            Schema = "pid",
            Value = request.Text
        };
        var byPid = await identityService.GetIdentityBySchema(sv, cancellationToken);
        if (byPid is { Success: true, Value: not null })
        {
            return (resourceMutator.MutateIdentityRecord(byPid.Value), null);
        }

        // The text may still be a CatIRN, even when the PID lookup failed.
        var byCatIrn = await identityService.GetIdentityByCatIrn(request.Text, cancellationToken);
        if (byCatIrn is { Success: true, Value: not null })
        {
            return (resourceMutator.MutateIdentityRecord(byCatIrn.Value), null);
        }

        var error = byPid.ErrorCode == ErrorCodes.UpstreamUnavailable ? byPid.ErrorMessage
            : byCatIrn.ErrorCode == ErrorCodes.UpstreamUnavailable ? byCatIrn.ErrorMessage
            : null;
        return (null, error);
    }

    private Task<SearchCollectiveDeposit?> GetDeposits(SearchRequest request)
    {
        var page = request.Type is SearchType.Deposits or SearchType.All ? request.Page : request.OtherPage;
        var depositsDb = dbContext.Deposits
            .Where(d =>
                d.ArchivalGroupName!.ToLower().Contains(request.Text.ToLower()) ||
                d.SubmissionText!.ToLower().Contains(request.Text.ToLower()) ||
                d.ArchivalGroupPathUnderRoot!.ToLower().Contains(request.Text.ToLower()) ||
                d.MintedId.ToLower().Contains(request.Text.ToLower())
            )
            .OrderByDescending(o => o.Created)
            .Skip(page * request.PageSize)
            .Take(request.PageSize).ToList();

        if (!depositsDb.Any())
        {
            return Task.FromResult<SearchCollectiveDeposit?>(null);
        }

        var count = dbContext.Deposits
            .Count(d => d.ArchivalGroupName!.ToLower().Contains(request.Text.ToLower()) ||
                        (d.SubmissionText!.ToLower().Contains(request.Text.ToLower()) ||
                         (d.ArchivalGroupPathUnderRoot!.ToLower().Contains(request.Text.ToLower())) ||
                         (d.MintedId.ToLower().Contains(request.Text.ToLower()))
                        ));

        var result = new SearchCollectiveDeposit()
        {
            Deposits = resourceMutator.MutateDeposits(depositsDb),
            Page = page,
            PageSize = request.PageSize,
            Total = count
        };

        return Task.FromResult<SearchCollectiveDeposit?>(result);
    }
}
