﻿using Amazon.S3;
using Amazon.S3.Model;

namespace Storage.Repository.Common;

public static class AwsChecksum
{
    /// <summary>
    /// Read the SHA256 Checksum from the S3 Object's metadata
    /// We want to use hexadecimal representations so we convert from the base64 returned by AWS
    /// </summary>
    /// <remarks>
    /// Null when S3's SHA-256 is not the file's own: see <see cref="WholeFileSha256ToHex"/>.
    /// </remarks>
    public static async Task<string?> GetHexChecksumAsync(IAmazonS3 s3Client, string bucket, string key)
    {
        var objAttrsRequest = new GetObjectAttributesRequest
        {
            BucketName = bucket,
            Key = key,
            ObjectAttributes = [ObjectAttributes.Checksum]
        };
        var objAttrsResponse = await s3Client.GetObjectAttributesAsync(objAttrsRequest);
        return WholeFileSha256ToHex(
            objAttrsResponse?.Checksum?.ChecksumSHA256,
            objAttrsResponse?.Checksum?.ChecksumType);
    }

    /// <summary>
    /// The file's SHA-256 in hex, from S3's ChecksumSHA256, or null when S3's value is not the
    /// file's SHA-256 (RFC 009, decision A).
    /// </summary>
    /// <remarks>
    /// A multipart upload with a SHA-256 checksum - <c>aws s3 cp --checksum-algorithm SHA256</c> for
    /// anything over 8 MB - gets a <see cref="ChecksumType.COMPOSITE"/> checksum: a hash of the parts'
    /// hashes followed by <c>-</c> and the number of parts, such as <c>28x0…W3M=-3</c>. It is no
    /// digest of the file at all, and can't be made into one, so it is ignored rather than read as a
    /// wrong digest. The file's digest then comes from a BagIt manifest, a supplied METS or the
    /// pipeline, as for any upload without a SHA-256. Before #492, decoding the <c>-3</c> threw, and
    /// one such file made its whole deposit unreadable.
    /// The suffix is checked as well as the type, for an object whose checksum type isn't reported.
    /// </remarks>
    public static string? WholeFileSha256ToHex(string? checksumSha256, ChecksumType? checksumType)
    {
        if (checksumType == ChecksumType.COMPOSITE || IsComposite(checksumSha256))
        {
            return null;
        }
        return FromBase64ToHex(checksumSha256);
    }

    /// <summary>
    /// Null for missing input, and for anything that isn't plain base64 - so one odd checksum can
    /// never throw, and take a whole deposit's file listing down with it (#492).
    /// </summary>
    public static string? FromBase64ToHex(string? base64Sha256)
    {
        if (string.IsNullOrWhiteSpace(base64Sha256))
        {
            return null;
        }
        var bytes = new byte[base64Sha256.Length];
        return Convert.TryFromBase64String(base64Sha256, bytes, out var written)
            ? Convert.ToHexStringLower(bytes, 0, written)
            : null;
    }

    // Base64 never contains '-', and a composite checksum always ends with "-<parts>".
    private static bool IsComposite(string? checksum) => checksum?.Contains('-') == true;
}
