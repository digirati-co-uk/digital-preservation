using System.Globalization;
using System.Security.Cryptography;
using Amazon.S3;
using Amazon.S3.Model;

namespace Storage.Repository.Common.S3;

/// <param name="Matches">Whether the copy's SHA-256 is the expected one.</param>
/// <param name="CopiedDigest">The copy's SHA-256 as lower-case hex, or null if S3 returned none.</param>
/// <param name="Multipart">Whether the copy was made with a multipart copy.</param>
public record VerifiedCopyResult(bool Matches, string? CopiedDigest, bool Multipart);

/// <summary>
/// Copies one S3 object and checks the copy's SHA-256 against the digest it should have (RFC 009
/// section 3, issue #456). Used by export and by download copies (RFC 011).
///
/// Up to <see cref="SingleCopyMaxBytes"/> (5 GB, S3's limit for one CopyObject) it is a single
/// CopyObject that asks S3 for the copy's SHA-256, as before. Above that, CopyObject fails, so it is
/// a multipart copy (UploadPartCopy), which returns no whole-file SHA-256: the copy is then read
/// back and hashed. Re-reading 10 GB takes time, but above 5 GB it is the only check there is.
/// </summary>
public static class VerifiedCopy
{
    /// <summary>The largest object a single CopyObject can copy.</summary>
    public const long SingleCopyMaxBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// 512 MiB: a 10 GB file is 20 parts. Parts must be at least 5 MiB, except the last, and an
    /// upload has at most <see cref="MaxParts"/>, so <see cref="PartBytesFor"/> raises the part size
    /// for an object too big for 10,000 of these (above about 4.9 TiB).
    /// </summary>
    public const long DefaultPartBytes = 512L * 1024 * 1024;

    /// <summary>S3's limit on the parts in one multipart upload.</summary>
    public const int MaxParts = 10_000;

    /// <summary>The part size to use for an object of <paramref name="size"/> bytes.</summary>
    public static long PartBytesFor(long size, long partBytes = DefaultPartBytes) =>
        Math.Max(partBytes, (size + MaxParts - 1) / MaxParts);

    /// <summary>How many parts are copied at once. Each is a server-side copy, so this is S3's work.</summary>
    public const int PartConcurrency = 4;

    /// <summary>
    /// Copies <paramref name="request"/>'s source to its destination and verifies the copy.
    /// <paramref name="request"/> is used as given for a single copy. For a multipart copy its
    /// destination is used, and its content type, metadata and standard headers when its
    /// MetadataDirective is REPLACE; otherwise the source's are carried over, as CopyObject's default
    /// COPY directive would, except for object tags (see <see cref="CopyStandardHeaders"/>). An
    /// unfinished multipart copy is aborted if anything throws, and a finished one is deleted if
    /// reading it back to verify it throws, so an unverified copy is never left behind. A copy that
    /// reads back with the wrong digest is deleted too, and returned with <c>Matches: false</c> for the
    /// caller to report (#527 review): it carries the expected digest as its label, so left in place it
    /// would be a file labelled with a digest it is known not to have.
    /// A multipart copy has no whole-file SHA-256 from S3, so it is written with
    /// <paramref name="expectedSha256Hex"/> as its SHA-256 label (<c>x-amz-meta-sha256</c>, RFC 009
    /// sections 1 and 3), marked as the platform's own (<c>x-amz-meta-sha256-source:
    /// platform-verified-copy</c>), not a depositor's declaration. An exported deposit's large files
    /// then still carry a digest the deposit reader can use. Metadata can only be set as an object is
    /// written, so it is the expected digest, which the read-back then confirms or the copy is deleted.
    /// </summary>
    /// <param name="expectedSha256Hex">The digest the copy must have, as hex (either case).</param>
    /// <param name="singleCopyMaxBytes">For tests: the size above which a multipart copy is used.</param>
    /// <param name="partBytes">For tests: the size of each part of a multipart copy.</param>
    public static async Task<VerifiedCopyResult> CopyVerified(
        this IAmazonS3 s3Client,
        CopyObjectRequest request,
        string expectedSha256Hex,
        CancellationToken cancellationToken,
        long singleCopyMaxBytes = SingleCopyMaxBytes,
        long partBytes = DefaultPartBytes)
    {
        var source = await s3Client.GetObjectMetadataAsync(new GetObjectMetadataRequest
        {
            BucketName = request.SourceBucket,
            Key = request.SourceKey
        }, cancellationToken);
        var size = source.ContentLength;
        var expected = expectedSha256Hex.ToLowerInvariant();

        if (size <= singleCopyMaxBytes)
        {
            request.ChecksumAlgorithm = ChecksumAlgorithm.SHA256;
            var response = await s3Client.CopyObjectAsync(request, cancellationToken);
            var copied = AwsChecksum.FromBase64ToHex(response.ChecksumSHA256);
            return new VerifiedCopyResult(copied == expected, copied, Multipart: false);
        }

        await MultipartCopy(s3Client, request, source, size, PartBytesFor(size, partBytes), expected, cancellationToken);
        string hashed;
        try
        {
            hashed = await HashObject(s3Client, request.DestinationBucket, request.DestinationKey, cancellationToken);
        }
        catch
        {
            // The copy is complete but unverified. Don't leave it where it can be mistaken for a
            // good one (#512 review): a download would be handed out, an export would keep it.
            await DeleteQuietly(s3Client, request.DestinationBucket, request.DestinationKey);
            throw;
        }
        if (hashed != expected)
        {
            // Not DeleteQuietly: if this copy can't be removed, it stays labelled with a digest it
            // doesn't have, and the caller has to know that, not just that it didn't match.
            try
            {
                await s3Client.DeleteObjectAsync(request.DestinationBucket, request.DestinationKey, CancellationToken.None);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(
                    $"The copy at s3://{request.DestinationBucket}/{request.DestinationKey} read back as {hashed}, " +
                    $"not {expected}, and could not be deleted: it is labelled with a digest it doesn't have.", e);
            }
        }
        return new VerifiedCopyResult(hashed == expected, hashed, Multipart: true);
    }

    /// <summary>
    /// Best-effort cleanup inside a catch: a failure here must never replace the exception that
    /// got us here, which is the one that explains what went wrong.
    /// </summary>
    private static async Task DeleteQuietly(IAmazonS3 s3Client, string bucket, string key)
    {
        try
        {
            await s3Client.DeleteObjectAsync(bucket, key, CancellationToken.None);
        }
        catch
        {
            // Ignored: the original exception is rethrown by the caller.
        }
    }

    private static async Task MultipartCopy(IAmazonS3 s3Client, CopyObjectRequest request,
        GetObjectMetadataResponse source, long size, long partBytes, string expectedSha256Hex,
        CancellationToken cancellationToken)
    {
        var replace = request.MetadataDirective == S3MetadataDirective.REPLACE;
        var initiate = new InitiateMultipartUploadRequest
        {
            BucketName = request.DestinationBucket,
            Key = request.DestinationKey,
            ContentType = replace ? request.ContentType : source.Headers.ContentType
        };
        var metadata = replace ? request.Metadata : source.Metadata;
        foreach (var key in metadata.Keys)
        {
            initiate.Metadata.Add(key, metadata[key]);
        }
        initiate.Metadata.SetPlatformVerifiedSha256(expectedSha256Hex);
        CopyStandardHeaders(initiate, request, source, replace);

        var upload = await s3Client.InitiateMultipartUploadAsync(initiate, cancellationToken);
        try
        {
            var parts = new PartETag[(int)((size + partBytes - 1) / partBytes)];
            await Parallel.ForEachAsync(Enumerable.Range(0, parts.Length),
                new ParallelOptions { MaxDegreeOfParallelism = PartConcurrency, CancellationToken = cancellationToken },
                async (index, ct) =>
                {
                    var first = index * partBytes;
                    var last = Math.Min(first + partBytes, size) - 1;
                    var part = await s3Client.CopyPartAsync(new CopyPartRequest
                    {
                        SourceBucket = request.SourceBucket,
                        SourceKey = request.SourceKey,
                        DestinationBucket = request.DestinationBucket,
                        DestinationKey = request.DestinationKey,
                        UploadId = upload.UploadId,
                        PartNumber = index + 1,
                        FirstByte = first,
                        LastByte = last
                    }, ct);
                    parts[index] = new PartETag(index + 1, part.ETag);
                });

            await s3Client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
            {
                BucketName = request.DestinationBucket,
                Key = request.DestinationKey,
                UploadId = upload.UploadId,
                PartETags = [.. parts]
            }, cancellationToken);
        }
        catch
        {
            // Best effort (#512 review): the abort needs s3:AbortMultipartUpload on the destination,
            // and must never replace the exception that explains the failure. If it doesn't happen,
            // the parts stay until the bucket's abort-incomplete-multipart-upload rule removes them.
            try
            {
                await s3Client.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
                {
                    BucketName = request.DestinationBucket,
                    Key = request.DestinationKey,
                    UploadId = upload.UploadId
                }, CancellationToken.None);
            }
            catch
            {
                // Ignored: the original exception is rethrown below.
            }
            throw;
        }
    }

    /// <summary>
    /// The standard headers CopyObject carries over (or takes from the request, with REPLACE):
    /// Cache-Control, Content-Disposition, Content-Encoding, Content-Language and Expires. They come
    /// from the HEAD already made, so this needs no extra call or permission (#512 review).
    ///
    /// Object tags are not copied. CopyObject copies them by default, but reading them needs
    /// s3:GetObjectTagging on the source, which the Storage API doesn't have on the repository
    /// bucket, and the OCFL objects Fedora writes there carry none. If the repository bucket ever
    /// gets tags, copying them here needs that permission, and s3:PutObjectTagging on the destinations.
    /// </summary>
    private static void CopyStandardHeaders(InitiateMultipartUploadRequest initiate, CopyObjectRequest request,
        GetObjectMetadataResponse source, bool replace)
    {
        var from = replace ? request.Headers : source.Headers;
        initiate.Headers.CacheControl = from.CacheControl;
        initiate.Headers.ContentDisposition = from.ContentDisposition;
        initiate.Headers.ContentEncoding = from.ContentEncoding;
        initiate.Headers.ContentLanguage = replace
            ? request.Headers.ContentLanguage
            : source.Headers.ContentLanguage ?? source.ContentLanguage;
        if (replace)
        {
            initiate.Headers.Expires = request.Headers.Expires;
        }
        else if (DateTime.TryParse(source.ExpiresString, CultureInfo.InvariantCulture,
                     DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var expires))
        {
            initiate.Headers.Expires = expires;
        }
    }

    private static async Task<string> HashObject(IAmazonS3 s3Client, string bucket, string key, CancellationToken cancellationToken)
    {
        using var response = await s3Client.GetObjectAsync(new GetObjectRequest { BucketName = bucket, Key = key }, cancellationToken);
        await using var stream = response.ResponseStream;
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }
}
