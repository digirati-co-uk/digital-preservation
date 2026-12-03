using Amazon.S3;
using Storage.Repository.Common;

namespace Storage.API.Tests.S3;

public class AwsChecksumTests
{
    [Fact]
    public void FromBase64ToHex_Converts_Base64_Sha256_To_Lowercase_Hex()
    {
        // "hello world" SHA256, base64-encoded as AWS returns it
        const string base64 = "uU0nuZNNPgilLlLX2n2r+sSE7+N6U4DukIj3rOLvzek=";

        var hex = AwsChecksum.FromBase64ToHex(base64);

        hex.Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void FromBase64ToHex_Returns_Null_For_Missing_Input(string? base64)
    {
        var hex = AwsChecksum.FromBase64ToHex(base64);

        hex.Should().BeNull();
    }

    // "hello world" again; the composite form is what S3 reports for a 3-part upload with
    // --checksum-algorithm SHA256 (a hash of the parts' hashes, then "-3").
    private const string HelloWorldBase64 = "uU0nuZNNPgilLlLX2n2r+sSE7+N6U4DukIj3rOLvzek=";
    private const string Composite = "28x0Qv2GPhyoiPhdfrpVMFUX7OfLZpJn/7fd0dqxW3M=-3";

    [Theory]
    [InlineData(Composite)]
    [InlineData("not base64 at all!")]
    public void FromBase64ToHex_Returns_Null_Instead_Of_Throwing_For_Anything_That_Is_Not_Base64(string value)
    {
        // #492: this threw a FormatException, which made a whole deposit's file listing fail.
        var act = () => AwsChecksum.FromBase64ToHex(value);

        act.Should().NotThrow().Which.Should().BeNull();
    }

    [Fact]
    public void A_Full_Object_Sha256_Is_The_Files_Digest()
    {
        AwsChecksum.WholeFileSha256ToHex(HelloWorldBase64, ChecksumType.FULL_OBJECT)
            .Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Fact]
    public void A_Composite_Sha256_Is_Not_A_Digest_Of_The_File()
    {
        // RFC 009, decision A: no digest at all, not a wrong one.
        AwsChecksum.WholeFileSha256ToHex(Composite, ChecksumType.COMPOSITE).Should().BeNull();
    }

    [Fact]
    public void A_Composite_Sha256_Is_Recognised_By_Its_Suffix_When_The_Type_Is_Not_Reported()
    {
        AwsChecksum.WholeFileSha256ToHex(Composite, null).Should().BeNull();
        AwsChecksum.WholeFileSha256ToHex(HelloWorldBase64, null)
            .Should().Be("b94d27b9934d3e08a52e52d7da7dabfac484efe37a5380ee9088f7ace2efcde9");
    }

    [Fact]
    public void Composite_Type_Wins_Even_If_The_Value_Looks_Like_Plain_Base64()
    {
        AwsChecksum.WholeFileSha256ToHex(HelloWorldBase64, ChecksumType.COMPOSITE).Should().BeNull();
    }
}
