using Amazon.S3.Model;
using Storage.Repository.Common;

namespace Storage.API.Tests.S3;

/// <summary>RFC 009 decision A (#492): a SHA-256 declared as x-amz-meta-sha256.</summary>
public class S3HelpersDeclaredSha256Tests
{
    private const string Hex = "4e4f0c4b861485a1842e902498ad1e71335efa613c4e73d0937c2865013f4cd7";

    [Fact]
    public void A_Declared_Sha256_Is_Read_As_Lower_Case_Hex()
    {
        var metadata = new MetadataCollection();
        metadata.Add("x-amz-meta-sha256", " " + Hex.ToUpperInvariant() + " ");

        metadata.GetDeclaredSha256().Should().Be(Hex);
    }

    [Theory]
    [InlineData("")]
    [InlineData("4e4f0c4b")]                                          // too short
    [InlineData("zz4f0c4b861485a1842e902498ad1e71335efa613c4e73d0937c2865013f4cd7")] // not hex
    [InlineData("TkTwxLhhSFoYQukCSYrR5xM176YTxOc9CTfChlAT9M0=")]    // base64, not hex
    public void Anything_But_64_Hex_Digits_Is_No_Declaration(string value)
    {
        var metadata = new MetadataCollection();
        metadata.Add("x-amz-meta-sha256", value);

        metadata.GetDeclaredSha256().Should().BeNull();
    }

    [Fact]
    public void No_Declaration_Is_Null()
    {
        new MetadataCollection().GetDeclaredSha256().Should().BeNull();
    }

    [Fact]
    public void Setting_A_Declaration_Writes_It_Under_The_Sha256_Key_And_Replaces_Any_Other()
    {
        var metadata = new MetadataCollection();
        metadata.Add("x-amz-meta-sha256", new string('0', 64));

        metadata.SetDeclaredSha256(Hex.ToUpperInvariant());

        metadata.Count.Should().Be(1);
        metadata["x-amz-meta-sha256"].Should().Be(Hex);
        metadata.GetDeclaredSha256().Should().Be(Hex);
    }

    [Fact]
    public void A_Platform_Verified_Copy_Is_Labelled_As_The_Platforms_Own()
    {
        var metadata = new MetadataCollection();

        metadata.SetPlatformVerifiedSha256(Hex.ToUpperInvariant());

        metadata.GetDeclaredSha256().Should().Be(Hex);
        metadata["x-amz-meta-sha256-source"].Should().Be("platform-verified-copy");
        metadata.IsPlatformVerifiedCopy().Should().BeTrue();
    }

    [Fact]
    public void A_Depositors_Declaration_Is_Not_A_Platform_Copy()
    {
        var metadata = new MetadataCollection();
        metadata.Add("x-amz-meta-sha256", Hex);

        metadata.IsPlatformVerifiedCopy().Should().BeFalse();
    }
}
