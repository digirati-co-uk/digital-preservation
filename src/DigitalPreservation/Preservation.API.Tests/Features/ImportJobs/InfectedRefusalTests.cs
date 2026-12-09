using System.Security.Claims;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using FakeItEasy;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Preservation.API.Features.ImportJobs;
using Preservation.API.Features.ImportJobs.Requests;
using static Preservation.API.Tests.Features.ImportJobs.ImportJobsControllerHarness;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// #551: an import job that would add or patch a file with a virus is refused, unless the caller is
/// allowed to preserve infected files and has said so on the job. The default for a machine caller
/// with no setting is to refuse.
/// </summary>
public class InfectedRefusalTests
{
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

    private static InfectedFile Eicar() => new()
    {
        Id = new Uri($"{ArchivalGroup}/objects/eicar.com"), Path = "objects/eicar.com", VirusFound = "Win.Test.EICAR_HDB-1"
    };

    /// <summary>A job posted in full, that would add the infected file.</summary>
    private static ImportJob FullJob(bool acknowledge = false) => new()
    {
        Id = new Uri(DepositUri + "/importjobs/transient/1"),
        Deposit = DepositUri,
        ArchivalGroup = ArchivalGroup,
        BinariesToAdd = [Binary("objects/eicar.com")],
        AcknowledgeInfected = acknowledge
    };

    private static IMediator MediatorWithInfectedDeposit()
    {
        var mediator = Mediator();
        A.CallTo(() => mediator.Send(A<GetInfectedBinaries>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new List<InfectedFile> { Eicar() }));
        return mediator;
    }

    private static string? Refused(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(422);
        return problem.Detail;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_Client_With_No_Setting_Is_Refused_Whatever_It_Acknowledges(bool acknowledge)
    {
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, user: Machine(Script), clients: Clients);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(acknowledge), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("objects/eicar.com (Win.Test.EICAR_HDB-1)")
            .And.Contain("isn't allowed to preserve infected files");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task An_Unknown_Caller_Is_Refused()
    {
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, clients: Clients);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(acknowledge: true), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("isn't allowed");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Client_With_The_Setting_Still_Has_To_Acknowledge()
    {
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, user: Machine(MalwareArchive), clients: Clients);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("acknowledgeInfected");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Client_With_The_Setting_That_Acknowledges_Goes_Ahead()
    {
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, user: Machine(MalwareArchive), clients: Clients);

        await controller.ExecuteImportJob(DepositId, FullJob(acknowledge: true), TestContext.Current.CancellationToken);

        Executed(mediator).MustHaveHappened();
    }

    [Fact]
    public async Task A_Person_Has_To_Acknowledge_And_Then_Goes_Ahead()
    {
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, user: Person, clients: Clients);

        var refused = await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);
        Refused(refused).Should().Contain("acknowledgeInfected");
        Executed(mediator).MustNotHaveHappened();

        await controller.ExecuteImportJob(DepositId, FullJob(acknowledge: true), TestContext.Current.CancellationToken);
        Executed(mediator).MustHaveHappened();
    }

    [Fact]
    public async Task The_Infected_List_A_Caller_Sends_Is_Not_Trusted()
    {
        // The posted job says nothing is infected. The deposit says otherwise.
        var mediator = MediatorWithInfectedDeposit();
        var controller = Controller(mediator, user: Machine(Script), clients: Clients);
        var job = FullJob();
        job.Infected = null;

        var result = await controller.ExecuteImportJob(DepositId, job, TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("objects/eicar.com");
    }

    [Fact]
    public async Task A_Clean_Job_Is_Unaffected_Even_If_It_Claims_Infected_Files()
    {
        var mediator = Mediator();
        var controller = Controller(mediator, user: Machine(Script), clients: Clients);
        var job = FullJob();
        job.Infected = [Eicar()];
        ImportJob? executed = null;
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Invokes(call => executed = call.GetArgument<ExecuteImportJob>(0)!.ImportJob)
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri(DepositUri + "/importjobs/results/job-1"),
                ImportJob = new Uri(DepositUri + "/importjobs/diff"),
                ArchivalGroup = ArchivalGroup,
                Status = ImportJobStates.Waiting
            }));

        await controller.ExecuteImportJob(DepositId, job, TestContext.Current.CancellationToken);

        executed.Should().NotBeNull();
        executed!.Infected.Should().BeNull();
    }

    [Fact]
    public async Task A_Diff_Reference_Carries_The_Acknowledgement_Across_To_The_Generated_Diff()
    {
        const string path = "/deposits/" + DepositId + "/importjobs";
        var diff = FullJob();
        diff.Infected = [Eicar()];
        var mediator = Mediator();
        A.CallTo(() => mediator.Send(A<GetDiffImportJob>._, A<CancellationToken>._)).Returns(Result.OkNotNull(diff));
        var controller = Controller(mediator, requestPath: path,
            urlHelper: UrlHelperReturning(DepositUri + "/importjobs/diff"), user: Person, clients: Clients);
        ImportJob Reference(bool acknowledge) => new()
        {
            Id = new Uri("https://preservation.test" + path + "/diff"), AcknowledgeInfected = acknowledge
        };

        var refused = await controller.ExecuteImportJob(DepositId, Reference(false), TestContext.Current.CancellationToken);
        Refused(refused).Should().Contain("acknowledgeInfected");

        await controller.ExecuteImportJob(DepositId, Reference(true), TestContext.Current.CancellationToken);
        Executed(mediator).MustHaveHappened();
        // The diff already worked it out from the deposit: no second read.
        A.CallTo(() => mediator.Send(A<GetInfectedBinaries>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public void The_Refusal_Names_At_Most_Ten_Files()
    {
        var many = Enumerable.Range(1, 13).Select(i => new InfectedFile { Path = $"objects/{i}.bin", VirusFound = "X" }).ToList();

        var message = ImportJobsController.InfectedRefusal(many, acknowledged: false, mayPreserveInfected: false);

        message.Should().Contain("13 file(s)").And.Contain("objects/10.bin (X), and 3 more").And.NotContain("objects/11.bin");
    }
}
