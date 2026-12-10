using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Mets;
using DigitalPreservation.UI.Features.Repository.Requests;
using DigitalPreservation.UI.Pages;
using FakeItEasy;
using FluentAssertions;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Preservation.Client;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// #560: the Browse page answered "404 Not Found" for any failed read. In the Fedora 7.0.0 rollback
/// rehearsal that hid a Storage API 500 ("Fedora reports a different number of versions from OCFL")
/// behind "this doesn't exist".
/// </summary>
public class BrowseReadFailureTests
{
    private const string VersionsDisagree = "Fedora reports a different number of versions from OCFL";

    [Fact]
    public void Not_Found_Is_Still_Not_Found()
    {
        BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.NotFound, "No resource")).Should().BeNull();
    }

    [Fact]
    public void Success_Is_Not_A_Failure()
    {
        BrowseModel.ReadFailureFor(Result.Ok()).Should().BeNull();
    }

    [Fact]
    public void A_Server_Error_Keeps_Its_Status_And_Message()
    {
        var failure = BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.UnknownError, VersionsDisagree));

        failure.Should().NotBeNull();
        failure!.Value.StatusCode.Should().Be(500);
        failure.Value.Message.Should().Contain(VersionsDisagree);
    }

    [Theory]
    [InlineData(ErrorCodes.Tombstone, 410)]
    [InlineData(ErrorCodes.UpstreamUnauthorized, 502)]
    [InlineData(ErrorCodes.UpstreamUnavailable, 503)]
    public void Other_Failures_Are_Not_Shown_As_Not_Found(string errorCode, int expectedStatus)
    {
        var failure = BrowseModel.ReadFailureFor(Result.Fail(errorCode, "why"));

        failure!.Value.StatusCode.Should().Be(expectedStatus);
        failure.Value.Message.Should().Contain("why");
    }

    [Fact]
    public void A_Failure_With_No_Message_Still_Says_Something()
    {
        BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.UnknownError, null))!.Value.Message
            .Should().Contain("No reason was given.");
    }

    [Fact]
    public async Task The_Page_Shows_A_Storage_Error_Instead_Of_404()
    {
        var (model, mediator) = Model();
        A.CallTo(() => mediator.Send(A<GetResource>._, A<CancellationToken>._))
            .Returns(Result.Fail<PreservedResource?>(ErrorCodes.UnknownError, VersionsDisagree));

        var result = await model.OnGet("_for_testing/some-group", null, CancellationToken.None);

        result.Should().BeOfType<PageResult>();
        model.HttpContext.Response.StatusCode.Should().Be(500);
        model.ReadFailure.Should().Contain(VersionsDisagree);
        model.Resource.Should().BeNull();
    }

    [Fact]
    public async Task The_Page_Still_Answers_404_For_A_Resource_That_Does_Not_Exist()
    {
        var (model, mediator) = Model();
        A.CallTo(() => mediator.Send(A<GetResource>._, A<CancellationToken>._))
            .Returns(Result.Fail<PreservedResource?>(ErrorCodes.NotFound, "Not found"));

        var result = await model.OnGet("_for_testing/no-such-thing", null, CancellationToken.None);

        result.Should().BeOfType<NotFoundResult>();
        model.ReadFailure.Should().BeNull();
    }

    private static (BrowseModel Model, IMediator Mediator) Model()
    {
        var mediator = A.Fake<IMediator>();
        var client = A.Fake<IPreservationApiClient>();
        var model = new BrowseModel(
            Options.Create(new PreservationOptions { Root = new Uri("https://preservation.test/") }),
            mediator,
            client,
            NullLogger<BrowseModel>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            A.Fake<IMetsParser>())
        {
            PageContext = new PageContext
            {
                HttpContext = new DefaultHttpContext(),
                ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary())
            }
        };
        return (model, mediator);
    }
}
