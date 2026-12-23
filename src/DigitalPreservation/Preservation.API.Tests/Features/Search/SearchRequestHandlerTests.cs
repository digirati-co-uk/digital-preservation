using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Identity;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Search;
using FakeItEasy;
using LeedsDlipServices.Identity;
using Microsoft.Extensions.Options;
using Preservation.API.Features.Search.Requests;
using Preservation.API.Mutation;
using Preservation.API.Tests.TestingInfrastructure;
using Storage.Client;

namespace Preservation.API.Tests.Features.Search;

/// <summary>
/// SearchCollection declares text and SearchType, echoing the request, but the handler never set
/// either - the UI never noticed because it filled both in itself after the call. A direct API
/// caller got null for both (issue #274 item 3).
/// </summary>
[Collection(DatabaseCollection.CollectionName)]
public class SearchRequestHandlerTests(DatabaseFixture fixture)
{
    private static ResourceMutator Mutator() => new(Options.Create(new MutatorOptions
    {
        Storage = "https://storage.test",
        Preservation = "https://preservation.test"
    }));

    private static IStorageApiClient StorageApiClient()
    {
        var client = A.Fake<IStorageApiClient>();
        A.CallTo(() => client.FedoraSearch(A<string>._, A<int?>._, A<int?>._))
            .Returns(Task.FromResult(Result.Ok<SearchCollectiveFedora>(null)));
        return client;
    }

    private static IIdentityService IdentityService()
    {
        var service = A.Fake<IIdentityService>();
        A.CallTo(() => service.GetIdentityBySchema(A<SchemaAndValue>._, A<CancellationToken>._))
            .Returns(Task.FromResult(Result.FailNotNull<IdentityRecord>(ErrorCodes.NotFound, "not found")));
        A.CallTo(() => service.GetIdentityByCatIrn(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult(Result.FailNotNull<IdentityRecord>(ErrorCodes.NotFound, "not found")));
        return service;
    }

    [Fact]
    public async Task Handle_EchoesTextAndSearchType_FromTheRequest()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var handler = new SearchRequestHandler(StorageApiClient(), context, IdentityService(), Mutator());

        var result = await handler.Handle(
            new SearchRequest("pipeline", type: SearchType.Deposits), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Value!.text.Should().Be("pipeline");
        result.Value.SearchType.Should().Be(SearchType.Deposits);
    }

    [Fact]
    public async Task Handle_SerialisesSearchTypeAsAString()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var handler = new SearchRequestHandler(StorageApiClient(), context, IdentityService(), Mutator());

        var result = await handler.Handle(
            new SearchRequest("pipeline", type: SearchType.Deposits), CancellationToken.None);

        // JsonSerializerDefaults.Web (camelCase property names) is what the real API response
        // actually goes through - ASP.NET Core's default JSON options, not this test's plain
        // JsonSerializer.Serialize() default.
        var webOptions = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value, webOptions);
        json.Should().Contain("\"searchType\":\"Deposits\"");
    }

    // Issue #589: a slow or unavailable identity service must not look like "no results".
    private static IIdentityService IdentityAnswering(Result<IdentityRecord> byPid, Result<IdentityRecord> byCatIrn)
    {
        var service = A.Fake<IIdentityService>();
        A.CallTo(() => service.GetIdentityBySchema(A<SchemaAndValue>._, A<CancellationToken>._)).Returns(Task.FromResult(byPid));
        A.CallTo(() => service.GetIdentityByCatIrn(A<string>._, A<CancellationToken>._)).Returns(Task.FromResult(byCatIrn));
        return service;
    }

    private static Result<IdentityRecord> NotFound() => Result.FailNotNull<IdentityRecord>(ErrorCodes.NotFound, "not found");
    private static Result<IdentityRecord> TimedOut() =>
        Result.FailNotNull<IdentityRecord>(ErrorCodes.UpstreamUnavailable, "Identity Service didn't answer id=pdc7mlqc within 5000 ms");

    private async Task<SearchCollection> Search(IIdentityService identity, string text = "pdc7mlqc")
    {
        await using var context = fixture.CreateNewPreservationContext();
        var result = await new SearchRequestHandler(StorageApiClient(), context, identity, Mutator())
            .Handle(new SearchRequest(text), CancellationToken.None);
        result.Success.Should().BeTrue();
        return result.Value!;
    }

    [Fact]
    public async Task A_PID_Lookup_That_Times_Out_Is_Reported_Not_Shown_As_No_Results()
    {
        var identity = IdentityAnswering(TimedOut(), NotFound());

        var found = await Search(identity);

        found.Identifier.Should().BeNull();
        found.IdentifierError.Should().Be("Identity Service didn't answer id=pdc7mlqc within 5000 ms");
        A.CallTo(() => identity.GetIdentityByCatIrn("pdc7mlqc", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly(); // the text could still be a CatIRN
    }

    [Fact]
    public async Task Nothing_Found_Anywhere_Is_No_Results_With_No_Error()
    {
        var found = await Search(IdentityAnswering(NotFound(), NotFound()), "not-an-identifier");

        found.Identifier.Should().BeNull();
        found.IdentifierError.Should().BeNull();
    }

    // The identity service answered, so the page mustn't say that it didn't, or to try again later.
    [Theory]
    [InlineData(ErrorCodes.BadRequest, ErrorCodes.NotFound)]     // a 400 for text that isn't a PID
    [InlineData(ErrorCodes.NotFound, ErrorCodes.UnknownError)]   // several matches for a CatIRN
    public async Task A_Failure_That_Is_An_Answer_Is_Not_Reported_As_No_Answer(string pidError, string catIrnError)
    {
        var found = await Search(IdentityAnswering(
            Result.FailNotNull<IdentityRecord>(pidError, "PID lookup failed"),
            Result.FailNotNull<IdentityRecord>(catIrnError, "CatIRN lookup failed")), "some/path");

        found.Identifier.Should().BeNull();
        found.IdentifierError.Should().BeNull();
    }

    [Fact]
    public async Task A_CatIrn_Lookup_That_Times_Out_Is_Reported_Even_When_The_PID_Lookup_Was_Answered()
    {
        var found = await Search(IdentityAnswering(
            Result.FailNotNull<IdentityRecord>(ErrorCodes.BadRequest, "PID lookup failed"), TimedOut()));

        found.IdentifierError.Should().Be("Identity Service didn't answer id=pdc7mlqc within 5000 ms");
    }

    [Fact]
    public async Task A_CatIrn_Match_Is_Found_Even_When_The_PID_Lookup_Failed()
    {
        var record = new IdentityRecord
        {
            Id = "pdc7mlqc",
            CatIrn = "1000008",
            RepositoryUri = new Uri("https://storage.test/repository/cc/pdc7mlqc")
        };

        var found = await Search(IdentityAnswering(TimedOut(), Result.OkNotNull(record)), "1000008");

        found.Identifier.Should().NotBeNull();
        found.IdentifierError.Should().BeNull();
    }
}
