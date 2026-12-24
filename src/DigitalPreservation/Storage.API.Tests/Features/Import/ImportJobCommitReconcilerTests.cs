using System.Net;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Storage;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;
using Storage.API.Fedora.Vocab;
using Storage.API.Features.Import;

namespace Storage.API.Tests.Features.Import;

/// <summary>
/// Issue #444: a job whose importer died during the commit is reconciled from Fedora and S3 once the
/// transaction has finished, instead of being failed while its Archival Group has a new version.
/// </summary>
public class ImportJobCommitReconcilerTests
{
    private const string ArchivalGroupPath = "cc/thing";
    private static readonly Uri ArchivalGroupUri = new("https://storage.test/repository/" + ArchivalGroupPath);
    private static readonly Uri FedoraRoot = new("https://fedora.test/fcrepo/rest/");
    private static readonly Uri TxLocation = new("https://fedora.test/fcrepo/rest/fcr:tx/abc");

    private readonly IImportJobResultStore store = A.Fake<IImportJobResultStore>();
    private readonly IFedoraClient fedoraClient = A.Fake<IFedoraClient>();
    private ImportJobResult? saved;

    public ImportJobCommitReconcilerTests()
    {
        ImportFakes.FedoraAgreesWithS3(fedoraClient);
        A.CallTo(() => store.SaveReconciledImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._))
            .ReturnsLazily((string _, ImportJobResult result, CancellationToken _) =>
            {
                saved = result;
                return Result.OkNotNull(true);
            });
    }

    private ImportJobCommitReconciler CreateReconciler(int giveUpMinutes = 12 * 60, int transactionCheckSeconds = 60, Uri? fedoraRoot = null) => new(
        store, fedoraClient, Options.Create(new ImportJobOptions
        {
            CommitReconcileGiveUpMinutes = giveUpMinutes,
            CommitReconcileTransactionCheckSeconds = transactionCheckSeconds
        }),
        Options.Create(new FedoraOptions
        {
            Root = fedoraRoot ?? FedoraRoot, AdminUser = "", AdminPassword = "", Bucket = "", OcflS3Prefix = ""
        }),
        NullLogger<ImportJobCommitReconciler>.Instance, (_, _) => Task.CompletedTask);

    private void GivenAStaleCommittingJob(bool isUpdate = true, DateTime? commitStarted = null, Action<ImportJobResult>? changes = null,
        Uri? commitTransaction = null)
    {
        var result = new ImportJobResult
        {
            Id = new Uri("https://storage.test/import/results/job-1"),
            ImportJob = new Uri("https://storage.test/import/job-1"),
            ArchivalGroup = ArchivalGroupUri,
            Status = ImportJobStates.Running,
            SourceVersion = isUpdate ? "v1" : null
        };
        changes?.Invoke(result);
        var job = new StaleCommittingJob("job-1",
            new ImportJob { ArchivalGroup = ArchivalGroupUri, IsUpdate = isUpdate },
            result, commitStarted ?? DateTime.UtcNow.AddMinutes(-15), commitTransaction ?? TxLocation);
        A.CallTo(() => store.GetStaleCommittingJobs(A<CancellationToken>._)).Returns(Result.OkNotNull(new List<StaleCommittingJob> { job }));
    }

    private void GivenTheTransactionAnswers(HttpStatusCode status) =>
        A.CallTo(() => fedoraClient.GetTransactionHttpStatus(
                A<Transaction>.That.Matches(t => t.Location == TxLocation), A<CancellationToken>._))
            .Returns(status);

    /// <summary>The GET of a transaction past its expiry blocks until the commit ends: here, never.</summary>
    private void GivenTheTransactionNeverAnswers() =>
        A.CallTo(() => fedoraClient.GetTransactionHttpStatus(A<Transaction>._, A<CancellationToken>._))
            .ReturnsLazily(async (Transaction _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return HttpStatusCode.NoContent;
            });

    private void GivenS3Shows(string version) =>
        A.CallTo(() => fedoraClient.GetArchivalGroupVersion(ArchivalGroupPath, null))
            .Returns(Result.OkNotNull(new ObjectVersion { OcflVersion = version, MementoTimestamp = "t", MementoDateTime = DateTime.UtcNow }));

    [Fact]
    public async Task A_Commit_That_Landed_Is_Recorded_Completed_With_Its_New_Version()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");

        var reconciled = await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        reconciled.Value.Should().Be(1);
        saved!.Status.Should().Be(ImportJobStates.Completed);
        saved.NewVersion.Should().Be("v2");
        saved.Errors.Should().BeNullOrEmpty();
    }

    [Fact]
    public async Task A_Create_That_Landed_Is_Recorded_Completed()
    {
        GivenAStaleCommittingJob(isUpdate: false);
        GivenTheTransactionAnswers(HttpStatusCode.Gone);
        GivenS3Shows("v1");

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.Completed);
        saved.NewVersion.Should().Be("v1");
    }

    [Fact]
    public async Task A_Transaction_Still_Committing_Is_Left_For_The_Next_Sweep()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NoContent);

        var reconciled = await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        reconciled.Value.Should().Be(0);
        A.CallTo(() => store.SaveReconciledImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._)).MustNotHaveHappened();
        A.CallTo(() => fedoraClient.GetArchivalGroupVersion(A<string?>._, A<Transaction?>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Transaction_That_Cannot_Be_Asked_About_Is_Left_For_The_Next_Sweep()
    {
        GivenAStaleCommittingJob();
        A.CallTo(() => fedoraClient.GetTransactionHttpStatus(A<Transaction>._, A<CancellationToken>._)).Throws(new HttpRequestException("timeout"));

        var reconciled = await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        reconciled.Value.Should().Be(0);
        A.CallTo(() => store.SaveReconciledImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Transaction_Still_Committing_After_The_Give_Up_Time_Is_Recorded_As_Unconfirmed()
    {
        GivenAStaleCommittingJob(commitStarted: DateTime.UtcNow.AddHours(-3));
        GivenTheTransactionAnswers(HttpStatusCode.NoContent);

        await CreateReconciler(giveUpMinutes: 120).ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.Errors!.Last().Message.Should().Contain("could not be confirmed").And.Contain("wedged-archival-group.md");
    }

    [Fact]
    public async Task A_Commit_That_Did_Not_Happen_Is_Recorded_With_Errors()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v1");

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.NewVersion.Should().BeNull("the job produced no version (issue #584)");
        saved.Errors!.Last().Message.Should().Contain("did not happen");
    }

    [Fact]
    public async Task A_Commit_S3_Has_But_Fedora_Does_Not_Is_Recorded_With_Errors_Pointing_At_The_Runbook()
    {
        GivenAStaleCommittingJob(changes: r =>
            r.BinariesAdded.Add(new Binary { Id = new Uri(ArchivalGroupUri + "/objects/a.txt"), Name = "a.txt" }));
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetResourceType("cc/thing/objects/a.txt", null))
            .Returns(Result.Fail<string?>(ErrorCodes.NotFound, "not found"));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.NewVersion.Should().BeNull("a job that ends completedWithErrors has no new version (issue #584)");
        saved.Errors!.Last().Message.Should().Contain("cc/thing/objects/a.txt").And.Contain("S3 shows version v2").And.Contain("wedged-archival-group.md");
    }

    [Fact]
    public async Task A_Deletion_Fedora_Already_Has_Agrees()
    {
        GivenAStaleCommittingJob(changes: r =>
            r.BinariesDeleted.Add(new Binary { Id = new Uri(ArchivalGroupUri + "/objects/old.txt"), Name = "old.txt" }));
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetResourceType("cc/thing/objects/old.txt", null))
            .Returns(Result.OkNotNull<string?>(RepositoryTypes.Tombstone));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.Completed);
    }

    [Fact]
    public async Task A_Job_Whose_Runner_Came_Back_Is_Not_Counted()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => store.SaveReconciledImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._))
            .Returns(Result.OkNotNull(false));

        var reconciled = await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        reconciled.Value.Should().Be(0);
    }

    [Fact]
    public async Task A_Transaction_That_Does_Not_Answer_In_Time_Is_Still_Committing_And_Left_For_The_Next_Sweep()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionNeverAnswers();

        var reconciled = await CreateReconciler(transactionCheckSeconds: 1).ReconcileStaleCommits(CancellationToken.None);

        reconciled.Value.Should().Be(0);
        A.CallTo(() => store.SaveReconciledImportJobResult(A<string>._, A<ImportJobResult>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Transaction_That_Never_Answers_Still_Reaches_The_Give_Up_Time()
    {
        GivenAStaleCommittingJob(commitStarted: DateTime.UtcNow.AddHours(-3));
        GivenTheTransactionNeverAnswers();

        await CreateReconciler(giveUpMinutes: 120, transactionCheckSeconds: 1).ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.Errors!.Last().Message.Should().Contain("could not be confirmed");
    }

    public static TheoryData<string> FedoraReadFailures => new()
    {
        "500 from Fedora",
        "502 Bad Gateway from the load balancer",
        "connection refused",
        "json"
    };

    private static Exception FedoraFailure(string kind) => kind == "json"
        ? new System.Text.Json.JsonException("an HTML error page isn't JSON")
        : new HttpRequestException(kind);

    [Theory]
    [MemberData(nameof(FedoraReadFailures))]
    public async Task A_Commit_S3_Shows_Is_Never_Recorded_As_Not_Happening_When_Fedora_Cannot_Be_Read(string failure)
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetFedoraVersionCount(A<string?>._)).Throws(FedoraFailure(failure));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.NewVersion.Should().BeNull("a job that ends completedWithErrors has no new version (issue #584)");
        saved.Errors!.Last().Message.Should().Contain("Fedora couldn't be read")
            .And.Contain("S3 shows version v2", "the message is what says the version exists")
            .And.Contain("wedged-archival-group.md")
            .And.NotContain("did not happen");
    }

    [Fact]
    public async Task A_Resource_Probe_That_Throws_Counts_As_A_Disagreement()
    {
        GivenAStaleCommittingJob(changes: r =>
            r.BinariesAdded.Add(new Binary { Id = new Uri(ArchivalGroupUri + "/objects/a.txt"), Name = "a.txt" }));
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetResourceType("cc/thing/objects/a.txt", null))
            .Throws(new HttpRequestException("503 Service Unavailable"));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.Errors!.Last().Message.Should().Contain("Fedora couldn't be read").And.NotContain("did not happen");
    }

    [Theory]
    [InlineData("New name", ImportJobStates.Completed)]
    [InlineData("Old name", ImportJobStates.CompletedWithErrors)]
    public async Task A_Rename_Only_Job_Is_Checked_Against_The_Name_Fedora_Has(string nameInFedora, string expectedStatus)
    {
        var id = new Uri(ArchivalGroupUri + "/objects/folder");
        GivenAStaleCommittingJob(changes: r => r.ContainersRenamed.Add(new Container { Id = id, Name = "New name" }));
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetResourceLightweight("cc/thing/objects/folder", null, null))
            .Returns(Result.Ok<PreservedResource?>(new Container { Id = id, Name = nameInFedora }));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(expectedStatus);
    }

    [Theory]
    [InlineData("abc123", ImportJobStates.Completed)]
    [InlineData("old999", ImportJobStates.CompletedWithErrors)]
    public async Task A_Patch_Only_Job_Is_Checked_Against_The_Digest_Fedora_Has(string digestInFedora, string expectedStatus)
    {
        var id = new Uri(ArchivalGroupUri + "/objects/a.txt");
        GivenAStaleCommittingJob(changes: r => r.BinariesPatched.Add(new Binary { Id = id, Name = "a.txt", Digest = "ABC123" }));
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v2");
        A.CallTo(() => fedoraClient.GetResourceLightweight("cc/thing/objects/a.txt", null, null))
            .Returns(Result.Ok<PreservedResource?>(new Binary { Id = id, Name = "a.txt", Digest = digestInFedora }));

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(expectedStatus);
    }

    [Fact]
    public async Task A_Commit_That_Did_Not_Happen_Points_At_Runbook_State_1()
    {
        GivenAStaleCommittingJob();
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        GivenS3Shows("v1");

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Errors!.Last().Message.Should().Contain("wedged-archival-group.md, state 1");
    }

    /// <summary>
    /// A create cut short during its upload leaves a half-created object (state 2), not an orphaned
    /// version, and creating the group again fails with a 500, not a 409 (#447).
    /// </summary>
    [Fact]
    public async Task A_Create_That_Did_Not_Happen_Points_At_Runbook_State_2()
    {
        GivenAStaleCommittingJob(isUpdate: false);
        GivenTheTransactionAnswers(HttpStatusCode.NotFound);
        A.CallTo(() => fedoraClient.GetArchivalGroupVersion(ArchivalGroupPath, null))
            .Throws(new Amazon.S3.AmazonS3Exception("Not Found") { StatusCode = HttpStatusCode.NotFound });

        await CreateReconciler().ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.CompletedWithErrors);
        saved.Errors!.Last().Message.Should().Contain("did not happen")
            .And.Contain("wedged-archival-group.md, state 2")
            .And.NotContain("state 1");
    }

    /// <summary>
    /// #440: a commit recorded while the Storage API reached Fedora on its public name is asked about
    /// on the internal name the importer now uses, which is the only one sure to reach Fedora.
    /// </summary>
    [Fact]
    public async Task A_Transaction_Recorded_On_An_Old_Fedora_Host_Is_Asked_About_On_The_Current_Root()
    {
        var internalRoot = new Uri("http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/");
        GivenAStaleCommittingJob(commitTransaction: new Uri("https://fedora-dev.dlip.digirati.io/fcrepo/rest/fcr:tx/2ce783fc-389d"));
        A.CallTo(() => fedoraClient.GetTransactionHttpStatus(
                A<Transaction>.That.Matches(t => t.Location == new Uri("http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/fcr:tx/2ce783fc-389d")),
                A<CancellationToken>._))
            .Returns(HttpStatusCode.NotFound);
        GivenS3Shows("v2");

        await CreateReconciler(fedoraRoot: internalRoot).ReconcileStaleCommits(CancellationToken.None);

        saved!.Status.Should().Be(ImportJobStates.Completed);
        saved.NewVersion.Should().Be("v2");
    }

    /// <summary>
    /// The give-up message names the transaction URI that was asked, on the current root, not the
    /// recorded one with the old host (#540 review).
    /// </summary>
    [Fact]
    public async Task The_Give_Up_Message_Names_The_Transaction_On_The_Current_Root()
    {
        var internalRoot = new Uri("http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/");
        GivenAStaleCommittingJob(commitStarted: DateTime.UtcNow.AddHours(-3),
            commitTransaction: new Uri("https://fedora-dev.dlip.digirati.io/fcrepo/rest/fcr:tx/2ce783fc-389d"));
        A.CallTo(() => fedoraClient.GetTransactionHttpStatus(A<Transaction>._, A<CancellationToken>._))
            .Returns(HttpStatusCode.NoContent);

        await CreateReconciler(giveUpMinutes: 120, fedoraRoot: internalRoot).ReconcileStaleCommits(CancellationToken.None);

        saved!.Errors!.Last().Message.Should()
            .Contain("http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/fcr:tx/2ce783fc-389d")
            .And.NotContain("https://fedora-dev.dlip.digirati.io");
    }

    [Theory]
    [InlineData("https://fedora-dev.dlip.digirati.io/fcrepo/rest/fcr:tx/abc", "http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/", "http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/fcr:tx/abc")]
    [InlineData("http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/fcr:tx/abc", "http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/", "http://fedora-dev.internal.dlip.digirati.io/fcrepo/rest/fcr:tx/abc")]
    [InlineData("https://fedora.test/fcrepo/rest/fcr:tx/abc", "http://fedora.internal/fcrepo/rest", "http://fedora.internal/fcrepo/rest/fcr:tx/abc")]
    [InlineData("https://fedora.test/fcrepo/rest/some/resource", "http://fedora.internal/fcrepo/rest/", "https://fedora.test/fcrepo/rest/some/resource")]
    [InlineData("https://fedora.test/fcrepo/rest/fcr:tx/", "http://fedora.internal/fcrepo/rest/", "https://fedora.test/fcrepo/rest/fcr:tx/")]
    public void CurrentTransactionUri_Rebuilds_A_Transaction_On_The_Current_Root(string recorded, string root, string expected)
    {
        ImportJobCommitReconciler.CurrentTransactionUri(new Uri(recorded), new Uri(root))
            .Should().Be(new Uri(expected));
    }
}
