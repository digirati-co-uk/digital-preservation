using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Preservation.API.Features.ImportJobs.Requests;
using Preservation.API.Mutation;
using Preservation.API.Tests.TestingInfrastructure;
using Storage.Client;
using DepositEntity = Preservation.API.Data.Entities.Deposit;
using ImportJobEntity = Preservation.API.Data.Entities.ImportJob;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// Issue #584: a Deposit's versionPreserved is the version that resulted from it, so only a job that
/// succeeded may set it. A failed update used to copy in the Archival Group's unchanged version.
/// </summary>
[Collection(DatabaseCollection.CollectionName)]
public class ImportJobResultDepositVersionTests(DatabaseFixture fixture)
{
    [Fact]
    public async Task A_Completed_Job_Sets_The_Deposits_VersionPreserved()
    {
        var deposit = await FinishJob("vp-ok", ImportJobStates.Completed, newVersion: "v2", alreadyPreserved: null);

        deposit.Status.Should().Be(DepositStates.Preserved);
        deposit.VersionPreserved.Should().Be("v2");
    }

    /// <summary>A Storage API from before the fix can still send a version with a failed job.</summary>
    [Fact]
    public async Task A_Failed_Job_Does_Not_Set_VersionPreserved_Even_When_The_Result_Carries_A_Version()
    {
        var deposit = await FinishJob("vp-fail", ImportJobStates.CompletedWithErrors, newVersion: "v1", alreadyPreserved: null);

        deposit.Status.Should().Be(DepositStates.Error);
        deposit.Active.Should().BeFalse();
        deposit.VersionPreserved.Should().BeNull();
    }

    [Fact]
    public async Task A_Failed_Job_Keeps_The_Version_An_Earlier_Job_From_The_Same_Deposit_Preserved()
    {
        var deposit = await FinishJob("vp-keep", ImportJobStates.CompletedWithErrors, newVersion: null, alreadyPreserved: "v1");

        deposit.Status.Should().Be(DepositStates.Error);
        deposit.VersionPreserved.Should().Be("v1");
    }

    private async Task<DepositEntity> FinishJob(string id, string status, string? newVersion, string? alreadyPreserved)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageResultId = new Uri($"https://storage.test/import/results/{id}");
        var archivalGroup = new Uri($"https://storage.test/repository/cc/{id}");
        await using (var context = fixture.CreateNewPreservationContext())
        {
            context.Deposits.Add(new DepositEntity
            {
                MintedId = id,
                Status = DepositStates.New,
                Active = true,
                Created = DateTime.UtcNow,
                CreatedBy = "tester",
                LastModified = DateTime.UtcNow,
                LastModifiedBy = "tester",
                VersionPreserved = alreadyPreserved
            });
            context.ImportJobs.Add(new ImportJobEntity
            {
                Id = id,
                Deposit = id,
                StorageImportJobResultId = storageResultId,
                ArchivalGroup = archivalGroup,
                Status = ImportJobStates.Running,
                LastUpdated = DateTime.UtcNow,
                ImportJobJson = "{}",
                LatestStorageApiResultJson = "{}",
                LatestPreservationApiResultJson = "{}"
            });
            await context.SaveChangesAsync(cancellationToken);

            var storageApi = A.Fake<IStorageApiClient>();
            A.CallTo(() => storageApi.GetImportJobResult(storageResultId)).Returns(Result.OkNotNull(new ImportJobResult
            {
                Id = storageResultId,
                ImportJob = new Uri($"https://storage.test/import/{id}"),
                ArchivalGroup = archivalGroup,
                Status = status,
                SourceVersion = "v1",
                NewVersion = newVersion,
                CreatedBy = new Uri("https://storage.test/agents/tester"),
                DateBegun = DateTime.UtcNow,
                DateFinished = DateTime.UtcNow,
                Errors = status == ImportJobStates.Completed ? null : [new Error { Message = "Checksum mismatch" }]
            }));
            var handler = new GetImportJobResultHandler(
                NullLogger<GetImportJobResultHandler>.Instance, context, storageApi, Mutator());

            var result = await handler.Handle(new GetImportJobResult(id, id), cancellationToken);
            result.Success.Should().BeTrue();
        }

        await using var fresh = fixture.CreateNewPreservationContext();
        return await fresh.Deposits.AsNoTracking().SingleAsync(d => d.MintedId == id, cancellationToken);
    }

    private static ResourceMutator Mutator() => new(Options.Create(new MutatorOptions
    {
        Storage = "https://storage.test",
        Preservation = "https://preservation.test"
    }));
}
