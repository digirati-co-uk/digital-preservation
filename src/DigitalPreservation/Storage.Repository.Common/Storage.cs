using System.Net;
using System.Text.Json;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Storage.Repository.Common.S3;

namespace Storage.Repository.Common;

public class Storage(
    IAmazonS3 s3Client,
    IOptions<AwsStorageOptions> options,
    ILogger<Storage> logger) : IStorage
{
    private readonly AwsStorageOptions options = options.Value;

    public async Task<Result<Uri>> GetWorkingFilesLocation(string idPart, TemplateType templateType, string? workingRoot = null, bool createMetadataFolders = true)
    {
        // workingRoot is a bucket name here: per-caller deposit routing (RFC-0001 §8), e.g. Goobi
        // deposits carved out in a Goobi-only bucket. The default bucket only matters at this
        // moment of creation - everything afterwards locates the deposit from its own Files URI.
        var bucket = workingRoot ?? options.DefaultWorkingBucket;
        var key = "deposits/" + idPart + "/";
        if (await Exists(key, bucket))
        {
            return Result.FailNotNull<Uri>(ErrorCodes.Conflict, $"The deposit file location for {idPart} already exists.");
        }
        var pReq = new PutObjectRequest
        {
            BucketName = bucket,
            Key = key
        };
        var pResp = await s3Client.PutObjectAsync(pReq);
        if (pResp.HttpStatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
        {
            var root = WorkingDirectory.RootDirectory();
            switch (templateType)
            {
                case TemplateType.RootLevel:
                    await PutDirectory(bucket, FolderNames.Objects, key, root);
                    if (createMetadataFolders)
                    {
                        var metadataDirRoot = await PutDirectory(bucket, FolderNames.Metadata, key, root);
                        await PutDirectory(bucket, FolderNames.AdHoc, key + metadataDirRoot.Name + "/", metadataDirRoot);
                    }
                    break;
                case TemplateType.BagIt:
                {
                    var dataDir = await PutDirectory(bucket, FolderNames.BagItData, key, root);
                    var dataKey = $"{key}{FolderNames.BagItData}/";
                    await PutDirectory(bucket, FolderNames.Objects, dataKey, dataDir);
                    if (createMetadataFolders)
                    {
                        var metadataDir = await PutDirectory(bucket, FolderNames.Metadata, dataKey, dataDir);
                        await PutDirectory(bucket, FolderNames.AdHoc, dataKey + metadataDir.Name + "/", metadataDir);
                    }
                    break;
                }
            }
            var depositFileSystemKey = key + IStorage.DepositFileSystem;
            var writeDepositFileSystemResult = await WriteDepositFileSystem(bucket, depositFileSystemKey, root);
            if (writeDepositFileSystemResult.Failure)
            {
                return Result.Generify<Uri>(writeDepositFileSystemResult);
            }
            return Result.OkNotNull(pReq.GetS3Uri());
        }
        var failResult = ResultHelpers.FailFromAwsStatusCode<Uri>(pResp.HttpStatusCode, "Could not create deposit file location.", pReq.GetS3Uri());
        return Result.Generify<Uri>(failResult);
    }

    private async Task<WorkingDirectory> PutDirectory(string bucket, string name, string parentKey, WorkingDirectory parentWorkingDirectory)
    {
        var por = new PutObjectRequest
        {
            BucketName = bucket,
            Key = $"{parentKey}{name}/"
        };
        por.Metadata.SetOriginalName(name);
        await s3Client.PutObjectAsync(por);
        var workingDirectory = new WorkingDirectory
        {
            LocalPath = $"{parentWorkingDirectory.LocalPath}/{name}",
            Modified = parentWorkingDirectory.Modified,
            Name = name
        };
        parentWorkingDirectory.Directories.Add(workingDirectory);
        return workingDirectory;
    }

    private async Task<Result> WriteDepositFileSystem(string bucket, string key, WorkingDirectory wd, CancellationToken cancellationToken = default)
    {
        wd.Modified = DateTime.UtcNow;
        // make sure the key itself is in the WorkingDirectory
        var depositFileSystemInWorkingDirectory = wd.Files.SingleOrDefault(f => f.LocalPath == key.GetSlug());
        if (depositFileSystemInWorkingDirectory == null)
        {
            wd.Files.Add(new WorkingFile
            {
                LocalPath = key.GetSlug(),
                ContentType = "application/json",
                Name = key.GetSlug(),
                Modified = DateTime.UtcNow
            });
        }
        OrderAlphanumerically(wd);
        var pReqDepositFileSystem = new PutObjectRequest
        {
            BucketName = bucket,
            Key = key,
            ContentType = "application/json",
            ContentBody = JsonSerializer.Serialize(wd),
            ChecksumAlgorithm = ChecksumAlgorithm.SHA256
        };
        pReqDepositFileSystem.Metadata.SetOriginalName(key.GetSlug());
        try
        {
            var resp = await s3Client.PutObjectAsync(pReqDepositFileSystem, cancellationToken);
            if (resp.HttpStatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
            {
                return Result.Ok();
            }
            return ResultHelpers.FailFromAwsStatusCode<WorkingDirectory>(resp.HttpStatusCode, "Unable to write Deposit File System File.", pReqDepositFileSystem.GetS3Uri());
        }
        catch (AmazonS3Exception s3E)
        {
            return ResultHelpers.FailFromS3Exception<WorkingDirectory>(s3E, "Unable to write Deposit File System File.", pReqDepositFileSystem.GetS3Uri());
        }
    }


    private GetObjectRequest MakeGetRequest(string key, string? bucket = null)
    {
        return new GetObjectRequest
        {
            BucketName = bucket ?? options.DefaultWorkingBucket,
            Key = key
        };
    }

    public async Task<bool> Exists(Uri fileOrFolder)
    {
        var s3Location = new AmazonS3Uri(fileOrFolder);
        return await Exists(s3Location.GetKeyFromLocalPath(fileOrFolder), s3Location.Bucket);
    }

    private async Task<bool> Exists(string key, string? bucket = null)
    {
        var req = MakeGetRequest(key, bucket);
        try
        {
            var resp = await s3Client.GetObjectAsync(req);
            if (resp.HttpStatusCode == HttpStatusCode.OK)
            {
                return true;
            }
            throw new InvalidOperationException("AWS returned status code: " + resp.HttpStatusCode + " from GetObjectRequest");
        }
        catch (AmazonS3Exception s3E)
        {
            if (s3E.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
            throw;
        }
    }

    public async Task<List<Uri>> GetListing(Uri root, string? subPath = null)
    {
        var parts = subPath?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        foreach (var part in parts)
        {
            root = root.AppendEscapedSlug(part);
        }
        var s3Uri = new AmazonS3Uri(root);
        var allObjects = await ListAllS3Objects(s3Uri, CancellationToken.None);
        return allObjects.Select(s3Object => s3Object.GetS3Uri()).ToList();
    }

    public async Task<Result<WorkingDirectory>> AddToDepositFileSystem(Uri location, WorkingDirectory directoryToAdd, CancellationToken cancellationToken)
    {
        try
        {
            var currentResult = await ReadDepositFileSystem(location, cancellationToken);
            if (currentResult.Success)
            {
                var root = currentResult.Value!;
                var newDir = root.FindDirectory(directoryToAdd.LocalPath, true);
                newDir!.Name = directoryToAdd.Name; // should have been created along path
                newDir.Modified = directoryToAdd.Modified;
                var saveResult = await SaveDepositFileSystem(location, root, cancellationToken);
                return saveResult.Success ? Result.OkNotNull(root) : Result.Generify<WorkingDirectory>(saveResult);
            }
            return Result.FailNotNull<WorkingDirectory>(currentResult.ErrorCode!, currentResult.ErrorMessage);
        }
        catch (AmazonS3Exception s3E)
        {
            var exResult = ResultHelpers.FailFromS3Exception<WorkingDirectory>(s3E, "Could not add directory to Deposit files", location);
            return Result.Generify<WorkingDirectory>(exResult);
        }
    }

    public async Task<Result<WorkingDirectory>> AddToDepositFileSystem(Uri location, WorkingFile fileToAdd, CancellationToken cancellationToken)
    {
        try
        {
            var currentResult = await ReadDepositFileSystem(location, cancellationToken);
            if (currentResult.Success)
            {
                var root = currentResult.Value!;
                // Going to set create to true here (it was false) otherwise you can't add to a METS-only file layout.
                var parentDir = root.FindDirectory(fileToAdd.LocalPath.GetParent(), true);
                if (parentDir == null)
                {
                    return Result.FailNotNull<WorkingDirectory>(ErrorCodes.NotFound, "Parent directory does not exist");
                }
                parentDir.Files.Add(fileToAdd);
                var saveResult = await SaveDepositFileSystem(location, root, cancellationToken);
                return saveResult.Success ? Result.OkNotNull(root) : Result.Generify<WorkingDirectory>(saveResult);
            }
            return Result.FailNotNull<WorkingDirectory>(currentResult.ErrorCode!, currentResult.ErrorMessage);
        }
        catch (AmazonS3Exception s3E)
        {
            var exResult = ResultHelpers.FailFromS3Exception<WorkingDirectory>(s3E, "Could not add file to Deposit files", location);
            return Result.Generify<WorkingDirectory>(exResult);
        }
    }
    
    
    private async Task<Result> SaveDepositFileSystem(Uri location, WorkingDirectory root,
        CancellationToken cancellationToken = default)
    {
        var s3Location = new AmazonS3Uri(location);
        var key = StringUtils.BuildPath(false, s3Location.Key, IStorage.DepositFileSystem);
        var saveResult = await WriteDepositFileSystem(s3Location.Bucket, key, root, cancellationToken);
        return saveResult;
    }

    public async Task<Result> DeleteFromDepositFileSystem(Uri location, string path, bool errorIfNotFound, CancellationToken cancellationToken)
    {
        var wdResult = await ReadDepositFileSystem(location, cancellationToken);
        if (wdResult.Success)
        {
            bool somethingWasRemoved = false;
            var root = wdResult.Value!;
            var dir = root.FindDirectory(path, false);
            if (dir != null)
            {
                // dir is the directory to be deleted
                var parentOfDir = root.FindDirectory(path.GetParent(), false);
                somethingWasRemoved = parentOfDir!.Directories.Remove(dir);
            }
            else
            {
                var parentOfFile = root.FindDirectory(path.GetParent(), false);
                if (parentOfFile != null)
                {
                    var file = parentOfFile.Files.SingleOrDefault(f => f.LocalPath == path);
                    if (file != null)
                    {
                        somethingWasRemoved = parentOfFile.Files.Remove(file);
                    }
                }
            }
            if (somethingWasRemoved)
            {
                var saveResult = await SaveDepositFileSystem(location, root, cancellationToken);
                return saveResult;
            }

            if (errorIfNotFound)
            {
                return Result.Fail(ErrorCodes.NotFound, "Could not delete path from METS: " + path);
            }
        }
        return wdResult;
    }

    public async Task<Result<WorkingDirectory?>> ReadDepositFileSystem(Uri location, CancellationToken cancellationToken)
    {
        var s3Location = new AmazonS3Uri(location);
        var gor = new GetObjectRequest
        {
            BucketName = s3Location.Bucket,
            Key = StringUtils.BuildPath(false, s3Location.Key, IStorage.DepositFileSystem)
        };
        try
        {
            var resp = await s3Client.GetObjectAsync(gor, cancellationToken);
            if (resp.HttpStatusCode == HttpStatusCode.OK)
            {
                var wd = await JsonSerializer.DeserializeAsync<WorkingDirectory>(
                    resp.ResponseStream,
                    cancellationToken: cancellationToken);
                // OrderAlphanumerically(wd!); Should never have to do this, always saved after calling this
                return Result.Ok(wd);
            }
            var failResult = ResultHelpers.FailFromAwsStatusCode<WorkingDirectory>(
                resp.HttpStatusCode, "Could not read METS location", gor.GetS3Uri());
            return failResult;
        }
        catch (AmazonS3Exception s3E)
        {
            var exResult = ResultHelpers.FailFromS3Exception<WorkingDirectory>(s3E, "Could not read METS location", gor.GetS3Uri());
            return exResult;
        }
        catch (Exception e)
        {
            return Result.Fail<WorkingDirectory?>(ErrorCodes.UnknownError, e.Message);
        }
    }

    /// <summary>
    /// The source of a SHA-256 declared in an object's metadata (decision B, #492): the platform's
    /// own label on a verified copy, which is not a depositor's declaration (#528 review), or else the
    /// depositor's S3 metadata.
    /// </summary>
    private static string DeclaredSourceFor(MetadataCollection metadata) =>
        metadata.IsPlatformVerifiedCopy() ? DigestSources.PlatformVerifiedCopy : DigestSources.S3Metadata;

    public async Task<Result<WorkingDirectory?>> GenerateDepositFileSystem(
        Uri location, 
        bool writeToStorage, 
        Action<WorkingBase>? decorator,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("Generating deposit file system in {Location}", location);
        try
        {
            var s3Location = new AmazonS3Uri(location);
            var s3Objects = await ListAllS3Objects(s3Location, cancellationToken);
            var top = WorkingDirectory.RootDirectory();

            // Create the directories
            foreach (var s3Object in s3Objects.OrderBy(o => o.Key.Replace('/', '~')))
            {
                if (s3Object.Key == s3Location.Key)
                {
                    continue; // we don't want the deposit root itself, we already have that in top
                }

                // TODO: If there's any way we can avoid this, by returning the properties we
                // are interested in just from the ListObjects request, then we should do that.
                // But I don't think we can avoid it.
                // Keep a files table for uploaded files.
                // They are the only ones that can get away without providing a sha256 checksum in metadata
                // (they'll acquire one from a pipeline, but they have come from a desktop, rather than
                // bitcurator etc where they have been checksummed at source)
                var gomReq = new GetObjectMetadataRequest
                {
                    BucketName = s3Location.Bucket,
                    Key = s3Object.Key,
                    ChecksumMode = ChecksumMode.ENABLED
                };
                var metadataResponse = await s3Client.GetObjectMetadataAsync(gomReq, cancellationToken);
                var metadata = metadataResponse.Metadata;
                
                var path = s3Object.Key.RemoveStart(s3Location.Key)!;
                if (path.EndsWith('/'))
                {
                    var dir = top.FindDirectory(path, true);
                    dir!.Modified = s3Object.LastModified!.Value.ToUniversalTime(); // will have been created
                    if (metadata == null) continue;
                    var dirOriginalName = metadata.GetOriginalName();
                    if (dirOriginalName != null)
                    {
                        dir.Name = dirOriginalName;
                    }
                    decorator?.Invoke(dir);
                }
                else
                {
                    // a file
                    var dir = top.FindDirectory(path.GetParent(), true);
                    var wf = new WorkingFile
                    {
                        LocalPath = path,
                        ContentType = "?",
                        Size = s3Object.Size,
                        Modified = s3Object.LastModified!.Value.ToUniversalTime()
                    };
                    // need to get these from METS-like
                    wf.ContentType = metadataResponse.Headers.ContentType;
                    // Only a SHA-256 of the whole file: a multipart upload's COMPOSITE checksum is not
                    // the file's digest. Without one, a SHA-256 declared in the object's metadata
                    // (RFC 009, decision A; #492).
                    var observed = AwsChecksum.WholeFileSha256ToHex(
                        metadataResponse.ChecksumSHA256, metadataResponse.ChecksumType);
                    var declared = metadata?.GetDeclaredSha256();
                    var declaredSource = declared is null ? null : DeclaredSourceFor(metadata!);
                    wf.Digest = observed ?? declared;
                    // Recorded, and written to the METS, as the digest's source (decision B, #492).
                    wf.DigestSource = observed is not null ? DigestSources.S3 : declaredSource;
                    var fileOriginalName = metadata?.GetOriginalName();
                    if (fileOriginalName != null)
                    {
                        wf.Name = fileOriginalName;
                    }

                    decorator?.Invoke(wf);
                    // Both digests, when S3 has its own and the object also declares one (#492, Tom's
                    // decision): kept as a digest source, so they must agree. Added after the decorator,
                    // which replaces the file's metadata. A disagreement stops the deposit at the diff;
                    // it doesn't stop the deposit being read.
                    if (observed is not null && declared is not null)
                    {
                        wf.Metadata.Add(new DigestMetadata
                        {
                            Source = declaredSource!,
                            Digest = declared,
                            Timestamp = wf.Modified
                        });
                    }
                    dir!.Files.Add(wf);
                }
            }

            OrderAlphanumerically(top);
            
            if (writeToStorage)
            {
                var writeResult = await WriteDepositFileSystem(s3Location.Bucket, s3Location.Key + IStorage.DepositFileSystem, top, cancellationToken);
                return writeResult.Success ? Result.Ok(top) : Result.Generify<WorkingDirectory?>(writeResult);
            }
            
            return Result.Ok(top);

        }
        catch (Exception e)
        {
            logger.LogError(e, "Exception in generating file system");
            return Result.Fail<WorkingDirectory>(ErrorCodes.UnknownError, e.Message);
        }
    }

    private async Task<List<S3Object>> ListAllS3Objects(AmazonS3Uri location, CancellationToken cancellationToken)
    {
        var listReq = new ListObjectsV2Request
        {
            BucketName = location.Bucket,
            Prefix = location.Key
        };
        List<S3Object> s3Objects = [];
        var resp = await s3Client.ListObjectsV2Async(listReq, cancellationToken);
        // SDK v4: unlike v3, S3Objects is null (not an empty list) when the response has no
        // contents - e.g. listing a prefix with nothing in it yet. AddRange(null) would throw.
        if (resp.S3Objects != null) s3Objects.AddRange(resp.S3Objects);
        while (resp.IsTruncated ?? false)
        {
            listReq.ContinuationToken = resp.NextContinuationToken;
            resp = await s3Client.ListObjectsV2Async(listReq, cancellationToken);
            if (resp.S3Objects != null) s3Objects.AddRange(resp.S3Objects);
        }

        return s3Objects;
    }

    private void OrderAlphanumerically(WorkingDirectory wd)
    {
        wd.Files.Sort(WorkingBaseComparer);
        wd.Directories.Sort(WorkingBaseComparer);
        foreach (var childWd in wd.Directories)
        {
            OrderAlphanumerically(childWd);
        }
    }

    private static int WorkingBaseComparer(WorkingBase x, WorkingBase y)
    {
        return string.Compare(x.LocalPath, y.LocalPath, StringComparison.InvariantCulture);
    }

    public async Task<ConnectivityCheckResult> CanSeeStorage(string source)
    {
        var result = new ConnectivityCheckResult { Name = source, Success = false };
        try
        {
            var req = MakeGetRequest(options.S3HealthCheckKey!);
            GetObjectResponse resp;
            try
            {
                resp = await s3Client.GetObjectAsync(req);
            }
            catch (AmazonS3Exception s3E)
            {
                if (s3E.StatusCode == HttpStatusCode.NotFound)
                {
                    var pReq = new PutObjectRequest
                    {
                        BucketName = options.DefaultWorkingBucket,
                        Key = options.S3HealthCheckKey,
                        ContentBody = """{"test": "value"}""",
                        ContentType = "application/json"
                    };
                    var pResp = await s3Client.PutObjectAsync(pReq);
                    if (pResp.HttpStatusCode is HttpStatusCode.Created or HttpStatusCode.OK)
                    {
                        logger.LogDebug(s3E, "S3 health check object absent on GET; created it, so S3 check can write to S3 bucket");
                        result.Success = true;
                        return result;
                    }
                    logger.LogWarning("S3 check returned status {Status} on PUT", pResp.HttpStatusCode);
                    result.Error = $"S3 check returned status ${pResp.HttpStatusCode} on PUT";
                    return result;
                }
                throw;
            }

            if (resp.HttpStatusCode == HttpStatusCode.OK)
            {
                logger.LogDebug("S3 check can read S3 bucket");
                result.Success = true;
                return result;
            }
        }
        catch (Exception e)
        {
            logger.LogError(e, "S3 check failed");
            result.Error = e.Message;
        }

        return result;
    }


    public async Task<Result<BulkDeleteResult>> EmptyStorageLocation(Uri storageLocation, CancellationToken cancellationToken)
    {
        logger.LogInformation("About to delete contents of {StorageLocation}", storageLocation);
        var s3Uri = new AmazonS3Uri(storageLocation);
        // Only a deposit working area may be emptied wholesale, whichever bucket it was carved
        // in. (TODO: also validate the bucket against a permitted set - the API layer knows the
        // default and per-caller buckets; this class doesn't.)
        if (!s3Uri.GetKeyFromLocalPath(storageLocation).StartsWith("deposits/"))
        {
            return Result.FailNotNull<BulkDeleteResult>(ErrorCodes.BadRequest,
                $"Will only empty a deposits/ working area, not {storageLocation}");
        }
        var allObjects = await ListAllS3Objects(s3Uri, cancellationToken);

        logger.LogInformation("{LocationCount} objects in location {StorageLocation}", allObjects.Count, storageLocation);
        int count = 0;
        int deleted = 0;
        while (count < allObjects.Count)
        {
            var batch = allObjects.Skip(count).Take(500).ToList();
            count += batch.Count;
            // note DeleteObjects not DeleteObject
            var dor = new DeleteObjectsRequest
            {
                BucketName = s3Uri.Bucket
            };
            foreach (var s3Obj in batch)
            {
                dor.AddKey(s3Obj.Key);
            }
            logger.LogInformation("Deleting batch of {BatchCount} from {StorageLocation}", batch.Count, storageLocation);
            var response = await s3Client.DeleteObjectsAsync(dor, cancellationToken);
            logger.LogInformation("AWS reports {DeleteCount} objects deleted from {StorageLocation}", response.DeletedObjects.Count, storageLocation);
            deleted += response.DeletedObjects.Count;
        }
        logger.LogInformation("Deletion summary for location {StorageLocation}", storageLocation);
        logger.LogInformation("Objects to delete: {LocationCount}", allObjects.Count);
        logger.LogInformation("Objects processed: {Count}", count);
        logger.LogInformation("Objects deleted: {Deleted}", deleted);
        var bulkDelete = new BulkDeleteResult
        {
            Location = storageLocation,
            ObjectsToDelete = allObjects.Count,
            ObjectsAttempted = count,
            ObjectsDeleted = deleted
        };
        return Result.OkNotNull(bulkDelete);
    }

    public async Task<Result<string?>> GetExpectedDigest(Uri? binaryOrigin, string? binaryDigest)
    {     
        var s3Uri = new AmazonS3Uri(binaryOrigin);
        // Get the SHA256 algorithm from AWS directly rather than compute it here
        // If the S3 file does not already have the SHA-256 in metadata, then it's an error
        var expected = await AwsChecksum.GetHexChecksumAsync(s3Client, s3Uri.Bucket, s3Uri.GetKeyFromLocalPath(binaryOrigin));
        if (string.IsNullOrWhiteSpace(expected))
        {
            return Result.Fail<string>(ErrorCodes.BadRequest, $"S3 Key at {s3Uri} does not have SHA256 Checksum in its attributes");
        }

        // This would be an efficient way of doing this - but with this naive implementation
        // we're going to read the object twice
        // could get a byte array here and then pass it along eventually to MakeBinaryPutOrPost
        // for now just read it twice.
        // Later we'll get the sha256 checksum from metadata
        // Or the MD5 from eTag?
        // BEWARE that multipart uploads will not have the MD5 as the eTag.
                    
        // validation
        if (!string.IsNullOrWhiteSpace(binaryDigest) && binaryDigest != expected)
        {
            return Result.Fail<string>(ErrorCodes.BadRequest, $"S3 Key at {s3Uri} does not match provided checksum");
        }
        return Result.Ok(expected);
    }

    public async Task<Result<(Stream? ResponseStream, DateTime LastModified)>> GetStream(Uri binaryOrigin)
    {
        var s3Uri = new AmazonS3Uri(binaryOrigin);
        var s3Req = new GetObjectRequest
        {
            BucketName = s3Uri.Bucket, Key = s3Uri.GetKeyFromLocalPath(binaryOrigin)
        };
        try
        {
            var s3Resp = await s3Client.GetObjectAsync(s3Req);
            if (s3Resp.HttpStatusCode == HttpStatusCode.OK)
            {
                // Normalised here rather than left to the caller, so this read matches the other two
                // LastModified reads in this file - keep an eye on https://github.com/aws/aws-sdk-net/issues/1885.
                // MetadataReader is the only consumer of this value and both of its uses want a UTC
                // instant: one is compared against DateTime.UtcNow, the other becomes a PREMIS
                // eventDateTime (#221).
                return Result.Ok<(Stream?, DateTime)>((s3Resp.ResponseStream, s3Resp.LastModified!.Value.ToUniversalTime()));
            }
            return Result.Fail<(Stream?, DateTime)>(ErrorCodes.GetErrorCode((int)s3Resp.HttpStatusCode), "Could not get stream for " + binaryOrigin);
        }
        catch (AmazonS3Exception e)
        {
            return Result.Fail<(Stream?, DateTime)>(ErrorCodes.GetErrorCode((int)e.StatusCode), "Could not get stream for " + binaryOrigin);
        }
    }

    public async Task<Result<RangedStreamResult?>> GetRangedStream(Uri binaryOrigin, long from, long? to)
    {
        var s3Uri = new AmazonS3Uri(binaryOrigin);
        var s3Req = new GetObjectRequest
        {
            BucketName = s3Uri.Bucket,
            Key = s3Uri.GetKeyFromLocalPath(binaryOrigin),
            ByteRange = to.HasValue
                ? new ByteRange(from, to.Value)
                : new ByteRange($"bytes={from}-")
        };
        try
        {
            var s3Resp = await s3Client.GetObjectAsync(s3Req);
            if (s3Resp.HttpStatusCode == HttpStatusCode.PartialContent || s3Resp.HttpStatusCode == HttpStatusCode.OK)
            {
                return Result.Ok(new RangedStreamResult(s3Resp.ResponseStream, s3Resp.ContentLength));
            }
            return Result.Fail<RangedStreamResult>(ErrorCodes.GetErrorCode((int)s3Resp.HttpStatusCode), "Could not get ranged stream for " + binaryOrigin);
        }
        catch (AmazonS3Exception e)
        {
            return Result.Fail<RangedStreamResult>(ErrorCodes.GetErrorCode((int)e.StatusCode), "Could not get ranged stream for " + binaryOrigin);
        }
    }
}