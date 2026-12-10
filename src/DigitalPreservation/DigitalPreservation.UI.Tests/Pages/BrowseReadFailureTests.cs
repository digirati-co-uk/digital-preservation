using DigitalPreservation.Common.Model;
using System.Net;
using System.Text;
using System.Text.Json;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Web;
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
    [InlineData(ErrorCodes.Unauthorized, 502)] // the person's delegated token refused; see the test below
    // Not UpstreamUnauthorized or UpstreamUnavailable: ErrorCodes.GetErrorCode has no mapping for
    // 502, 503 or 504, so the UI's client reports any of them as UnknownError, and the page answers 500.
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
    public void A_Refused_Sign_In_Says_Signing_In_Again_May_Help()
    {
        var failure = BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.Unauthorized, "Bearer error"))!.Value;

        failure.StatusCode.Should().Be(502);
        failure.Message.Should().Contain("Bearer error")
            .And.Contain("signing out and in again may fix it")
            .And.Contain("between the platform's own services", "the 401 may be the Storage API refusing the Preservation API");
    }

    [Fact]
    public void Only_A_Sign_In_Problem_Suggests_Signing_In_Again()
    {
        BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.UnknownError, "boom"))!.Value.Message
            .Should().NotContainEquivalentOf("sign");
    }

    [Fact]
    public void A_Token_That_Cannot_Be_Got_Says_To_Sign_In_Again()
    {
        // What CommonApiBase makes of AuthTokenInjector rethrowing MsalUiRequiredException.
        var failure = BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.UnknownError,
            "IDW10502: An MsalUiRequiredException was thrown due to a challenge for the user."))!.Value;

        failure.StatusCode.Should().Be(500);
        failure.Message.Should().Contain("Your sign-in needs renewing: sign out and in again.");
    }

    [Fact]
    public async Task A_Gateway_Timeout_Is_Shown_As_500_With_Its_Reason()
    {
        // The UI's client has no error code for 502, 503 or 504; check what the page makes of one.
        using var response = new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
        {
            Content = new StringContent("<html><body>504 Gateway Time-out</body></html>", Encoding.UTF8, "text/html")
        };
        var result = await response.ToFailResult<PreservedResource>("Unable to GET Resource");

        var failure = BrowseModel.ReadFailureFor(result)!.Value;

        failure.StatusCode.Should().Be(500);
        failure.Message.Should().Contain("Unable to GET Resource");
    }

    [Fact]
    public void A_Very_Long_Message_Is_Cut_Short()
    {
        var message = BrowseModel.ReadFailureFor(Result.Fail(ErrorCodes.UnknownError, new string('x', 5000)))!.Value.Message;

        message.Length.Should().BeLessThan(BrowseModel.MaxReasonLength + 100);
        message.Should().EndWith("…");
    }

    [Fact]
    public async Task The_Storage_Apis_Problem_Details_Reach_The_Message()
    {
        // The real client chain, not a faked Result: what CommonApiBase.GetResourceInternal does
        // with a 500 that carries Problem Details.
        using var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { status = 500, title = "UnknownError", detail = VersionsDisagree }),
                Encoding.UTF8, "application/problem+json")
        };
        var result = await response.ToFailResult<PreservedResource>("Unable to GET Resource");

        var failure = BrowseModel.ReadFailureFor(result);

        failure!.Value.StatusCode.Should().Be(500);
        failure.Value.Message.Should().Contain(VersionsDisagree);
    }

    [Fact]
    public async Task A_Resource_In_An_Archival_Group_That_Cannot_Be_Read_Shows_The_Groups_Failure()
    {
        // A file reads, but its Archival Group fails: the page used to show the file with a
        // "no WorkingFile derived from METS" alert and a 200, and nothing about the group.
        var (model, mediator) = Model();
        var file = new Binary
        {
            Id = new Uri("https://preservation.test/repository/_for_testing/ag/objects/f.tif"),
            PartOf = new Uri("https://preservation.test/repository/_for_testing/ag")
        };
        A.CallTo(() => mediator.Send(A<GetResource>.That.Matches(r => r.Path.EndsWith("/f.tif")), A<CancellationToken>._))
            .Returns(Result.Ok<PreservedResource?>(file));
        A.CallTo(() => mediator.Send(A<GetResource>.That.Matches(r => r.Path == "/repository/_for_testing/ag"), A<CancellationToken>._))
            .Returns(Result.Fail<PreservedResource?>(ErrorCodes.UnknownError, VersionsDisagree));

        var result = await model.OnGet("_for_testing/ag/objects/f.tif", null, CancellationToken.None);

        result.Should().BeOfType<PageResult>();
        model.HttpContext.Response.StatusCode.Should().Be(500);
        model.ReadFailure.Should().Contain("part of an Archival Group").And.Contain(VersionsDisagree);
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
