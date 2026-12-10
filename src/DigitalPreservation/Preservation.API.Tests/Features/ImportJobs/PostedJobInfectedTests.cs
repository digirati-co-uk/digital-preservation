using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;
using Preservation.API.Features.ImportJobs.Requests;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// #551, for an import job posted in full: which of its binaries are infected is decided by where
/// their bytes come from (the origin), not by what the job calls them (the id). Review of #555
/// found the id was used, so an infected file could be preserved under a clean file's name.
/// </summary>
public class PostedJobInfectedTests
{
    private const string ArchivalGroup = "https://p.test/repository/ag/";
    private static readonly Uri DepositFiles = new("s3://deposits/dep-1/");

    private static WorkingFile File(string localPath, string digest, bool infected = false)
    {
        var file = new WorkingFile { LocalPath = localPath, Modified = DateTime.UtcNow, Digest = digest };
        file.Metadata.Add(new VirusScanMetadata
        {
            Source = "ClamAV", HasVirus = infected, VirusFound = infected ? " Eicar-Test-Signature FOUND" : null
        });
        return file;
    }

    private static WorkingDirectory Directory(string localPath, params WorkingFile[] files) =>
        new() { LocalPath = localPath, Files = files.ToList() };

    /// <summary>objects/eicar.com (infected), objects/clean.pdf and objects/a b#c.bin (infected).</summary>
    private static CombinedDirectory Deposit()
    {
        var root = Directory("");
        root.Directories.Add(Directory("objects",
            File("objects/eicar.com", "e1ca", infected: true),
            File("objects/clean.pdf", "c1ea"),
            File("objects/a b#c.bin", "abc0", infected: true)));
        return CombinedBuilder.Build(root, null);
    }

    private static Binary Binary(string idPath, string originKey) => new()
    {
        Id = new Uri(ArchivalGroup + idPath),
        Origin = new Uri(DepositFiles + originKey.EscapePathElements())
    };

    [Fact]
    public void An_Infected_File_Is_Found_By_Its_Origin()
    {
        var infected = GetInfectedBinariesHandler.InfectedAmong(
            [Binary("objects/eicar.com", "objects/eicar.com"), Binary("objects/clean.pdf", "objects/clean.pdf")],
            Deposit(), DepositFiles);

        var file = infected.Should().ContainSingle().Subject;
        file.Path.Should().Be("objects/eicar.com");
        file.VirusFound.Should().Be("Eicar-Test-Signature FOUND");
        file.Digest.Should().Be("e1ca");
        file.Id.Should().Be(new Uri(ArchivalGroup + "objects/eicar.com"));
    }

    [Theory]
    [InlineData("objects/clean.pdf")] // under a clean file's name
    [InlineData("objects/brand-new-name.bin")] // under a name the deposit doesn't have
    public void An_Infected_Origin_Is_Found_Whatever_The_Binary_Is_Called(string idPath)
    {
        var infected = GetInfectedBinariesHandler.InfectedAmong(
            [Binary(idPath, "objects/eicar.com")], Deposit(), DepositFiles);

        var file = infected.Should().ContainSingle().Subject;
        file.Path.Should().Be("objects/eicar.com", "the acknowledgement is of the file in the deposit");
        file.Id.Should().Be(new Uri(ArchivalGroup + idPath));
    }

    [Fact]
    public void A_Clean_Origin_Under_An_Infected_Files_Name_Is_Not_Infected()
    {
        GetInfectedBinariesHandler.InfectedAmong(
            [Binary("objects/eicar.com", "objects/clean.pdf")], Deposit(), DepositFiles).Should().BeEmpty();
    }

    [Fact]
    public void An_Origin_With_Escaped_Characters_Is_Matched_To_Its_File()
    {
        var infected = GetInfectedBinariesHandler.InfectedAmong(
            [Binary("objects/renamed.bin", "objects/a b#c.bin")], Deposit(), DepositFiles);

        infected.Should().ContainSingle().Which.Path.Should().Be("objects/a b#c.bin");
    }

    [Fact]
    public void An_Origin_Outside_The_Deposit_Is_Left_To_The_Check_That_Refuses_It()
    {
        var elsewhere = new Binary
        {
            Id = new Uri(ArchivalGroup + "objects/eicar.com"),
            Origin = new Uri("s3://deposits/dep-2/objects/eicar.com")
        };

        GetInfectedBinariesHandler.InfectedAmong([elsewhere, new Binary { Id = elsewhere.Id }], Deposit(), DepositFiles)
            .Should().BeEmpty();
    }

    [Fact]
    public void In_A_Bag_It_Deposit_The_Origin_Is_Under_Data_And_The_Path_Is_Not()
    {
        var root = Directory("");
        var data = Directory("data");
        data.Directories.Add(Directory("data/objects", File("data/objects/eicar.com", "e1ca", infected: true)));
        root.Directories.Add(data);
        // As WorkspaceManager does it: the tree it hands out starts at the data directory.
        var combined = CombinedBuilder.BuildOffset(root, data, null).Directories
            .Single(d => d.DirectoryInDeposit!.LocalPath == FolderNames.BagItData);

        var infected = GetInfectedBinariesHandler.InfectedAmong(
            [Binary("objects/anything.bin", "data/objects/eicar.com")], combined, DepositFiles);

        infected.Should().ContainSingle().Which.Path.Should().Be("objects/eicar.com");
    }
}
