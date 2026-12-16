using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Storage;
using FakeItEasy;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Storage.API.Features.Import;
using Storage.API.Features.Import.Requests;
using Storage.API.Features.Repository.Requests;

namespace Storage.API.Tests.Features.Import;

/// <summary>
/// The runner must leave the stored result in a terminal, inactive state whatever happens after
/// dequeue: an active result answers 409 to every later job for that Archival Group, and the queue
/// message is already deleted, so nothing will come back to finish it.
/// </summary>
public class ImportJobRunnerTests
{
    private const string JobId = "job-1";
    private static readonly Uri BadGroup = new("https://storage.test/repository/cc/a%2Fb");
    private static readonly Uri GoodGroup = new("https://storage.test/repository/cc/thing");
    private static readonly IOptions<ImportJobOptions> DefaultImportJobOptions = Options.Create(new ImportJobOptions());

    [Fact]
    public async Task A_Job_Refused_By_Validation_Is_Saved_Inactive_Without_Asking_Fedora_For_The_Refused_Path()
    {
        // A job stored before the path rule existed: the executor now refuses it (CompletedWithErrors)
        // and the runner must not then hand the same refused path to GetResourceFromFedora, which throws.
        var mediator = A.Fake<IMediator>();
        var store = Store(BadGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = BadGroup,
                Status = ImportJobStates.CompletedWithErrors
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Throws(new ArgumentException("would have thrown on the path"));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r => r.Status == ImportJobStates.CompletedWithErrors),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Job_Whose_Executor_Throws_Is_Saved_Inactive_With_The_Error()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("boom"));

        var act = () => Runner(mediator, store).Execute(JobId, default);

        await act.Should().NotThrowAsync();
        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r =>
                    r.Status == ImportJobStates.CompletedWithErrors
                    && r.DateFinished != null
                    && r.Errors != null && r.Errors.Any(e => e.Message!.Contains("boom"))),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Job_Whose_Version_Fetch_Throws_Is_Still_Saved_Inactive()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.Completed
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Throws(new HttpRequestException("fedora away"));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId, A<ImportJobResult>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// Issue #350: RecordNewVersion used to only log when the group could not be read at all, and
    /// never checked whether the version it did read had actually moved on - so a job that reported
    /// success without ever really committing (a transaction Fedora's own expiry rolled back, for
    /// one) was recorded as a plain, unqualified success.
    /// </summary>
    [Fact]
    public async Task A_Successful_Job_Whose_Version_Did_Not_Change_Is_Recorded_As_An_Error()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.Completed,
                SourceVersion = "v1"
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull<PreservedResource?>(new ArchivalGroup
            {
                Id = GoodGroup,
                Version = new ObjectVersion { OcflVersion = "v1", MementoTimestamp = "t", MementoDateTime = DateTime.UtcNow }
            }));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r =>
                    r.Status == ImportJobStates.CompletedWithErrors
                    && r.NewVersion == "v1"
                    && r.Errors != null && r.Errors.Any(e => e.Message!.Contains("version did not change"))),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// Issue #383 review point 4: ExecuteImportJobHandler's FailEarly returns a Result-level success
    /// (so executeResult.Success is true, and RecordNewVersion still runs and still records
    /// NewVersion) even for a rolled-back failure - whose Status is already CompletedWithErrors.
    /// The previous version ran the "did the version actually move" check regardless of status, so
    /// every rolled-back update and every failed create also got a second, misleading
    /// "reported success, but..." error appended on top of its real one.
    /// </summary>
    [Fact]
    public async Task A_Failed_Job_With_An_Unchanged_Version_Is_Not_Flagged_As_A_False_Success()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.CompletedWithErrors,
                SourceVersion = "v1",
                Errors = [new Error { Message = "(TX) Fedora transaction commit returned HTTP status 409 (Conflict)" }]
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull<PreservedResource?>(new ArchivalGroup
            {
                Id = GoodGroup,
                Version = new ObjectVersion { OcflVersion = "v1", MementoTimestamp = "t", MementoDateTime = DateTime.UtcNow }
            }));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r =>
                    r.Status == ImportJobStates.CompletedWithErrors
                    && r.NewVersion == "v1"
                    && r.Errors != null
                    && r.Errors.Count(e => e.Message!.Contains("version did not change")) == 0),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// Issue #571: a failed create has no group to read back. Its result keeps its own error and
    /// isn't also told it "reported success, but its new version could not be established".
    /// </summary>
    [Fact]
    public async Task A_Failed_Create_Whose_Group_Does_Not_Exist_Keeps_Only_Its_Own_Error()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.CompletedWithErrors,
                SourceVersion = null,
                Errors = [new Error { Message = "Conflict: PUT cc/thing/objects/a.tif failed; Checksum mismatch" }]
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Returns(Result.Fail<PreservedResource>(ErrorCodes.NotFound, ""));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r =>
                    r.Status == ImportJobStates.CompletedWithErrors
                    && r.Errors != null
                    && r.Errors.Length == 1
                    && r.Errors[0].Message!.Contains("Checksum mismatch")),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// Issue #350, unchanged by #571: a job that reported success but whose group can't be read
    /// back must not stand as a silent success.
    /// </summary>
    [Fact]
    public async Task A_Successful_Job_Whose_Group_Cannot_Be_Read_Back_Is_Recorded_As_An_Error()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.Completed
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Returns(Result.Fail<PreservedResource>(ErrorCodes.NotFound, ""));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r =>
                    r.Status == ImportJobStates.CompletedWithErrors
                    && r.Errors != null
                    && r.Errors.Any(e => e.Message!.Contains("could not be established"))),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    /// <summary>
    /// The new-group case has no SourceVersion to compare against - any version at all confirms
    /// the create landed, so this must not be flagged as the "version did not change" error.
    /// </summary>
    [Fact]
    public async Task A_Successful_Job_For_A_New_Group_With_No_Source_Version_Is_Not_Flagged()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = GoodGroup,
                Status = ImportJobStates.Completed,
                SourceVersion = null
            }));
        A.CallTo(() => mediator.Send(A<GetResourceFromFedora>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull<PreservedResource?>(new ArchivalGroup
            {
                Id = GoodGroup,
                Version = new ObjectVersion { OcflVersion = "v1", MementoTimestamp = "t", MementoDateTime = DateTime.UtcNow }
            }));

        await Runner(mediator, store).Execute(JobId, TestContext.Current.CancellationToken);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r => r.Status == ImportJobStates.Completed),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Job_Bigger_Than_The_Whole_Staging_Budget_Is_Failed_Without_Being_Admitted_Or_Run()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup, new ImportJob
        {
            ArchivalGroup = GoodGroup,
            BinariesToAdd = [new Binary { Id = new Uri(GoodGroup + "/big.bin"), Size = 2_000 }]
        });
        var queue = A.Fake<IImportJobQueue>();
        var options = Options.Create(new ImportJobOptions { StagingBudgetBytes = 1_000, StagingAllowancePerResourceBytes = 0 });

        await Runner(mediator, store, queue, options).Execute(JobId, CancellationToken.None);

        A.CallTo(() => store.SaveFinalImportJobResult(JobId,
                A<ImportJobResult>.That.Matches(r => r.Status == ImportJobStates.CompletedWithErrors
                                                     && r.Errors!.Any(e => e.Message.Contains("staging"))),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => store.TryAdmit(A<string>._, A<long>._, A<long?>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => queue.RequeueRequest(A<string>._, A<TimeSpan>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Job_That_Must_Wait_For_Staging_Is_Requeued_With_The_Delay_And_Not_Run()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => store.TryAdmit(JobId, A<long>._, A<long?>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new StagingAdmissionResult(StagingAdmission.WaitForStaging, 900)));
        var queue = A.Fake<IImportJobQueue>();
        var options = Options.Create(new ImportJobOptions { StagingBudgetBytes = 1_000, StagingWaitDelaySeconds = 120 });

        await Runner(mediator, store, queue, options).Execute(JobId, CancellationToken.None);

        A.CallTo(() => queue.RequeueRequest(JobId, TimeSpan.FromSeconds(120), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => store.Heartbeat(A<string>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => store.SaveFinalImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._))
            .MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Second_Delivery_Of_A_Job_Already_Running_Is_Ignored()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup);
        A.CallTo(() => store.TryAdmit(JobId, A<long>._, A<long?>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new StagingAdmissionResult(StagingAdmission.NotClaimable)));
        var queue = A.Fake<IImportJobQueue>();

        await Runner(mediator, store, queue, DefaultImportJobOptions).Execute(JobId, CancellationToken.None);

        A.CallTo(() => mediator.Send(A<ExecuteImportJob>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => store.SaveFinalImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._))
            .MustNotHaveHappened();
        A.CallTo(() => queue.RequeueRequest(A<string>._, A<TimeSpan>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task Without_A_Budget_The_Job_Is_Still_Admitted_With_Its_Estimate_So_It_Is_Claimed_Once()
    {
        var mediator = A.Fake<IMediator>();
        var store = Store(GoodGroup, new ImportJob
        {
            ArchivalGroup = GoodGroup,
            BinariesToAdd = [new Binary { Id = new Uri(GoodGroup + "/a.bin"), Size = 5_000 }]
        });

        await Runner(mediator, store, A.Fake<IImportJobQueue>(), DefaultImportJobOptions).Execute(JobId, CancellationToken.None);

        A.CallTo(() => store.TryAdmit(JobId, 5_000 + 64 * 1024, null, A<CancellationToken>._)).MustHaveHappenedOnceExactly();
    }

    private static ImportJobRunner Runner(IMediator mediator, IImportJobResultStore store) =>
        Runner(mediator, store, A.Fake<IImportJobQueue>(), DefaultImportJobOptions);

    private static ImportJobRunner Runner(IMediator mediator, IImportJobResultStore store, IImportJobQueue queue,
        IOptions<ImportJobOptions> options) =>
        new(NullLogger<ImportJobRunner>.Instance, mediator, store, ScopeFactoryFor(store), options, queue);

    private static IImportJobResultStore Store(Uri archivalGroup, ImportJob? importJob = null)
    {
        var store = A.Fake<IImportJobResultStore>();
        A.CallTo(() => store.GetImportJob(JobId, A<CancellationToken>._))
            .Returns(Result.OkNotNull<ImportJob?>(importJob ?? new ImportJob { ArchivalGroup = archivalGroup }));
        // Admitted unless a test says otherwise (issues #446 and #461).
        A.CallTo(() => store.TryAdmit(A<string>._, A<long>._, A<long?>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(new StagingAdmissionResult(StagingAdmission.Admitted)));
        A.CallTo(() => store.GetImportJobResult(JobId, A<CancellationToken>._))
            .Returns(Result.OkNotNull<ImportJobResult?>(new ImportJobResult
            {
                Id = new Uri("https://storage.test/import/results/" + JobId), ImportJob = new Uri("https://storage.test/import/" + JobId), ArchivalGroup = archivalGroup,
                Status = ImportJobStates.Waiting
            }));
        A.CallTo(() => store.SaveImportJobResult(A<string>._, A<ImportJobResult>._, A<bool>._, A<bool>._, A<CancellationToken>._))
            .Returns(Result.Ok());
        A.CallTo(() => store.SaveFinalImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._))
            .Returns(Result.Ok(true));
        A.CallTo(() => store.Heartbeat(A<string>._, A<CancellationToken>._))
            .Returns(Result.Ok());
        return store;
    }

    /// <summary>
    /// The runner's heartbeat loop resolves its own IImportJobResultStore from a fresh DI scope
    /// (deliberately: it must not share the job's own DbContext). Faked here to resolve back to the
    /// same fake store these tests already configure, rather than exercising real DI.
    /// </summary>
    private static IServiceScopeFactory ScopeFactoryFor(IImportJobResultStore store)
    {
        var serviceProvider = A.Fake<IServiceProvider>();
        A.CallTo(() => serviceProvider.GetService(typeof(IImportJobResultStore))).Returns(store);

        var scope = A.Fake<IServiceScope>();
        A.CallTo(() => scope.ServiceProvider).Returns(serviceProvider);

        var scopeFactory = A.Fake<IServiceScopeFactory>();
        A.CallTo(() => scopeFactory.CreateScope()).Returns(scope);
        return scopeFactory;
    }
}
