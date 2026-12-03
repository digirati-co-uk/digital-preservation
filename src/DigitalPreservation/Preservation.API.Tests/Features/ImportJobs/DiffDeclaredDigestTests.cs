using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using Preservation.API.Features.ImportJobs.Requests;

namespace Preservation.API.Tests.Features.ImportJobs;

/// <summary>
/// #492, Tom's decision (RFC 009 amended in digital-preservation-docs#99): a declared SHA-256 must
/// agree with S3's own whole-file SHA-256 when an object has both, or the diff stops, naming the file
/// and both digests.
/// </summary>
public class DiffDeclaredDigestTests
{
    private const string S3Sha = "b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9";
    private static readonly string Other = new('a', 64);

    private static WorkingFile DepositFile(string? declared, string source = DigestSources.S3Metadata)
    {
        var file = new WorkingFile { LocalPath = "objects/big.bin", Modified = DateTime.UtcNow, Digest = S3Sha, DigestSource = DigestSources.S3 };
        if (declared != null)
        {
            file.Metadata.Add(new DigestMetadata { Source = source, Digest = declared });
        }
        return file;
    }

    [Fact]
    public void A_Declaration_That_Disagrees_Stops_The_Diff_Naming_The_File_And_Both_Digests()
    {
        GetDiffImportJobHandler.DeclaredDigestDisagreement(DepositFile(Other), "objects/big.bin")
            .Should().Be($"File objects/big.bin has S3's SHA-256 {S3Sha}, but its S3 metadata declares {Other}.");
    }

    [Fact]
    public void The_Platforms_Own_Label_Is_Held_To_The_Same_Rule()
    {
        GetDiffImportJobHandler.DeclaredDigestDisagreement(DepositFile(Other, DigestSources.PlatformVerifiedCopy), "objects/big.bin")
            .Should().Be($"File objects/big.bin has S3's SHA-256 {S3Sha}, but the platform's label on its copy says {Other}.");
    }

    [Fact]
    public void A_Declaration_That_Agrees_Is_Fine()
    {
        GetDiffImportJobHandler.DeclaredDigestDisagreement(DepositFile(S3Sha), "objects/big.bin").Should().BeNull();
    }

    [Fact]
    public void No_Declaration_Is_Fine()
    {
        GetDiffImportJobHandler.DeclaredDigestDisagreement(DepositFile(null), "objects/big.bin").Should().BeNull();
        GetDiffImportJobHandler.DeclaredDigestDisagreement(null, "objects/big.bin").Should().BeNull();
    }

    [Fact]
    public void A_BagIt_Digest_Is_Not_This_Rule()
    {
        // BagIt and the pipeline are compared elsewhere; this rule is only S3's two.
        GetDiffImportJobHandler.DeclaredDigestDisagreement(DepositFile(Other, DigestSources.BagIt), "objects/big.bin").Should().BeNull();
    }

    [Fact]
    public void The_Deposit_Page_Shows_Both_Digests_When_They_Disagree()
    {
        var combined = new CombinedFile(DepositFile(Other), null);

        combined.GetDistinctDigests().Should().BeEquivalentTo(S3Sha, Other);
        combined.GetSingleDigest().Should().BeNull();
    }
}
