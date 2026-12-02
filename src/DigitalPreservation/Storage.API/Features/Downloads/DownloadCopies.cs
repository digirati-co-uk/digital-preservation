using Amazon.S3;
using Amazon.S3.Model;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Download;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Storage;
using DigitalPreservation.Utils;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Storage.API.Fedora;
using Storage.Repository.Common;
using Storage.Repository.Common.S3;

namespace Storage.API.Features.Downloads;

/// <summary>
/// The copies of preserved files that people have asked to download. Each is a copy of one file,
/// in the downloads bucket under its request's id: <c>{id}/{file name}</c>. Nothing is ever handed
/// out from the repository's own bucket.
/// </summary>
public class DownloadCopies(
    IAmazonS3 s3Client,
    IStorageMapper storageMapper,
    IOptions<DownloadOptions> options,
    ILogger<DownloadCopies> logger)
{
    private string Bucket => options.Value.Bucket!;

    public bool HasBucket => options.Value.Bucket.HasText();

    /// <summary>Finds the file in the repository, without copying anything.</summary>
    public async Task<Result<DownloadCopyJob>> Locate(DownloadCopy copy)
    {
        if (copy.Id.Length == 0 || !copy.Id.All(char.IsAsciiLetterOrDigit))
        {
            return Result.FailNotNull<DownloadCopyJob>(ErrorCodes.BadRequest, "The id must be letters and digits only.");
        }
        if (copy.Name is "" or "." or ".." || copy.Name.Contains('/') || copy.Name.Contains('\\'))
        {
            return Result.FailNotNull<DownloadCopyJob>(ErrorCodes.BadRequest, "The name must be a file name, not a path.");
        }

        StorageMap storageMap;
        try
        {
            storageMap = await storageMapper.GetStorageMap(copy.ArchivalGroup);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Could not read the storage map for {ArchivalGroup}", copy.ArchivalGroup);
            return Result.FailNotNull<DownloadCopyJob>(ErrorCodes.NotFound, $"No Archival Group at {copy.ArchivalGroup}");
        }

        if (storageMap.Hashes.TryGetValue(copy.Digest, out var pathInObject))
        {
            return Result.OkNotNull(new DownloadCopyJob(copy, storageMap.Root, $"{storageMap.ObjectPath}/{pathInObject}"));
        }
        return Result.FailNotNull<DownloadCopyJob>(ErrorCodes.NotFound,
            $"No file with digest {copy.Digest} in the current version of {copy.ArchivalGroup}");
    }

    /// <summary>
    /// Copies the file, then checks the copy's SHA-256 against the file's digest: the one S3 computes
    /// for a single copy, or, above 5 GB, one from reading the multipart copy back (RFC 009, #456).
    /// A copy that does not match is removed, so a copy that is there and ready is a good one.
    ///
    /// Above 5 GB the copy exists for minutes before it is verified, so it is marked as copying
    /// (<see cref="MarkerKey"/>) until it passes, and isn't ready or linked while marked (#512
    /// review). The marker is in S3, not in memory, so it survives a restart of this service and
    /// holds across instances: a copy whose verification never finished stays marked, is never
    /// handed out, and expires with the bucket's lifecycle rule.
    /// </summary>
    public async Task Copy(DownloadCopyJob job, CancellationToken cancellationToken)
    {
        var copy = job.Copy;
        var request = new CopyObjectRequest
        {
            SourceBucket = job.SourceBucket,
            SourceKey = job.SourceKey,
            DestinationBucket = Bucket,
            DestinationKey = $"{copy.Id}/{copy.Name}",
            MetadataDirective = S3MetadataDirective.REPLACE,
            ContentType = copy.ContentType ?? "application/octet-stream"
        };
        await s3Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = Bucket,
            Key = MarkerKey(copy.Id),
            ContentBody = string.Empty
        }, cancellationToken);

        // If this throws, the marker stays: whatever is under the id was never verified, so it must
        // not be handed out. CopyVerified has already removed a multipart copy it couldn't verify.
        var copied = await s3Client.CopyVerified(request, copy.Digest, cancellationToken);
        if (copied.Matches)
        {
            await s3Client.DeleteObjectAsync(Bucket, MarkerKey(copy.Id), cancellationToken);
            logger.LogInformation("Copied {Digest} for download {Id}{How}", copy.Digest, copy.Id,
                copied.Multipart ? " (multipart)" : "");
            return;
        }

        logger.LogError("Removing the copy for download {Id}: its digest is {CopiedDigest}, not {Digest}",
            copy.Id, copied.CopiedDigest, copy.Digest);
        await Delete(copy.Id, cancellationToken);
    }

    /// <summary>Ready means there is a copy, and it isn't still being copied or verified.</summary>
    public async Task<bool> IsReady(string id, CancellationToken cancellationToken) =>
        await FindKey(id, cancellationToken) is not null && !await IsMarkedCopying(id, cancellationToken);

    /// <summary>A signed link to the copy, or null if there is no copy, or it isn't verified yet.</summary>
    public async Task<DownloadLink?> GetLink(string id, CancellationToken cancellationToken)
    {
        var key = await FindKey(id, cancellationToken);
        if (key is null || await IsMarkedCopying(id, cancellationToken))
        {
            return null;
        }

        var attachment = new ContentDispositionHeaderValue("attachment");
        attachment.SetHttpFileName(key[(id.Length + 1)..]);
        var expires = DateTime.UtcNow.AddSeconds(options.Value.LinkLifetimeSeconds);
        var url = await s3Client.GetPreSignedURLAsync(new GetPreSignedUrlRequest
        {
            BucketName = Bucket,
            Key = key,
            Verb = HttpVerb.GET,
            Expires = expires,
            ResponseHeaderOverrides = { ContentDisposition = attachment.ToString() }
        });
        return new DownloadLink { Url = new Uri(url), Expires = expires };
    }

    public async Task Delete(string id, CancellationToken cancellationToken)
    {
        var key = await FindKey(id, cancellationToken);
        if (key is not null)
        {
            await s3Client.DeleteObjectAsync(Bucket, key, cancellationToken);
        }
        await s3Client.DeleteObjectAsync(Bucket, MarkerKey(id), cancellationToken);
    }

    /// <summary>
    /// The marker for a copy being made: <c>{id}.copying</c>, beside the copy's <c>{id}/</c> folder
    /// rather than in it. Ids are letters and digits only, so it can't collide with a copy or another
    /// id, and <see cref="FindKey"/> never sees it.
    /// </summary>
    internal static string MarkerKey(string id) => $"{id}.copying";

    private async Task<bool> IsMarkedCopying(string id, CancellationToken cancellationToken)
    {
        var marker = MarkerKey(id);
        var listing = await s3Client.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = Bucket, Prefix = marker, MaxKeys = 1 }, cancellationToken);
        return listing.S3Objects?.Any(o => o.Key == marker) == true;
    }

    private async Task<string?> FindKey(string id, CancellationToken cancellationToken)
    {
        var listing = await s3Client.ListObjectsV2Async(
            new ListObjectsV2Request { BucketName = Bucket, Prefix = id + "/", MaxKeys = 1 }, cancellationToken);
        return listing.S3Objects?.FirstOrDefault()?.Key;
    }
}
