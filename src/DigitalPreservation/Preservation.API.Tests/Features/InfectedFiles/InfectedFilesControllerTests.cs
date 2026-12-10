using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using FakeItEasy;
using FakeItEasy.Configuration;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Preservation.API.Features.Deposits.Requests;
using Preservation.API.Features.InfectedFiles;
using Preservation.API.Features.InfectedFiles.Requests;

namespace Preservation.API.Tests.Features.InfectedFiles;

/// <summary>
/// #551: who may acknowledge an infected file for preservation. A person may. A machine caller may
/// only with AllowInfectedFiles on its KnownClients entry, and the default is that it may not.
/// </summary>
public class InfectedFilesControllerTests
{
    private const string DepositId = "dep-1";
    private const string Script = "22222222-2222-2222-2222-222222222222";
    private const string MalwareArchive = "33333333-3333-3333-3333-333333333333";

    private static readonly ClientDirectory Clients = new(new Dictionary<string, ClientProfile>
    {
        [Script] = new() { Name = "etheses" },
        [MalwareArchive] = new() { Name = "malware-archive", AllowInfectedFiles = true }
    });

    private static ClaimsPrincipal Machine(string appId) =>
        new(new ClaimsIdentity([new Claim("azp", appId)], "test"));

    private static readonly ClaimsPrincipal Person =
        new(new ClaimsIdentity([new Claim("preferred_username", "alice@leeds.ac.uk")], "test"));

    private static readonly List<InfectedFile> Files = [new() { Path = "objects/eicar.com", VirusFound = "Eicar-Test-Signature FOUND" }];

    private static IMediator Mediator(bool depositExists = true, string? lockedBy = null)
    {
        var mediator = A.Fake<IMediator>();
        A.CallTo(() => mediator.Send(A<GetDeposit>._, A<CancellationToken>._)).Returns(depositExists
            ? Result.OkNotNull<Deposit?>(new Deposit
            {
                Id = new Uri("https://preservation.test/deposits/" + DepositId),
                LockedBy = lockedBy == null ? null : new Uri("https://preservation.test/agents/" + lockedBy)
            })
            : Result.Fail<Deposit?>(ErrorCodes.NotFound, "No deposit " + DepositId));
        Acknowledged(mediator).Returns(Result.OkNotNull(Files));
        return mediator;
    }

    private static InfectedFilesController Controller(IMediator mediator, ClaimsPrincipal? user = null, bool authDisabled = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FeatureFlags:DisableAuth"] = authDisabled ? "true" : "false"
        }).Build();
        var httpContext = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IClientDirectory>(Clients).BuildServiceProvider()
        };
        if (user != null)
        {
            httpContext.User = user;
        }
        return new InfectedFilesController(mediator, configuration, NullLogger<InfectedFilesController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }

    private static int? Status(IActionResult result) => result switch
    {
        ObjectResult objectResult => objectResult.StatusCode ?? (objectResult.Value as ProblemDetails)?.Status,
        StatusCodeResult statusCodeResult => statusCodeResult.StatusCode,
        _ => null
    };

    private static IReturnValueArgumentValidationConfiguration<Task<Result<List<InfectedFile>>>> Acknowledged(IMediator mediator) =>
        A.CallTo(() => mediator.Send(A<AcknowledgeInfectedFiles>._, A<CancellationToken>._));

    [Fact]
    public async Task A_Client_With_No_Setting_May_Not_Acknowledge()
    {
        var mediator = Mediator();

        var result = await Controller(mediator, Machine(Script)).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(403);
        Acknowledged(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task An_Unknown_Caller_May_Not_Acknowledge()
    {
        var mediator = Mediator();

        var result = await Controller(mediator).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(403);
        Acknowledged(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Client_With_The_Setting_May()
    {
        var mediator = Mediator();

        var result = await Controller(mediator, Machine(MalwareArchive)).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(200);
        Acknowledged(mediator).MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Person_May_And_Is_Who_The_Acknowledgement_Is_Recorded_For()
    {
        var mediator = Mediator();
        AcknowledgeInfectedFiles? sent = null;
        Acknowledged(mediator)
            .Invokes((FakeItEasy.Core.IFakeObjectCall call) => { sent = call.GetArgument<AcknowledgeInfectedFiles>(0); })
            .Returns(Result.OkNotNull(Files));

        var result = await Controller(mediator, Person).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(200);
        sent!.Principal.GetCallerIdentity().Should().Be("alice@leeds.ac.uk");
        sent.Files.Should().BeSameAs(Files);
    }

    [Fact]
    public async Task With_Auth_Disabled_For_Local_Development_Anyone_May()
    {
        var mediator = Mediator();

        var result = await Controller(mediator, authDisabled: true).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(200);
    }

    [Fact]
    public async Task Nobody_Acknowledges_On_A_Deposit_Somebody_Else_Has_Locked()
    {
        // Otherwise Bob could acknowledge on Alice's deposit, and Alice would never be asked.
        var mediator = Mediator(lockedBy: "bob@leeds.ac.uk");

        var result = await Controller(mediator, Person).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(409);
        Acknowledged(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task The_Lock_Holder_May_Acknowledge()
    {
        var mediator = Mediator(lockedBy: "alice@leeds.ac.uk");

        var result = await Controller(mediator, Person).Post(DepositId, Files, TestContext.Current.CancellationToken);

        Status(result).Should().Be(200);
    }

    [Fact]
    public async Task A_Deposit_That_Is_Not_There_Is_Not_Found()
    {
        var mediator = Mediator(depositExists: false);

        var post = await Controller(mediator, Person).Post(DepositId, Files, TestContext.Current.CancellationToken);
        var get = await Controller(mediator, Person).Get(DepositId, TestContext.Current.CancellationToken);

        Status(post).Should().Be(404);
        Status(get).Should().Be(404);
        Acknowledged(mediator).MustNotHaveHappened();
    }
}
