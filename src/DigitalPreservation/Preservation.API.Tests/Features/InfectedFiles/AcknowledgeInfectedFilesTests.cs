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

    private static InfectedFile File(string path, string? found = Eicar, string? digest = null) =>
        new() { Path = path, VirusFound = found, Digest = digest };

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

        var (_, notAsRecorded) = AcknowledgeInfectedFilesHandler.MatchToRecorded(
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
    public void What_Is_Acknowledged_Is_The_Content_That_Is_There_Now()
    {
        var infectedNow = new List<InfectedFile> { File("objects/eicar.com", digest: "e1ca") };

        // No digest sent: the caller acknowledges what is there, and that is what gets recorded.
        var (asRecorded, none) = AcknowledgeInfectedFilesHandler.MatchToRecorded([File("objects/eicar.com")], infectedNow);
        none.Should().BeEmpty();
        asRecorded.Should().ContainSingle().Which.Digest.Should().Be("e1ca");

        // A digest sent has to be right: the UI sends the one it showed, so a file replaced since
        // the page was drawn isn't acknowledged by the tick.
        var (_, stale) = AcknowledgeInfectedFilesHandler.MatchToRecorded([File("objects/eicar.com", digest: "01d0")], infectedNow);
        stale.Should().ContainSingle();
    }

    [Fact]
    public void An_Acknowledgement_Does_Not_Cover_Different_Content_At_The_Same_Path()
    {
        // The file was acknowledged, then replaced by something else in which the same generic
        // thing is found.
        var acknowledgements = new List<InfectedFile>
        {
            new() { Path = "objects/macro.doc", VirusFound = "Heuristics.OLE2.ContainsMacros FOUND", Digest = "aaaa",
                AcknowledgedBy = new Uri("https://preservation.test/agents/alice"), Acknowledged = DateTime.UtcNow }
        };
        var same = File("objects/macro.doc", "Heuristics.OLE2.ContainsMacros FOUND", "aaaa");
        var replaced = File("objects/macro.doc", "Heuristics.OLE2.ContainsMacros FOUND", "bbbb");

        AcknowledgeInfectedFilesHandler.MarkAcknowledged([same], acknowledgements).Should().BeEmpty();
        AcknowledgeInfectedFilesHandler.MarkAcknowledged([replaced], acknowledgements).Should().ContainSingle();
        replaced.AcknowledgedBy.Should().BeNull();
    }

    [Fact]
    public void A_File_Whose_Content_Is_Not_Pinned_Down_Cannot_Be_Acknowledged()
    {
        // Infected according to the METS, but replaced in the deposit since: the deposit and the
        // METS disagree on the digest, so the file has no single digest.
        var infectedNow = new List<InfectedFile> { File("objects/eicar.com", digest: null), File("objects/other.exe", digest: "0be7") };

        var (asRecorded, notAsRecorded) = AcknowledgeInfectedFilesHandler.MatchToRecorded(
            [File("objects/eicar.com"), File("objects/other.exe")], infectedNow);

        notAsRecorded.Should().BeEmpty("it is infected, and that is what was asked about");
        AcknowledgeInfectedFilesHandler.WithoutKnownContent(asRecorded)
            .Should().Be("The content of objects/eicar.com has changed since it was scanned, so it isn't known what would be " +
                         "acknowledged. Run the pipeline again, then acknowledge.");
        AcknowledgeInfectedFilesHandler.WithoutKnownContent([asRecorded[1]]).Should().BeNull();
    }

    [Fact]
    public void A_List_With_Nothing_In_It_Or_A_Null_In_It_Is_Not_Acceptable()
    {
        AcknowledgeInfectedFilesHandler.WhyNotAcceptable(null).Should().NotBeNull();
        AcknowledgeInfectedFilesHandler.WhyNotAcceptable([]).Should().NotBeNull();
        AcknowledgeInfectedFilesHandler.WhyNotAcceptable([null]).Should().Be("Every file to acknowledge needs a path.");
        AcknowledgeInfectedFilesHandler.WhyNotAcceptable([File(" ")]).Should().Be("Every file to acknowledge needs a path.");
        AcknowledgeInfectedFilesHandler.WhyNotAcceptable([File("objects/a.bin")]).Should().BeNull();
    }

    [Fact]
    public async Task Many_Acknowledging_The_Same_File_At_Once_Leaves_One_Record_And_No_Error()
    {
        var deposit = NewDeposit();

        var results = await Task.WhenAll(Enumerable.Range(1, 8).Select(async i =>
        {
            await using var context = fixture.CreateNewPreservationContext();
            return await Handler(context).Record(deposit, [File("objects/eicar.com", digest: "e1ca"), File($"objects/own-{i}.bin")],
                $"user{i}@leeds.ac.uk", TestContext.Current.CancellationToken);
        }));

        results.Should().OnlyContain(r => r.Success);
        await using var readBack = fixture.CreateNewPreservationContext();
        var rows = await readBack.InfectedFileAcknowledgements.Where(a => a.Deposit == deposit).ToListAsync(TestContext.Current.CancellationToken);
        rows.Count(r => r.Path == "objects/eicar.com").Should().Be(1);
        // Losing the race for the shared file didn't lose each caller's own.
        rows.Should().HaveCount(9);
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

        var result = await Handler(context).Record(deposit, [File("objects/eicar.com", " Eicar-Test-Signature FOUND", "e1ca")],
            "alice@leeds.ac.uk", TestContext.Current.CancellationToken);

        var returned = result.Value.Should().ContainSingle().Subject;
        returned.Path.Should().Be("objects/eicar.com");
        returned.VirusFound.Should().Be(Eicar);
        returned.Digest.Should().Be("e1ca");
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
