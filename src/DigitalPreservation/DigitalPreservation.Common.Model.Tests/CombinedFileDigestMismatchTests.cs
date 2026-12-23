using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using FluentAssertions;

namespace DigitalPreservation.Common.Model.Tests;

/// <summary>
/// Issue #594: a deposit file whose own digest differs from the METS is a mismatch whether or not
/// a pipeline tool has described the file. It used to be one only for a scanned file, so the deposit
/// page showed nothing wrong until the diff refused the file.
/// </summary>
public class CombinedFileDigestMismatchTests
{
    private const string LocalPath = "objects/file.txt";
    private static readonly string OldDigest = new('a', 64);
    private static readonly string NewDigest = new('b', 64);
    private static readonly string OtherDigest = new('c', 64);

    [Fact]
    public void An_Unscanned_File_With_A_Different_Digest_Is_A_Mismatch()
    {
        var combined = new CombinedFile(DepositFile(NewDigest), MetsFile(OldDigest));

        var mismatch = combined.MisMatches.Should().ContainSingle().Subject;
        mismatch.Field.Should().Be("Digest");
        mismatch.ValueInDeposit.Should().Be(NewDigest);
        mismatch.ValueInMets.Should().Be(OldDigest);
    }

    [Fact]
    public void An_Unscanned_File_With_The_Same_Digest_Is_Not_A_Mismatch()
    {
        new CombinedFile(DepositFile(OldDigest), MetsFile(OldDigest)).MisMatches.Should().BeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void An_Unscanned_File_Missing_Either_Digest_Is_Not_A_Mismatch(bool inDeposit, bool inMets)
    {
        var combined = new CombinedFile(
            DepositFile(inDeposit ? NewDigest : null),
            MetsFile(inMets ? OldDigest : null));

        combined.MisMatches.Should().BeEmpty();
    }

    [Fact]
    public void A_Scanned_File_With_A_Different_Digest_Is_Reported_Once()
    {
        var combined = new CombinedFile(DepositFile(NewDigest, toolDigest: NewDigest), MetsFile(OldDigest));

        combined.MisMatches.Should().ContainSingle().Which.ValueInDeposit.Should().Be(NewDigest);
    }

    [Fact]
    public void A_File_Replaced_Since_It_Was_Scanned_Is_A_Mismatch()
    {
        // The tool output still describes the old file, so it agrees with the METS; the file doesn't.
        var combined = new CombinedFile(DepositFile(NewDigest, toolDigest: OldDigest), MetsFile(OldDigest));

        combined.MisMatches.Should().ContainSingle().Which.ValueInDeposit.Should().Be(NewDigest);
    }

    [Fact]
    public void A_Tool_Digest_That_Differs_Is_Still_A_Mismatch_When_The_File_Agrees_With_The_Mets()
    {
        var combined = new CombinedFile(DepositFile(OldDigest, toolDigest: OtherDigest), MetsFile(OldDigest));

        combined.MisMatches.Should().ContainSingle().Which.ValueInDeposit.Should().Be(OtherDigest);
    }

    [Theory]
    [InlineData("mets.xml")]
    [InlineData("metadata/siegfried/siegfried.csv")]
    public void The_Mets_And_Metadata_Files_Are_Still_Left_Out(string localPath)
    {
        var combined = new CombinedFile(DepositFile(NewDigest, localPath: localPath), MetsFile(OldDigest, localPath));

        combined.MisMatches.Should().BeEmpty();
    }

    private static WorkingFile DepositFile(string? digest, string? toolDigest = null, string localPath = LocalPath)
    {
        var file = new WorkingFile
        {
            LocalPath = localPath, ContentType = "text/plain", Digest = digest, DigestSource = DigestSources.S3, Size = 10
        };
        if (toolDigest != null)
        {
            file.Metadata.Add(FileFormat("Siegfried", toolDigest));
        }
        return file;
    }

    private static WorkingFile MetsFile(string? digest, string localPath = LocalPath) => new()
    {
        LocalPath = localPath, ContentType = "text/plain", Digest = digest, Size = 10,
        Metadata = [FileFormat("METS", digest)]
    };

    private static FileFormatMetadata FileFormat(string source, string? digest) => new()
    {
        Source = source, Digest = digest, ContentType = "text/plain", FormatName = "Plain Text File",
        PronomKey = "x-fmt/111", Size = 10
    };
}
