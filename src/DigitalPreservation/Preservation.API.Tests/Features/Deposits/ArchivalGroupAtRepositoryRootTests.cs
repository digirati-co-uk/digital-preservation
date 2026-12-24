using System.Security.Claims;
using DigitalPreservation.Common.Model;
using LeedsDlipServices.Identity;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Mets;
using DigitalPreservation.Workspace;
using FakeItEasy;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Preservation.API.Data;
using Preservation.API.Features.Deposits.Requests;
using Preservation.API.Features.ImportJobs.Requests;
using Preservation.API.Tests.TestingInfrastructure;
using Storage.Client;
using Storage.Repository.Common;
using Storage.Repository.Common.Mets;
using DepositEntity = Preservation.API.Data.Entities.Deposit;

namespace Preservation.API.Tests.Features.Deposits;

/// <summary>
/// Issue #525: a deposit can't be created for, or moved to, an Archival Group at the repository root,
/// and one that already names such a group can't be diffed. It can still be opened: the same validator
/// runs on every read, and a failure there would make the deposit unreadable.
/// </summary>
public class ArchivalGroupAtRepositoryRootTests
{
    private const string Refusal = "can't be at the repository root";
    private static readonly Uri AtRoot = new("https://preservation.test/repository/thing");
    private static readonly ClaimsPrincipal Caller = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "tester")], "test"));

    private readonly IStorageApiClient storageApi = A.Fake<IStorageApiClient>();
    private readonly IStorage storage = A.Fake<IStorage>();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Creating_A_Deposit_For_It_Is_Refused_Before_Anything_Is_Made(bool export)
    {
        await using var dbContext = NewContext();
        var handler = new CreateDepositHandler(
            NullLogger<CreateDepositHandler>.Instance, dbContext, TestMutator.Make(), A.Fake<IIdentityService>(),
            storageApi, storage, A.Fake<IMetsManager>(), A.Fake<MetsFromArchivalGroup>(),
            A.Fake<WorkspaceManagerFactory>(), A.Fake<IMetsParser>(), A.Fake<IClientDirectory>(),
            Options.Create(new AwsStorageOptions { DefaultWorkingBucket = "deposits" }));

        var result = await handler.Handle(
            new CreateDeposit(new Deposit { ArchivalGroup = AtRoot }, export, Caller), CancellationToken.None);

        AssertRefused(result);
        dbContext.Deposits.Should().BeEmpty();
        A.CallTo(storage).MustNotHaveHappened();
        A.CallTo(storageApi).MustNotHaveHappened();
    }

    [Fact]
    public async Task Moving_A_Deposit_To_It_Is_Refused_And_Changes_Nothing()
    {
        await using var dbContext = NewContext();
        dbContext.Deposits.Add(new DepositEntity
        {
            MintedId = "dep-1", Status = DepositStates.New, Active = true, ArchivalGroupPathUnderRoot = "cc/thing",
            Created = DateTime.UtcNow, CreatedBy = "tester", LastModified = DateTime.UtcNow, LastModifiedBy = "tester"
        });
        await dbContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        var handler = new PatchDepositHandler(
            NullLogger<PatchDepositHandler>.Instance, dbContext, storageApi, TestMutator.Make(), A.Fake<IMetsParser>());

        var result = await handler.Handle(new PatchDeposit(new Deposit
        {
            Id = new Uri("https://preservation.test/deposits/dep-1"), ArchivalGroup = AtRoot
        }, Caller), CancellationToken.None);

        AssertRefused(result);
        dbContext.ChangeTracker.Clear();
        dbContext.Deposits.Single().ArchivalGroupPathUnderRoot.Should().Be("cc/thing");
    }

    [Fact]
    public async Task A_Deposit_That_Already_Names_One_Can_Still_Be_Read()
    {
        A.CallTo(() => storageApi.GetResourceType(A<string>._)).Returns(Result.Ok<string?>(nameof(ArchivalGroup)));
        await using var dbContext = NewContext();

        // As GetDepositBase calls it, for a read
        var (exists, result) = await ArchivalGroupRequestValidator.ValidateArchivalGroup(
            dbContext, storageApi, new Deposit { ArchivalGroup = AtRoot }, null, false);

        result.Success.Should().BeTrue(result.ErrorMessage);
        exists.Should().BeTrue();
    }

    [Fact]
    public async Task A_Diff_Is_Refused_Even_When_The_Group_Already_Exists()
    {
        A.CallTo(() => storageApi.GetArchivalGroup(A<string>._))
            .Returns(Result.Ok<ArchivalGroup>(new ArchivalGroup { Id = new Uri("https://storage.test/repository/thing") }));
        var handler = new GetDiffImportJobHandler(
            new WorkspaceManagerFactory(A.Fake<IMediator>(), A.Fake<IMetsParser>()),
            NullLogger<GetDiffImportJobHandler>.Instance, storageApi, TestMutator.Make());

        var result = await handler.Handle(new GetDiffImportJob(new Deposit
        {
            Id = new Uri("https://preservation.test/deposits/dep-1"),
            ArchivalGroup = AtRoot,
            Files = new Uri("s3://deposits/dep-1/")
        }, Caller), CancellationToken.None);

        AssertRefused(result);
        A.CallTo(storageApi).MustNotHaveHappened();
    }

    private static void AssertRefused(Result result)
    {
        result.Failure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        result.ErrorMessage.Should().Contain(Refusal);
    }

    private static PreservationContext NewContext() =>
        new(new DbContextOptionsBuilder<PreservationContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
}
