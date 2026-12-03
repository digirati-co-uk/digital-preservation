using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using FakeItEasy;
using Storage.Repository.Common.S3;

namespace Storage.API.Tests.S3;

/// <summary>
/// RFC 009 section 3 (#456): a copy up to 5 GB is one CopyObject checked against the SHA-256 S3
/// returns; above that it is a multipart copy, checked by reading the copy back and hashing it.
/// The tests lower the 5 GB threshold and the part size so the multipart path runs on a few bytes.
/// </summary>
public class VerifiedCopyTests
{
    private static readonly byte[] Content = Encoding.UTF8.GetBytes("ten bytes!");
    private static readonly string ContentDigest = Convert.ToHexStringLower(SHA256.HashData(Content));
    private static readonly int?[] ThreePartNumbers = [1, 2, 3];
    private static readonly string[] ThreePartETags = ["etag-1", "etag-2", "etag-3"];

    private readonly IAmazonS3 s3 = A.Fake<IAmazonS3>();
    private readonly ConcurrentBag<CopyPartRequest> partsCopied = [];

    public VerifiedCopyTests()
    {
        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>._, A<CancellationToken>._))
            .Returns(new InitiateMultipartUploadResponse { UploadId = "upload-1" });
        A.CallTo(() => s3.CopyPartAsync(A<CopyPartRequest>._, A<CancellationToken>._))
            .ReturnsLazily((CopyPartRequest r, CancellationToken _) =>
            {
                partsCopied.Add(r);
                return new CopyPartResponse { ETag = $"etag-{r.PartNumber}", PartNumber = r.PartNumber };
            });
    }

    private static CopyObjectRequest Request(S3MetadataDirective? directive = null) => new()
    {
        SourceBucket = "ocfl-bucket",
        SourceKey = "initial/abc/v1/content/big.bin",
        DestinationBucket = "out-bucket",
        DestinationKey = "deposit/big.bin",
        MetadataDirective = directive ?? S3MetadataDirective.COPY,
        ContentType = directive == S3MetadataDirective.REPLACE ? "image/tiff" : null
    };

    private void GivenTheSourceIs(long size, string? contentType = "application/octet-stream", params (string Key, string Value)[] metadata)
    {
        var response = new GetObjectMetadataResponse { ContentLength = size };
        response.Headers.ContentType = contentType;
        foreach (var (key, value) in metadata)
        {
            response.Metadata.Add(key, value);
        }
        A.CallTo(() => s3.GetObjectMetadataAsync(A<GetObjectMetadataRequest>.That.Matches(r =>
                r.BucketName == "ocfl-bucket" && r.Key == "initial/abc/v1/content/big.bin"), A<CancellationToken>._))
            .Returns(response);
    }

    private void GivenTheCopyReadsBackAs(byte[] bytes) =>
        A.CallTo(() => s3.GetObjectAsync(A<GetObjectRequest>.That.Matches(r =>
                r.BucketName == "out-bucket" && r.Key == "deposit/big.bin"), A<CancellationToken>._))
            .ReturnsLazily(() => new GetObjectResponse { ResponseStream = new MemoryStream(bytes) });

    private Task<VerifiedCopyResult> CopyInParts(CopyObjectRequest request, string expected) =>
        s3.CopyVerified(request, expected, CancellationToken.None, singleCopyMaxBytes: 5, partBytes: 4);

    [Fact]
    public async Task A_File_Within_The_Limit_Is_One_Copy_Checked_Against_S3s_SHA256()
    {
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.CopyObjectAsync(A<CopyObjectRequest>._, A<CancellationToken>._))
            .Returns(new CopyObjectResponse { ChecksumSHA256 = Convert.ToBase64String(SHA256.HashData(Content)) });

        var result = await s3.CopyVerified(Request(), ContentDigest, CancellationToken.None);

        result.Should().Be(new VerifiedCopyResult(true, ContentDigest, Multipart: false));
        A.CallTo(() => s3.CopyObjectAsync(A<CopyObjectRequest>.That.Matches(r => r.ChecksumAlgorithm == ChecksumAlgorithm.SHA256),
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Single_Copy_Without_A_Checksum_Does_Not_Match()
    {
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.CopyObjectAsync(A<CopyObjectRequest>._, A<CancellationToken>._)).Returns(new CopyObjectResponse());

        var result = await s3.CopyVerified(Request(), ContentDigest, CancellationToken.None);

        result.Matches.Should().BeFalse();
        result.CopiedDigest.Should().BeNull();
    }

    [Fact]
    public async Task A_File_Over_The_Limit_Is_Copied_In_Parts_Covering_Every_Byte_Once()
    {
        GivenTheSourceIs(Content.Length);
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(), ContentDigest);

        partsCopied.OrderBy(p => p.PartNumber).Select(p => (p.PartNumber, p.FirstByte, p.LastByte))
            .Should().Equal((1, 0L, 3L), (2, 4L, 7L), (3, 8L, 9L));
        partsCopied.Should().OnlyContain(p => p.UploadId == "upload-1" && p.SourceKey == "initial/abc/v1/content/big.bin");
        A.CallTo(() => s3.CompleteMultipartUploadAsync(A<CompleteMultipartUploadRequest>.That.Matches(r =>
                r.UploadId == "upload-1"
                && r.PartETags.Select(p => p.PartNumber).SequenceEqual(ThreePartNumbers)
                && r.PartETags.Select(p => p.ETag).SequenceEqual(ThreePartETags)),
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => s3.CopyObjectAsync(A<CopyObjectRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Multipart_Copy_Is_Verified_By_Reading_It_Back()
    {
        GivenTheSourceIs(Content.Length);
        GivenTheCopyReadsBackAs(Content);

        var result = await CopyInParts(Request(), ContentDigest.ToUpperInvariant());

        result.Should().Be(new VerifiedCopyResult(true, ContentDigest, Multipart: true));
    }

    [Fact]
    public async Task A_Multipart_Copy_That_Reads_Back_Differently_Does_Not_Match()
    {
        GivenTheSourceIs(Content.Length);
        GivenTheCopyReadsBackAs(Encoding.UTF8.GetBytes("ten bytes?"));

        var result = await CopyInParts(Request(), ContentDigest);

        result.Matches.Should().BeFalse();
        result.Multipart.Should().BeTrue();
        result.CopiedDigest.Should().NotBe(ContentDigest);
        // #527 review: it was labelled with the expected digest, so it mustn't be left in place, by an
        // export any more than a download.
        A.CallTo(() => s3.DeleteObjectAsync("out-bucket", "deposit/big.bin", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Mismatched_Copy_That_Cannot_Be_Deleted_Says_So()
    {
        GivenTheSourceIs(Content.Length);
        GivenTheCopyReadsBackAs(Encoding.UTF8.GetBytes("ten bytes?"));
        A.CallTo(() => s3.DeleteObjectAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .ThrowsAsync(new AmazonS3Exception("access denied"));

        var copying = () => CopyInParts(Request(), ContentDigest);

        (await copying.Should().ThrowAsync<InvalidOperationException>())
            .WithMessage("*read back as*could not be deleted*")
            .WithInnerException<AmazonS3Exception>();
    }

    [Fact]
    public async Task A_Multipart_Copy_Whose_Read_Back_Throws_Is_Deleted_And_The_Error_Kept()
    {
        // #512 review: the copy is complete but unverified, and must not be left looking like a good one.
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.GetObjectAsync(A<GetObjectRequest>._, A<CancellationToken>._))
            .Throws(new IOException("connection reset partway through the read-back"));

        var copying = () => CopyInParts(Request(), ContentDigest);

        await copying.Should().ThrowAsync<IOException>().WithMessage("connection reset*");
        A.CallTo(() => s3.CompleteMultipartUploadAsync(A<CompleteMultipartUploadRequest>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => s3.DeleteObjectAsync("out-bucket", "deposit/big.bin", A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Failed_Delete_After_A_Failed_Read_Back_Does_Not_Hide_The_Read_Backs_Error()
    {
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.GetObjectAsync(A<GetObjectRequest>._, A<CancellationToken>._))
            .Throws(new IOException("connection reset"));
        A.CallTo(() => s3.DeleteObjectAsync(A<string>._, A<string>._, A<CancellationToken>._))
            .Throws(new AmazonS3Exception("Access Denied"));

        var copying = () => CopyInParts(Request(), ContentDigest);

        await copying.Should().ThrowAsync<IOException>().WithMessage("connection reset");
    }

    [Fact]
    public async Task An_Abort_That_Fails_Does_Not_Hide_Why_The_Copy_Failed()
    {
        // #512 review: the abort needs s3:AbortMultipartUpload, which a role may not have.
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.CopyPartAsync(A<CopyPartRequest>.That.Matches(r => r.PartNumber == 2), A<CancellationToken>._))
            .Throws(new AmazonS3Exception("SlowDown"));
        A.CallTo(() => s3.AbortMultipartUploadAsync(A<AbortMultipartUploadRequest>._, A<CancellationToken>._))
            .Throws(new AmazonS3Exception("Access Denied"));

        var copying = () => CopyInParts(Request(), ContentDigest);

        await copying.Should().ThrowAsync<AmazonS3Exception>().WithMessage("SlowDown");
    }

    [Fact]
    public async Task A_Failed_Part_Aborts_The_Upload_And_Throws()
    {
        GivenTheSourceIs(Content.Length);
        A.CallTo(() => s3.CopyPartAsync(A<CopyPartRequest>.That.Matches(r => r.PartNumber == 2), A<CancellationToken>._))
            .Throws(new AmazonS3Exception("SlowDown"));

        var copying = () => CopyInParts(Request(), ContentDigest);

        await copying.Should().ThrowAsync<AmazonS3Exception>();
        A.CallTo(() => s3.AbortMultipartUploadAsync(A<AbortMultipartUploadRequest>.That.Matches(r =>
                r.UploadId == "upload-1" && r.BucketName == "out-bucket" && r.Key == "deposit/big.bin"),
            A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        A.CallTo(() => s3.CompleteMultipartUploadAsync(A<CompleteMultipartUploadRequest>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Multipart_Copy_Keeps_The_Sources_Content_Type_And_Metadata_Like_CopyObject_Would()
    {
        GivenTheSourceIs(Content.Length, "audio/mp4", ("x-amz-meta-original-name", "big file.m4a"));
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(), ContentDigest);

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.BucketName == "out-bucket" && r.Key == "deposit/big.bin"
                && r.ContentType == "audio/mp4"
                && r.Metadata["original-name"] == "big file.m4a"), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Multipart_Copy_Uses_The_Requests_Content_Type_When_It_Replaces_Metadata()
    {
        GivenTheSourceIs(Content.Length, "application/octet-stream", ("x-amz-meta-original-name", "big file.m4a"));
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(S3MetadataDirective.REPLACE), ContentDigest);

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.ContentType == "image/tiff" && r.Metadata.Count == 2 && r.Metadata["sha256"] == ContentDigest),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Multipart_Copy_Keeps_The_Sources_Standard_Headers_Like_CopyObject_Would()
    {
        var source = new GetObjectMetadataResponse { ContentLength = Content.Length, ContentLanguage = "en-GB",
            ExpiresString = "Wed, 21 Oct 2026 07:28:00 GMT" };
        source.Headers.ContentType = "audio/mp4";
        source.Headers.CacheControl = "max-age=3600";
        source.Headers.ContentDisposition = "attachment; filename=\"big file.m4a\"";
        source.Headers.ContentEncoding = "identity";
        A.CallTo(() => s3.GetObjectMetadataAsync(A<GetObjectMetadataRequest>._, A<CancellationToken>._)).Returns(source);
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(), ContentDigest);

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.Headers.CacheControl == "max-age=3600"
                && r.Headers.ContentDisposition == "attachment; filename=\"big file.m4a\""
                && r.Headers.ContentEncoding == "identity"
                && r.Headers.ContentLanguage == "en-GB"
                && r.Headers.Expires == new DateTime(2026, 10, 21, 7, 28, 0, DateTimeKind.Utc)), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Multipart_Copy_Takes_Standard_Headers_From_The_Request_When_It_Replaces_Metadata()
    {
        var source = new GetObjectMetadataResponse { ContentLength = Content.Length, ContentLanguage = "en-GB" };
        source.Headers.CacheControl = "max-age=3600";
        A.CallTo(() => s3.GetObjectMetadataAsync(A<GetObjectMetadataRequest>._, A<CancellationToken>._)).Returns(source);
        GivenTheCopyReadsBackAs(Content);
        var request = Request(S3MetadataDirective.REPLACE);
        request.Headers.ContentDisposition = "attachment";

        await CopyInParts(request, ContentDigest);

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.Headers.ContentDisposition == "attachment"
                && r.Headers.CacheControl == null
                && r.Headers.ContentLanguage == null), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(10L * 1024 * 1024 * 1024)]             // the 10 GB file RFC 009 tests with
    [InlineData(5L * 1024 * 1024 * 1024 * 1024)]       // S3's largest object, 5 TiB
    public void Parts_Fit_S3s_Limits(long size)
    {
        var partBytes = VerifiedCopy.PartBytesFor(size);

        partBytes.Should().BeGreaterThanOrEqualTo(5L * 1024 * 1024, "every part but the last must be at least 5 MiB");
        partBytes.Should().BeLessThanOrEqualTo(5L * 1024 * 1024 * 1024, "a part can be at most 5 GiB");
        ((size + partBytes - 1) / partBytes).Should().BeLessThanOrEqualTo(VerifiedCopy.MaxParts);
    }

    [Fact]
    public void A_10_GB_File_Is_20_Parts_Of_512_MiB() =>
        VerifiedCopy.PartBytesFor(10L * 1024 * 1024 * 1024).Should().Be(VerifiedCopy.DefaultPartBytes);

    /// <summary>
    /// RFC 009 sections 1 and 3 (#492): a multipart copy has no whole-file SHA-256 from S3, so it
    /// carries the digest as declared metadata, which the deposit reader uses for an exported file.
    /// </summary>
    [Fact]
    public async Task A_Multipart_Copy_Declares_The_Expected_Digest_In_Lower_Case()
    {
        GivenTheSourceIs(Content.Length, "audio/mp4", ("x-amz-meta-original-name", "big file.m4a"));
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(), ContentDigest.ToUpperInvariant());

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.Metadata["sha256"] == ContentDigest && r.Metadata["sha256-source"] == "platform-verified-copy"
                && r.Metadata["original-name"] == "big file.m4a"),
                A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task A_Multipart_Copy_Replaces_A_Declared_Digest_It_Was_Copied_With()
    {
        GivenTheSourceIs(Content.Length, "audio/mp4", ("x-amz-meta-sha256", new string('0', 64)));
        GivenTheCopyReadsBackAs(Content);

        await CopyInParts(Request(), ContentDigest);

        A.CallTo(() => s3.InitiateMultipartUploadAsync(A<InitiateMultipartUploadRequest>.That.Matches(r =>
                r.Metadata["sha256"] == ContentDigest && r.Metadata.Count == 2), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }
}
