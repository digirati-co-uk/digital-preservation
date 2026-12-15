using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Storage.API.Data;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;
using Storage.API.Features.Import;
using Storage.API.Features.Import.Data;
using Storage.API.Tests.TestingInfrastructure;

namespace Storage.API.Tests.Features.Import;

/// <summary>
/// Issues #446 and #461: before a job opens its Fedora transaction it reserves its staging estimate
/// against a budget, and claims itself, in one step under an advisory lock. Real Postgres, because the
/// lock and the SQL are what's under test. Each test starts by ending every job earlier tests left
/// holding or waiting for staging, so the budget arithmetic is only this test's.
/// </summary>
[Collection(DatabaseCollection.CollectionName)]
public class ImportJobStagingAdmissionTests(DatabaseFixture fixture)
{
    private static readonly Converters TestStorageConverters = new(
        Options.Create(new FedoraOptions
        {
            Root = new Uri("https://fedora.test/fcrepo/rest/"),
            AdminUser = "admin",
            AdminPassword = "admin",
            Bucket = "fedora-bucket",
            OcflS3Prefix = ""
        }),
        Options.Create(new ConverterOptions { StorageRoot = new Uri("https://storage.test/repository/") }));

    private static ImportJobResultStore CreateStore(StorageContext dbContext) => new(
        dbContext, NullLogger<ImportJobResultStore>.Instance, Options.Create(new ImportJobOptions()), TestStorageConverters);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task EndOtherStagingJobs()
    {
        await using var dbContext = fixture.CreateNewStorageContext();
        await dbContext.Database.ExecuteSqlRawAsync("""
            UPDATE import_jobs SET active = false
            WHERE active AND (staging_reserved_bytes IS NOT NULL OR staging_waiting_since IS NOT NULL)
            """, Ct);
    }

    /// <summary>A queued job, as QueueImportJob leaves it: active, no heartbeat.</summary>
    private async Task<string> QueuedJob()
    {
        var id = $"staging-{Guid.NewGuid()}";
        await using var dbContext = fixture.CreateNewStorageContext();
        var saved = await CreateStore(dbContext).SaveImportJob(id,
            new ImportJob { ArchivalGroup = new Uri($"https://storage.test/repository/cc/{Guid.NewGuid()}") }, Ct);
        saved.Success.Should().BeTrue();
        return id;
    }

    private async Task<StagingAdmissionResult> Admit(string id, long estimate, long? budget)
    {
        await using var dbContext = fixture.CreateNewStorageContext();
        var result = await CreateStore(dbContext).TryAdmit(id, estimate, budget, Ct);
        result.Success.Should().BeTrue(result.ErrorMessage);
        return result.Value!;
    }

    private async Task End(string id)
    {
        await using var dbContext = fixture.CreateNewStorageContext();
        await dbContext.ImportJobs.Where(ij => ij.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(ij => ij.Active, false), Ct);
    }

    private async Task<Storage.API.Data.Entities.ImportJob> Row(string id)
    {
        await using var dbContext = fixture.CreateNewStorageContext();
        return await dbContext.ImportJobs.AsNoTracking().SingleAsync(ij => ij.Id == id, Ct);
    }

    [Fact]
    public async Task A_Job_That_Fits_Is_Admitted_With_Its_Reservation_And_First_Heartbeat()
    {
        await EndOtherStagingJobs();
        var job = await QueuedJob();

        (await Admit(job, 300, 1_000)).Outcome.Should().Be(StagingAdmission.Admitted);

        var row = await Row(job);
        row.StagingReservedBytes.Should().Be(300);
        row.StagingReservedAt.Should().NotBeNull();
        row.LastHeartbeat.Should().NotBeNull();
        row.StagingWaitingSince.Should().BeNull();
    }

    [Fact]
    public async Task A_Second_Delivery_Of_An_Admitted_Job_Is_Not_Claimable()
    {
        await EndOtherStagingJobs();
        var job = await QueuedJob();
        await Admit(job, 300, 1_000);

        (await Admit(job, 300, 1_000)).Outcome.Should().Be(StagingAdmission.NotClaimable);
    }

    [Fact]
    public async Task An_Ended_Job_Is_Not_Claimable()
    {
        await EndOtherStagingJobs();
        var job = await QueuedJob();
        await End(job);

        (await Admit(job, 300, 1_000)).Outcome.Should().Be(StagingAdmission.NotClaimable);
    }

    [Fact]
    public async Task A_Job_That_Does_Not_Fit_Waits_Without_A_Reservation_Or_Heartbeat()
    {
        await EndOtherStagingJobs();
        var running = await QueuedJob();
        await Admit(running, 700, 1_000);
        var waiting = await QueuedJob();

        var admission = await Admit(waiting, 400, 1_000);

        admission.Outcome.Should().Be(StagingAdmission.WaitForStaging);
        admission.ReservedByOthersBytes.Should().Be(700);
        var row = await Row(waiting);
        row.StagingWaitingSince.Should().NotBeNull();
        row.StagingReservedBytes.Should().BeNull();
        row.LastHeartbeat.Should().BeNull("a waiting job must not look started, or the reaper would reap it");
    }

    [Fact]
    public async Task Ending_A_Job_Releases_Its_Reservation()
    {
        await EndOtherStagingJobs();
        var running = await QueuedJob();
        await Admit(running, 700, 1_000);
        var waiting = await QueuedJob();
        (await Admit(waiting, 400, 1_000)).Outcome.Should().Be(StagingAdmission.WaitForStaging);

        await End(running);

        (await Admit(waiting, 400, 1_000)).Outcome.Should().Be(StagingAdmission.Admitted);
        (await Row(waiting)).StagingWaitingSince.Should().BeNull();
    }

    [Fact]
    public async Task An_Older_Waiting_Job_Goes_First_Even_If_A_Newer_One_Would_Fit()
    {
        await EndOtherStagingJobs();
        var running = await QueuedJob();
        await Admit(running, 900, 1_000);
        var older = await QueuedJob();
        var newer = await QueuedJob();
        (await Admit(older, 500, 1_000)).Outcome.Should().Be(StagingAdmission.WaitForStaging);

        var newerFirstTry = await Admit(newer, 50, 1_000);
        newerFirstTry.Outcome.Should().Be(StagingAdmission.WaitForStaging, "50 would fit, but an older job is waiting");
        newerFirstTry.OlderJobWaiting.Should().BeTrue();

        await End(running);
        (await Admit(newer, 50, 1_000)).Outcome.Should().Be(StagingAdmission.WaitForStaging, "the older job still hasn't been tried");
        (await Admit(older, 500, 1_000)).Outcome.Should().Be(StagingAdmission.Admitted);
        (await Admit(newer, 50, 1_000)).Outcome.Should().Be(StagingAdmission.Admitted);
    }

    [Fact]
    public async Task Without_A_Budget_Every_Job_Is_Admitted_And_Claimed()
    {
        await EndOtherStagingJobs();
        var big = await QueuedJob();
        await Admit(big, 5_000_000_000_000, null);
        var job = await QueuedJob();

        (await Admit(job, 5_000_000_000_000, null)).Outcome.Should().Be(StagingAdmission.Admitted);
        (await Admit(job, 5_000_000_000_000, null)).Outcome.Should().Be(StagingAdmission.NotClaimable);
    }

    [Fact]
    public async Task Two_Importers_Admitting_At_Once_Never_Overbook_The_Budget()
    {
        // Each pair of jobs only has room for one. Without the advisory lock, read committed lets both
        // admissions see the room; repeated so an unlucky interleaving would show up.
        for (var round = 0; round < 10; round++)
        {
            await EndOtherStagingJobs();
            var first = await QueuedJob();
            var second = await QueuedJob();

            var outcomes = await Task.WhenAll(
                Task.Run(() => Admit(first, 600, 1_000), Ct),
                Task.Run(() => Admit(second, 600, 1_000), Ct));

            outcomes.Count(o => o.Outcome == StagingAdmission.Admitted).Should().Be(1, $"round {round}");
            outcomes.Count(o => o.Outcome == StagingAdmission.WaitForStaging).Should().Be(1, $"round {round}");
        }
    }

    [Fact]
    public async Task Two_Deliveries_Of_One_Job_At_Once_Claim_It_Only_Once()
    {
        for (var round = 0; round < 10; round++)
        {
            await EndOtherStagingJobs();
            var job = await QueuedJob();

            var outcomes = await Task.WhenAll(
                Task.Run(() => Admit(job, 100, null), Ct),
                Task.Run(() => Admit(job, 100, null), Ct));

            outcomes.Count(o => o.Outcome == StagingAdmission.Admitted).Should().Be(1, $"round {round}");
            outcomes.Count(o => o.Outcome == StagingAdmission.NotClaimable).Should().Be(1, $"round {round}");
        }
    }

    [Fact]
    public async Task A_Job_Left_Waiting_Too_Long_Is_Taken_Once_For_Requeuing()
    {
        await EndOtherStagingJobs();
        var running = await QueuedJob();
        await Admit(running, 900, 1_000);
        var stale = await QueuedJob();
        var recent = await QueuedJob();
        await Admit(stale, 500, 1_000);
        await Admit(recent, 500, 1_000);
        await using (var dbContext = fixture.CreateNewStorageContext())
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE import_jobs SET staging_waiting_since = now() - interval '20 minutes' WHERE id = {stale}", Ct);
        }

        await using var context = fixture.CreateNewStorageContext();
        var store = CreateStore(context);
        var taken = await store.TakeStaleStagingWaits(TimeSpan.FromMinutes(10), Ct);
        var takenAgain = await store.TakeStaleStagingWaits(TimeSpan.FromMinutes(10), Ct);

        taken.Value.Should().Equal(stale);
        takenAgain.Value.Should().BeEmpty("it was marked as just checked");
        (await Row(stale)).LastHeartbeat.Should().BeNull();
    }

    [Fact]
    public async Task A_Job_Still_Being_Retried_Is_Not_Taken_However_Long_It_Has_Waited()
    {
        // Its own re-sends are still arriving, so it hasn't lost its message: the sweep must leave it,
        // or a long wait gathers a new message chain every sweep (#569 review).
        await EndOtherStagingJobs();
        var running = await QueuedJob();
        await Admit(running, 900, 1_000);
        var waiting = await QueuedJob();
        await Admit(waiting, 500, 1_000);
        await using (var dbContext = fixture.CreateNewStorageContext())
        {
            await dbContext.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE import_jobs SET staging_waiting_since = now() - interval '20 minutes' WHERE id = {waiting}", Ct);
        }

        (await Admit(waiting, 500, 1_000)).Outcome.Should().Be(StagingAdmission.WaitForStaging, "a re-send arrives and is refused again");

        await using var context = fixture.CreateNewStorageContext();
        (await CreateStore(context).TakeStaleStagingWaits(TimeSpan.FromMinutes(10), Ct)).Value.Should().BeEmpty();
    }
}

public class StagingEstimateTests
{
    [Fact]
    public void Counts_Every_Byte_Added_Or_Patched_And_An_Allowance_For_Every_Resource_Touched()
    {
        var group = "https://storage.test/repository/cc/thing";
        var importJob = new ImportJob
        {
            ArchivalGroup = new Uri(group),
            ContainersToAdd = [new Container { Id = new Uri(group + "/objects") }],
            BinariesToAdd =
            [
                new Binary { Id = new Uri(group + "/objects/a"), Size = 1_000 },
                new Binary { Id = new Uri(group + "/objects/b"), Size = 2_000 }
            ],
            BinariesToPatch = [new Binary { Id = new Uri(group + "/mets.xml"), Size = 500 }],
            BinariesToDelete = [new Binary { Id = new Uri(group + "/objects/old") }]
        };

        StagingEstimate.Bytes(importJob, 10).Should().Be(1_000 + 2_000 + 500 + 5 * 10);
    }

    [Fact]
    public void An_Empty_Job_Stages_Nothing()
    {
        StagingEstimate.Bytes(new ImportJob { ArchivalGroup = new Uri("https://storage.test/repository/cc/x") }, 65_536)
            .Should().Be(0);
    }
}
