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
    public void A_Detection_In_The_Mets_Counts_Even_When_The_Deposits_Own_Scan_Says_Clean()
    {
        // The METS recorded a virus; the scan log now in the deposit says nothing about it (it
        // could have been replaced). Either saying so is enough.
        var inDeposit = new WorkingFile { LocalPath = "objects/eicar.com", Modified = DateTime.UtcNow };
        inDeposit.Metadata.Add(new VirusScanMetadata { Source = "ClamAV" });
        var inMets = new WorkingFile { LocalPath = "objects/eicar.com", Modified = DateTime.UtcNow };
        inMets.Metadata.Add(new VirusScanMetadata { Source = "METS", HasVirus = true, VirusFound = "Eicar FOUND" });
        var files = new Dictionary<Uri, CombinedFile> { [Eicar] = new(inDeposit, inMets) };

        var infected = GetDiffImportJobHandler.InfectedBinaries([Binary(Eicar)], files);

        infected.Should().ContainSingle().Which.VirusFound.Should().Be("Eicar FOUND");
    }

    [Fact]
    public void An_Infected_File_Carries_Its_Digest()
    {
        var file = File("objects/eicar.com", new VirusScanMetadata { Source = "ClamAV", HasVirus = true, VirusFound = "Eicar" });
        file.FileInDeposit!.Digest = "e1ca";

        GetDiffImportJobHandler.InfectedBinaries([Binary(Eicar)], new Dictionary<Uri, CombinedFile> { [Eicar] = file })!
            [0].Digest.Should().Be("e1ca");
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
