using FluentAssertions;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;

namespace DigitalPreservation.Common.Model.Tests;

/// <summary>RFC 009 decision B (#492): which digests a file had, declared or observed.</summary>
public class DigestSourcesTests
{
    private const string Sha = "4e4f0c4b861485a1842e902498ad1e71335efa613c4e73d0937c2865013f4cd7";

    [Fact]
    public void Sources_Are_Described_As_Declared_Then_Observed()
    {
        DigestSources.Describe(["S3", "BagIt", "Brunnhilde", "Declared"])
            .Should().Be("declared: BagIt, Declared; observed: S3, Brunnhilde");
    }

    [Fact]
    public void Combined_Sources_Are_Split_And_Repeats_Dropped()
    {
        DigestSources.Describe(["BagIt,Brunnhilde", "brunnhilde", " S3 "])
            .Should().Be("declared: BagIt; observed: Brunnhilde, S3");
    }

    [Fact]
    public void Only_One_Kind_Says_Only_That_Kind()
    {
        DigestSources.Describe(["S3"]).Should().Be("observed: S3");
        DigestSources.Describe(["METS"]).Should().Be("declared: METS");
    }

    [Fact]
    public void No_Sources_Is_Null()
    {
        DigestSources.Describe([]).Should().BeNull();
        DigestSources.Describe([null, " "]).Should().BeNull();
    }

    [Fact]
    public void A_Deposit_File_Lists_Its_S3_Level_Source_Then_Its_Metadata()
    {
        var file = new WorkingFile
        {
            LocalPath = "objects/big.bin", Modified = DateTime.UtcNow,
            Digest = Sha, DigestSource = DigestSources.Declared,
            Metadata =
            [
                new DigestMetadata { Source = "BagIt", Digest = Sha },
                new FileFormatMetadata { Source = "Brunnhilde", Digest = Sha, PronomKey = "fmt/208" },
                new VirusScanMetadata { Source = "ClamAV" }
            ]
        };

        file.GetDigestSources().Should().Equal("Declared", "BagIt", "Brunnhilde");
    }

    [Fact]
    public void A_Digest_Whose_Source_Isnt_Known_Is_Not_Listed()
    {
        // A deposit file system written before #492 has no digestSource.
        var file = new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha };

        file.GetDigestSources().Should().BeEmpty();
    }

    [Fact]
    public void A_Combined_File_Prefers_What_The_Mets_Recorded()
    {
        var combined = new CombinedFile(
            new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha, DigestSource = "S3" },
            new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha, DigestOriginator = "declared: BagIt; observed: S3" });

        combined.GetDigestSourcesDescription().Should().Be("declared: BagIt; observed: S3");
    }

    [Fact]
    public void A_Combined_File_Without_A_Record_Describes_The_Deposits_Sources()
    {
        var combined = new CombinedFile(
            new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha, DigestSource = "S3" },
            new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha });

        combined.GetDigestSourcesDescription().Should().Be("observed: S3");
    }

    [Fact]
    public void A_Mets_Digest_With_Nothing_Else_Known_Came_From_A_Supplied_Mets()
    {
        var combined = new CombinedFile(
            null,
            new WorkingFile { LocalPath = "objects/a.txt", Modified = DateTime.UtcNow, Digest = Sha });

        combined.GetDigestSourcesDescription().Should().Be("declared: METS");
    }
}
