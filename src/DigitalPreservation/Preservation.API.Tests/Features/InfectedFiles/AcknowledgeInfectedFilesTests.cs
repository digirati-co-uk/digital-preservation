using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Workspace;
using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Preservation.API.Data;
using Preservation.API.Features.InfectedFiles.Requests;
using Preservation.API.Mutation;
using Preservation.API.Tests.TestingInfrastructure;

namespace Preservation.API.Tests.Features.InfectedFiles;

/// <summary>
/// #551: what can be acknowledged (only what the scan has found, in a file that is there), what an
/// acknowledgement covers (that file, with that detection), and the record that is kept.
/// </summary>
[Collection(DatabaseCollection.CollectionName)]
public class AcknowledgeInfectedFilesTests(DatabaseFixture fixture)
{
    private const string Eicar = "Eicar-Test-Signature FOUND";

    private static InfectedFile File(string path, string? found = Eicar) => new() { Path = path, VirusFound = found };

    private static ResourceMutator Mutator() => new(Options.Create(new MutatorOptions
    {
        Storage = "https://storage.test",
        Preservation = "https://preservation.test"
    }));

    private static AcknowledgeInfectedFilesHandler Handler(PreservationContext context) => new(
        A.Fake<WorkspaceManagerFactory>(), context, Mutator(), NullLogger<AcknowledgeInfectedFilesHandler>.Instance);

    private static string NewDeposit() => "ack-" + Guid.NewGuid().ToString("N")[..8];

    [Fact]
    public void Only_A_File_With_That_Detection_Recorded_Now_Can_Be_Acknowledged()
    {
        var infectedNow = new List<InfectedFile> { File("objects/eicar.com"), File("objects/unnamed.bin", found: null) };

        var notAsRecorded = AcknowledgeInfectedFilesHandler.NotAsRecorded(
        [
            File("objects/eicar.com"), // as recorded
            File("objects/eicar.com", " Eicar-Test-Signature FOUND "), // untrimmed, as the file listing gives it
            File("objects/unnamed.bin", found: ""), // the scan named nothing: empty and absent are the same
            File("objects/clean.pdf"), // not infected
            File("objects/eicar.com", "Something.Else FOUND"), // not what was found
            File("objects/not-there.exe") // not in the deposit
        ], infectedNow);

        notAsRecorded.Select(f => f.ToString()).Should().Equal(
            "objects/clean.pdf (Eicar-Test-Signature FOUND)",
            "objects/eicar.com (Something.Else FOUND)",
            "objects/not-there.exe (Eicar-Test-Signature FOUND)");
    }

    [Fact]
    public void Marking_Sets_Who_And_When_And_Returns_What_Nobody_Has_Acknowledged()
    {
        var alice = new Uri("https://preservation.test/agents/alice");
        var when = new DateTime(2026, 12, 9, 18, 0, 0, DateTimeKind.Utc);
        var infected = new List<InfectedFile>
        {
            File("objects/eicar.com"), File("objects/second.exe"), File("objects/changed.bin", "New.Thing FOUND")
        };
        // What a caller put on the file itself is overwritten, not believed.
        infected[1].AcknowledgedBy = alice;
        infected[1].Acknowledged = when;
        var acknowledgements = new List<InfectedFile>
        {
            new() { Path = "objects/eicar.com", VirusFound = Eicar, AcknowledgedBy = alice, Acknowledged = when },
            new() { Path = "objects/changed.bin", VirusFound = "Old.Thing FOUND", AcknowledgedBy = alice, Acknowledged = when }
        };

        var unacknowledged = AcknowledgeInfectedFilesHandler.MarkAcknowledged(infected, acknowledgements);

        unacknowledged.Select(f => f.Path).Should().Equal("objects/second.exe", "objects/changed.bin");
        infected[0].AcknowledgedBy.Should().Be(alice);
        infected[0].Acknowledged.Should().Be(when);
        infected[1].AcknowledgedBy.Should().BeNull();
        infected[1].Acknowledged.Should().BeNull();
        infected[2].AcknowledgedBy.Should().BeNull();
    }

    [Fact]
    public async Task An_Acknowledgement_Is_Recorded_With_Who_And_When()
    {
        var deposit = NewDeposit();
        await using var context = fixture.CreateNewPreservationContext();
        var before = DateTime.UtcNow.AddSeconds(-1);

        var result = await Handler(context).Record(deposit, [File("objects/eicar.com", " Eicar-Test-Signature FOUND")],
            "alice@leeds.ac.uk", TestContext.Current.CancellationToken);

        var returned = result.Value.Should().ContainSingle().Subject;
        returned.Path.Should().Be("objects/eicar.com");
        returned.VirusFound.Should().Be(Eicar);
        returned.AcknowledgedBy.Should().Be(new Uri("https://preservation.test/agents/alice@leeds.ac.uk"));
        returned.Acknowledged.Should().BeAfter(before);

        await using var readBack = fixture.CreateNewPreservationContext();
        var row = await readBack.InfectedFileAcknowledgements.SingleAsync(a => a.Deposit == deposit, TestContext.Current.CancellationToken);
        row.AcknowledgedBy.Should().Be("alice@leeds.ac.uk");
        row.VirusFound.Should().Be(Eicar);
    }

    [Fact]
    public async Task Acknowledging_Again_Keeps_The_First_Record_And_Adds_Only_What_Is_New()
    {
        var deposit = NewDeposit();
        await using var context = fixture.CreateNewPreservationContext();
        await Handler(context).Record(deposit, [File("objects/eicar.com")], "alice@leeds.ac.uk", TestContext.Current.CancellationToken);

        await using var second = fixture.CreateNewPreservationContext();
        var result = await Handler(second).Record(deposit,
            [File("objects/eicar.com"), File("objects/second.exe"), File("objects/second.exe")],
            "bob@leeds.ac.uk", TestContext.Current.CancellationToken);

        result.Value!.Select(f => (f.Path, f.AcknowledgedBy!.ToString())).Should().Equal(
            ("objects/eicar.com", "https://preservation.test/agents/alice@leeds.ac.uk"),
            ("objects/second.exe", "https://preservation.test/agents/bob@leeds.ac.uk"));
    }

    [Fact]
    public async Task One_Deposits_Acknowledgements_Are_Not_Anothers()
    {
        var deposit = NewDeposit();
        await using var context = fixture.CreateNewPreservationContext();
        await Handler(context).Record(deposit, [File("objects/eicar.com")], "alice@leeds.ac.uk", TestContext.Current.CancellationToken);

        var result = await new GetInfectedFileAcknowledgementsHandler(context, Mutator())
            .Handle(new GetInfectedFileAcknowledgements(NewDeposit()), TestContext.Current.CancellationToken);

        result.Value.Should().BeEmpty();
    }
}
