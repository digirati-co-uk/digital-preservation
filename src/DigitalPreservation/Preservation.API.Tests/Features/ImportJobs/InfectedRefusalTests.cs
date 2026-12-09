using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using FakeItEasy;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Preservation.API.Features.ImportJobs;
using Preservation.API.Features.ImportJobs.Requests;
using Preservation.API.Features.InfectedFiles.Requests;
using static Preservation.API.Tests.Features.ImportJobs.ImportJobsControllerHarness;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// #551: an import job that would add or patch a file with a virus is refused until that file, with
/// that detection, has been acknowledged on the deposit. The job itself carries nothing about it:
/// whoever sends it, the answer comes from the deposit's files and the deposit's acknowledgements.
/// </summary>
public class InfectedRefusalTests
{
    private const string Found = "Win.Test.EICAR_HDB-1";
    private static readonly Uri Alice = new("https://preservation.test/agents/alice@leeds.ac.uk");
    private static readonly DateTime When = new(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);

    private static InfectedFile Infected(string path = "objects/eicar.com", string? found = Found) => new()
    {
        Id = new Uri($"{ArchivalGroup}/{path}"), Path = path, VirusFound = found
    };

    private static InfectedFile Acknowledgement(string path = "objects/eicar.com", string? found = Found) => new()
    {
        Path = path, VirusFound = found, AcknowledgedBy = Alice, Acknowledged = When
    };

    /// <summary>A job posted in full, that would add the infected file.</summary>
    private static ImportJob FullJob() => new()
    {
        Id = new Uri(DepositUri + "/importjobs/transient/1"),
        Deposit = DepositUri,
        ArchivalGroup = ArchivalGroup,
        BinariesToAdd = [Binary("objects/eicar.com")]
    };

    private static IMediator MediatorWith(InfectedFile[] infected, params InfectedFile[] acknowledgements)
    {
        var mediator = Mediator();
        A.CallTo(() => mediator.Send(A<GetInfectedBinaries>._, A<CancellationToken>._))
            .ReturnsLazily(() => Result.OkNotNull(infected.ToList()));
        A.CallTo(() => mediator.Send(A<GetInfectedFileAcknowledgements>._, A<CancellationToken>._))
            .ReturnsLazily(() => Result.OkNotNull(acknowledgements.ToList()));
        return mediator;
    }

    /// <summary>Lets the job run, as the harness does, and hands the test what was run.</summary>
    private static void Capture(IMediator mediator, Action<ImportJob> seen) =>
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Invokes((FakeItEasy.Core.IFakeObjectCall call) => seen(call.GetArgument<ExecuteImportJob>(0)!.ImportJob))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri(DepositUri + "/importjobs/results/job-1"),
                ImportJob = new Uri(DepositUri + "/importjobs/diff"),
                ArchivalGroup = ArchivalGroup,
                Status = ImportJobStates.Waiting
            }));

    private static string? Refused(IActionResult result)
    {
        var problem = result.Should().BeOfType<ObjectResult>()
            .Which.Value.Should().BeOfType<ProblemDetails>().Subject;
        problem.Status.Should().Be(422);
        return problem.Detail;
    }

    [Fact]
    public async Task An_Infected_File_Nobody_Has_Acknowledged_Stops_The_Job()
    {
        var mediator = MediatorWith([Infected()]);
        var controller = Controller(mediator);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("objects/eicar.com (Win.Test.EICAR_HDB-1)")
            .And.Contain("infectedfiles/acknowledgements");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task Once_It_Is_Acknowledged_The_Job_Goes_Ahead_Saying_Who_Did()
    {
        var mediator = MediatorWith([Infected()], Acknowledgement());
        var controller = Controller(mediator);
        ImportJob? executed = null;
        Capture(mediator, job => executed = job);

        await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);

        Executed(mediator).MustHaveHappened();
        executed!.Infected.Should().ContainSingle().Which.AcknowledgedBy.Should().Be(Alice);
    }

    [Fact]
    public async Task A_File_That_Turned_Up_After_The_Acknowledgement_Is_Not_Covered()
    {
        // Brian's case on #555: one file was shown and acknowledged, then another was found.
        var mediator = MediatorWith([Infected(), Infected("objects/second.exe")], Acknowledgement());
        var controller = Controller(mediator);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("2 file(s)").And.Contain("1 of them")
            .And.Contain("objects/second.exe").And.NotContain("objects/eicar.com");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task An_Acknowledgement_Of_One_Detection_Does_Not_Cover_Another_In_The_Same_File()
    {
        var mediator = MediatorWith([Infected(found: "Something.Else FOUND")], Acknowledgement());
        var controller = Controller(mediator);

        var result = await controller.ExecuteImportJob(DepositId, FullJob(), TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("objects/eicar.com (Something.Else FOUND)");
    }

    [Fact]
    public async Task What_The_Posted_Job_Says_About_Infected_Files_Is_Not_Trusted()
    {
        // The posted job says the file is infected and already acknowledged. The deposit has no
        // acknowledgement, and that is what counts.
        var mediator = MediatorWith([Infected()]);
        var controller = Controller(mediator);
        var job = FullJob();
        job.Infected = [Acknowledgement()];

        var result = await controller.ExecuteImportJob(DepositId, job, TestContext.Current.CancellationToken);

        Refused(result).Should().Contain("objects/eicar.com");
        Executed(mediator).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Clean_Job_Is_Unaffected_Even_If_It_Claims_Infected_Files()
    {
        var mediator = Mediator();
        var controller = Controller(mediator);
        var job = FullJob();
        job.Infected = [Infected()];
        ImportJob? executed = null;
        Capture(mediator, job => executed = job);

        await controller.ExecuteImportJob(DepositId, job, TestContext.Current.CancellationToken);

        executed.Should().NotBeNull();
        executed!.Infected.Should().BeNull();
        // Nothing infected: the acknowledgements aren't read at all.
        A.CallTo(() => mediator.Send(A<GetInfectedFileAcknowledgements>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Diff_Reference_Is_Checked_The_Same_Way_From_The_Generated_Diff()
    {
        const string path = "/deposits/" + DepositId + "/importjobs";
        var acknowledgements = new List<InfectedFile>();
        var mediator = Mediator();
        A.CallTo(() => mediator.Send(A<GetDiffImportJob>._, A<CancellationToken>._)).ReturnsLazily(() =>
        {
            var diff = FullJob();
            diff.Infected = [Infected()];
            return Result.OkNotNull(diff);
        });
        A.CallTo(() => mediator.Send(A<GetInfectedFileAcknowledgements>._, A<CancellationToken>._))
            .ReturnsLazily(() => Result.OkNotNull(acknowledgements.ToList()));
        var controller = Controller(mediator, requestPath: path, urlHelper: UrlHelperReturning(DepositUri + "/importjobs/diff"));
        ImportJob Reference() => new() { Id = new Uri("https://preservation.test" + path + "/diff") };

        var refused = await controller.ExecuteImportJob(DepositId, Reference(), TestContext.Current.CancellationToken);
        Refused(refused).Should().Contain("objects/eicar.com");
        Executed(mediator).MustNotHaveHappened();

        acknowledgements.Add(Acknowledgement());
        await controller.ExecuteImportJob(DepositId, Reference(), TestContext.Current.CancellationToken);
        Executed(mediator).MustHaveHappened();
        // The diff already worked out what is infected from the deposit: no second read.
        A.CallTo(() => mediator.Send(A<GetInfectedBinaries>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task The_Diff_Shows_Who_Has_Acknowledged_Each_Infected_File()
    {
        var diff = FullJob();
        diff.Infected = [Infected(), Infected("objects/second.exe")];
        var mediator = MediatorWith([], Acknowledgement());
        A.CallTo(() => mediator.Send(A<GetDiffImportJob>._, A<CancellationToken>._)).Returns(Result.OkNotNull(diff));
        var controller = Controller(mediator, urlHelper: UrlHelperReturning(DepositUri + "/importjobs/diff"));

        var result = await controller.GetDiffImportJob(DepositId);

        var shown = result.Should().BeOfType<OkObjectResult>().Which.Value.Should().BeOfType<ImportJob>().Subject;
        shown.Infected.Should().HaveCount(2);
        shown.Infected![0].AcknowledgedBy.Should().Be(Alice);
        shown.Infected[0].Acknowledged.Should().Be(When);
        shown.Infected[1].AcknowledgedBy.Should().BeNull();
        shown.Infected[1].Acknowledged.Should().BeNull();
    }

    [Fact]
    public void The_Refusal_Names_At_Most_Ten_Files()
    {
        var many = Enumerable.Range(1, 13).Select(i => new InfectedFile { Path = $"objects/{i}.bin", VirusFound = "X" }).ToList();

        var message = ImportJobsController.InfectedRefusal(many, many);

        message.Should().Contain("13 file(s)").And.Contain("objects/10.bin (X), and 3 more").And.NotContain("objects/11.bin");
    }

    [Fact]
    public void Nothing_Unacknowledged_Is_No_Refusal()
    {
        ImportJobsController.InfectedRefusal([Infected()], []).Should().BeNull();
        ImportJobsController.InfectedRefusal(null, []).Should().BeNull();
    }
}
