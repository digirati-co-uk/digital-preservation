using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Mets;
using FakeItEasy;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Preservation.API.Features.Deposits.Requests;
using Preservation.API.Mutation;
using Preservation.API.Tests.TestingInfrastructure;
using Storage.Client;
using DepositEntity = Preservation.API.Data.Entities.Deposit;

namespace Preservation.API.Tests.Features.Deposits;

/// <summary>
/// PatchDepositHandler's own GetAndValidateDeposit used to hand-roll its own copy of the
/// deposit-lock check, instead of the one rule Deposit.GetOtherLockOwner now defines for both the
/// model and the DB entity (issue #388 item 2.4). These pin that this handler goes through the
/// shared rule.
/// </summary>
[Collection(DatabaseCollection.CollectionName)]
public class PatchDepositHandlerTests(DatabaseFixture fixture)
{
    private const string LockHolder = "the-lock-holder";
    private const string OtherCaller = "someone-else";

    private static ClaimsPrincipal CallerPrincipal(string identity) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, identity)], "test"));

    private static ResourceMutator Mutator() => new(Options.Create(new MutatorOptions
    {
        Storage = "https://storage.test",
        Preservation = "https://preservation.test"
    }));

    // By default a Deposit the Deposit Archiver could archive: preserved and inactive.
    private async Task<DepositEntity> SeedDeposit(Preservation.API.Data.PreservationContext context, string? lockedBy,
        string status = DepositStates.Preserved, bool active = false, DateTime? archived = null,
        string? archivalGroupPathUnderRoot = null)
    {
        var deposit = new DepositEntity
        {
            MintedId = $"dep-{Guid.NewGuid()}",
            Status = status,
            Active = active,
            Archived = archived,
            ArchivalGroupPathUnderRoot = archivalGroupPathUnderRoot,
            Created = DateTime.UtcNow,
            CreatedBy = "tester",
            LastModified = DateTime.UtcNow,
            LastModifiedBy = "tester",
            LockedBy = lockedBy
        };
        context.Deposits.Add(deposit);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return deposit;
    }

    // Archived is set on the patch request, for a Deposit that can be archived, so the handler
    // skips ArchivalGroupRequestValidator entirely and goes straight to the lock check.
    private static Deposit PatchRequest(string mintedId) => new()
    {
        Id = new Uri($"https://preservation.test/deposits/{mintedId}"),
        Archived = DateTime.UtcNow
    };

    [Fact]
    public async Task Handle_Refuses_A_Deposit_Locked_By_Someone_Else_With_Conflict_Naming_The_Lock_Holder()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var deposit = await SeedDeposit(context, LockHolder);
        var handler = new PatchDepositHandler(
            new NullLogger<PatchDepositHandler>(), context, A.Fake<IStorageApiClient>(), Mutator(), A.Fake<IMetsParser>());

        var result = await handler.Handle(
            new PatchDeposit(PatchRequest(deposit.MintedId), CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.Conflict);
        result.ErrorMessage.Should().Contain(LockHolder);
    }

    [Fact]
    public async Task Handle_Allows_The_Lock_Holders_Own_Call_To_Proceed()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var deposit = await SeedDeposit(context, LockHolder);
        var handler = new PatchDepositHandler(
            new NullLogger<PatchDepositHandler>(), context, A.Fake<IStorageApiClient>(), Mutator(), A.Fake<IMetsParser>());

        var result = await handler.Handle(
            new PatchDeposit(PatchRequest(deposit.MintedId), CallerPrincipal(LockHolder)), CancellationToken.None);

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task Handle_Allows_Any_Caller_When_The_Deposit_Is_Not_Locked()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var deposit = await SeedDeposit(context, lockedBy: null);
        var handler = new PatchDepositHandler(
            new NullLogger<PatchDepositHandler>(), context, A.Fake<IStorageApiClient>(), Mutator(), A.Fake<IMetsParser>());

        var result = await handler.Handle(
            new PatchDeposit(PatchRequest(deposit.MintedId), CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeTrue();
    }

    private PatchDepositHandler Handler(Preservation.API.Data.PreservationContext context, IStorageApiClient storage) =>
        new(new NullLogger<PatchDepositHandler>(), context, storage, Mutator(), A.Fake<IMetsParser>());

    [Theory]
    [InlineData(DepositStates.New, false)]
    [InlineData(DepositStates.Error, false)]
    // Nothing reactivates a preserved Deposit, so this one can't happen in practice: a guard.
    [InlineData(DepositStates.Preserved, true)]
    public async Task Archiving_Is_Refused_Unless_The_Deposit_Is_Preserved_And_Inactive(string status, bool active)
    {
        await using var context = fixture.CreateNewPreservationContext();
        var deposit = await SeedDeposit(context, lockedBy: null, status, active);

        var result = await Handler(context, A.Fake<IStorageApiClient>()).Handle(
            new PatchDeposit(PatchRequest(deposit.MintedId), CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.Conflict);
        result.ErrorMessage.Should().Contain("Only a preserved, inactive Deposit can be archived");
        await using var check = fixture.CreateNewPreservationContext();
        var stored = check.Deposits.Single(d => d.MintedId == deposit.MintedId);
        stored.Archived.Should().BeNull();
        stored.Status.Should().Be(status);
    }

    [Fact]
    public async Task Archiving_Changes_Nothing_Else_And_Skips_The_Archival_Group_Checks()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var deposit = await SeedDeposit(context, lockedBy: null, archivalGroupPathUnderRoot: "library/the-group");
        var storage = A.Fake<IStorageApiClient>();
        var request = PatchRequest(deposit.MintedId);
        request.ArchivalGroup = new Uri("https://preservation.test/repository/library/somewhere-else");
        request.ArchivalGroupName = "A new name";
        request.SubmissionText = "New text";

        var result = await Handler(context, storage).Handle(
            new PatchDeposit(request, CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        A.CallTo(storage).MustNotHaveHappened();
        await using var check = fixture.CreateNewPreservationContext();
        var stored = check.Deposits.Single(d => d.MintedId == deposit.MintedId);
        stored.Status.Should().Be(DepositStates.Archived);
        stored.Archived.Should().NotBeNull();
        stored.ArchivalGroupPathUnderRoot.Should().Be("library/the-group");
        stored.ArchivalGroupName.Should().BeNull();
        stored.SubmissionText.Should().BeNull();
    }

    [Fact]
    public async Task An_Archived_Deposit_Sent_Back_With_Its_Archived_Date_Is_Patched_With_The_Usual_Checks()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var path = $"library/taken-{Guid.NewGuid():N}";
        await SeedDeposit(context, lockedBy: null, DepositStates.New, active: true, archivalGroupPathUnderRoot: path);
        var archivedOn = DateTime.UtcNow.AddDays(-1);
        var deposit = await SeedDeposit(context, lockedBy: null, DepositStates.Archived, archived: archivedOn);
        var request = PatchRequest(deposit.MintedId);
        request.ArchivalGroup = new Uri($"https://preservation.test/repository/{path}");

        var result = await Handler(context, A.Fake<IStorageApiClient>()).Handle(
            new PatchDeposit(request, CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be(ErrorCodes.Conflict);
        result.ErrorMessage.Should().Contain("An Active Deposit already exists");
        await using var check = fixture.CreateNewPreservationContext();
        check.Deposits.Single(d => d.MintedId == deposit.MintedId).ArchivalGroupPathUnderRoot.Should().BeNull();
    }

    [Fact]
    public async Task An_Archived_Deposit_Can_Still_Have_Its_Text_Edited()
    {
        await using var context = fixture.CreateNewPreservationContext();
        var archivedOn = DateTime.UtcNow.AddDays(-1);
        var deposit = await SeedDeposit(context, lockedBy: null, DepositStates.Archived, archived: archivedOn);
        var request = PatchRequest(deposit.MintedId);   // sends `archived` back, as the UI does
        request.SubmissionText = "Edited after archiving";

        var result = await Handler(context, A.Fake<IStorageApiClient>()).Handle(
            new PatchDeposit(request, CallerPrincipal(OtherCaller)), CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        await using var check = fixture.CreateNewPreservationContext();
        var stored = check.Deposits.Single(d => d.MintedId == deposit.MintedId);
        stored.SubmissionText.Should().Be("Edited after archiving");
        stored.Status.Should().Be(DepositStates.Archived);
        stored.Archived.Should().BeCloseTo(archivedOn, TimeSpan.FromSeconds(1));
        stored.LastModifiedBy.Should().Be(OtherCaller);
    }
}
