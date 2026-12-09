using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using Preservation.API.Features.ImportJobs.Requests;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// #551: the diff lists the binaries being added or patched in which the virus scan found
/// something, with what it found.
/// </summary>
public class DiffInfectedTests
{
    private static readonly Uri Eicar = new("https://p.test/repository/ag/objects/eicar.com");
    private static readonly Uri Clean = new("https://p.test/repository/ag/objects/clean.txt");
    private static readonly Uri Big = new("https://p.test/repository/ag/objects/big.bin");
    private static readonly Uri Unscanned = new("https://p.test/repository/ag/objects/never-scanned.txt");

    [Fact]
    public void An_Infected_File_Is_Listed_With_What_Was_Found_And_Others_Are_Not()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Eicar] = File("objects/eicar.com", new VirusScanMetadata { Source = "ClamAV", HasVirus = true, VirusFound = " Win.Test.EICAR_HDB-1 FOUND" }),
            [Clean] = File("objects/clean.txt", new VirusScanMetadata { Source = "ClamAV" }),
            [Big] = File("objects/big.bin", new VirusScanMetadata { Source = "ClamAV", NotScanned = true, VirusFound = "Heuristics.Limits.Exceeded.MaxFileSize" }),
            [Unscanned] = File("objects/never-scanned.txt", null)
        };

        var infected = GetDiffImportJobHandler.InfectedBinaries([Binary(Eicar), Binary(Clean), Binary(Big), Binary(Unscanned)], files);

        infected.Should().ContainSingle();
        infected![0].Id.Should().Be(Eicar);
        infected[0].Path.Should().Be("objects/eicar.com");
        // As ClamAV's log gives it, without the leading space the reader keeps.
        infected[0].VirusFound.Should().Be("Win.Test.EICAR_HDB-1 FOUND");
    }

    [Fact]
    public void None_Infected_Is_Null_So_The_Import_Job_Omits_It()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Clean] = File("objects/clean.txt", new VirusScanMetadata { Source = "ClamAV" })
        };

        GetDiffImportJobHandler.InfectedBinaries([Binary(Clean)], files).Should().BeNull();
    }

    [Fact]
    public void An_Infected_File_That_Is_Not_Being_Added_Or_Patched_Is_Not_Listed()
    {
        // Already preserved and unchanged, say: this job doesn't write it.
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Eicar] = File("objects/eicar.com", new VirusScanMetadata { Source = "ClamAV", HasVirus = true, VirusFound = "Eicar" }),
            [Clean] = File("objects/clean.txt", new VirusScanMetadata { Source = "ClamAV" })
        };

        GetDiffImportJobHandler.InfectedBinaries([Binary(Clean)], files).Should().BeNull();
    }

    [Fact]
    public void A_Bag_It_Path_Is_Given_Without_Its_Data_Prefix()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Eicar] = File("data/objects/eicar.com", new VirusScanMetadata { Source = "ClamAV", HasVirus = true, VirusFound = "Eicar" })
        };

        GetDiffImportJobHandler.InfectedBinaries([Binary(Eicar)], files)![0].Path.Should().Be("objects/eicar.com");
    }

    private static Binary Binary(Uri id) => new() { Id = id };

    private static CombinedFile File(string localPath, VirusScanMetadata? virus)
    {
        var deposit = new WorkingFile { LocalPath = localPath, Modified = DateTime.UtcNow };
        if (virus != null)
        {
            deposit.Metadata.Add(virus);
        }
        return new CombinedFile(deposit, null);
    }
}
