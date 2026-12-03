using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using Preservation.API.Features.ImportJobs.Requests;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// RFC 009 decision C (#492): the diff lists the binaries being added or patched that ClamAV didn't
/// fully scan, so a person can see them before preserving. It lists them; it doesn't refuse them.
/// </summary>
public class DiffNotScannedTests
{
    private static readonly Uri Big = new("https://p.test/repository/ag/objects/big.bin");
    private static readonly Uri Small = new("https://p.test/repository/ag/objects/small.txt");
    private static readonly Uri Unscanned = new("https://p.test/repository/ag/objects/never-scanned.txt");

    [Fact]
    public void A_File_Clamav_Skipped_Is_Listed_And_A_Scanned_One_Is_Not()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Big] = File("objects/big.bin", new VirusScanMetadata
            {
                Source = "ClamAV", NotScanned = true, VirusFound = "Heuristics.Limits.Exceeded.MaxFileSize"
            }),
            [Small] = File("objects/small.txt", new VirusScanMetadata { Source = "ClamAV" }),
            [Unscanned] = File("objects/never-scanned.txt", null)
        };

        GetDiffImportJobHandler.NotScannedBinaries([Binary(Big), Binary(Small), Binary(Unscanned)], files)
            .Should().Equal(Big);
    }

    [Fact]
    public void None_Not_Scanned_Is_Null_So_The_Import_Job_Omits_It()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Small] = File("objects/small.txt", new VirusScanMetadata { Source = "ClamAV" })
        };

        GetDiffImportJobHandler.NotScannedBinaries([Binary(Small)], files).Should().BeNull();
    }

    [Fact]
    public void An_Infected_File_Is_Not_Listed_As_Not_Scanned()
    {
        var files = new Dictionary<Uri, CombinedFile>
        {
            [Small] = File("objects/small.txt", new VirusScanMetadata { Source = "ClamAV", HasVirus = true, VirusFound = "Eicar" })
        };

        GetDiffImportJobHandler.NotScannedBinaries([Binary(Small)], files).Should().BeNull();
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
