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
        DigestSources.Describe(["S3", "BagIt", "Brunnhilde", "S3 metadata", "Platform verified copy"])
            .Should().Be("declared: BagIt, S3 metadata; observed: S3, Brunnhilde, Platform verified copy");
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
            Digest = Sha, DigestSource = DigestSources.S3Metadata,
            Metadata =
            [
                new DigestMetadata { Source = "BagIt", Digest = Sha },
                new FileFormatMetadata { Source = "Brunnhilde", Digest = Sha, PronomKey = "fmt/208" },
                new VirusScanMetadata { Source = "ClamAV" }
            ]
        };

        file.GetDigestSources().Should().Equal("S3 metadata", "BagIt", "Brunnhilde");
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
    [Fact]
    public void A_Description_Parses_Back_Into_Its_Sources()
    {
        DigestSources.Parse("declared: BagIt, S3 metadata; observed: S3, Brunnhilde")
            .Should().Equal("BagIt", "S3 metadata", "S3", "Brunnhilde");
        DigestSources.Parse(null).Should().BeEmpty();
    }

    [Fact]
    public void Merging_Keeps_What_Was_Recorded_And_Adds_What_Is_New()
    {
        // #528 review: a file re-added from an export keeps its BagIt declaration.
        DigestSources.Merge("declared: BagIt; observed: S3, Brunnhilde", "observed: Platform verified copy, Brunnhilde")
            .Should().Be("declared: BagIt; observed: S3, Brunnhilde, Platform verified copy");
        DigestSources.Merge(null, "observed: S3").Should().Be("observed: S3");
    }

    [Fact]
    public void The_Platforms_Own_Copy_Is_Observed_Not_Declared()
    {
        DigestSources.IsDeclared(DigestSources.PlatformVerifiedCopy).Should().BeFalse();
        DigestSources.IsDeclared(DigestSources.S3Metadata).Should().BeTrue();
    }
    [Fact]
    public void Mismatched_Digests_Are_Reported_With_Each_Source_And_Digest()
    {
        // #531 review: if a declaration disagrees with the pipeline (or a BagIt manifest), Add to METS
        // stops here first, so this message has to say which disagree, not just that some do.
        var other = new string('a', 64);
        var file = new WorkingFile
        {
            LocalPath = "objects/b.txt", Modified = DateTime.UtcNow,
            Digest = Sha, DigestSource = DigestSources.S3,
            Metadata =
            [
                new DigestMetadata { Source = DigestSources.S3Metadata, Digest = other },
                new FileFormatMetadata { Source = "Brunnhilde", Digest = Sha, PronomKey = "fmt/111" }
            ]
        };

        var act = () => file.GetDigestMetadata();

        act.Should().Throw<MetadataException>().WithMessage(
            $"Digests for objects/b.txt are not all the same: S3 {Sha}, S3 metadata {other}, Brunnhilde {Sha}.");
    }
}
