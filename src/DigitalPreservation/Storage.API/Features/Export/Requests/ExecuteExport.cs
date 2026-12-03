using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Storage;
using DigitalPreservation.Utils;
using MediatR;
using Storage.API.Fedora;
using Storage.Repository.Common;
using Storage.Repository.Common.S3;
using DigitalPreservation.Mets;
using ExportResource = DigitalPreservation.Common.Model.Export.Export;

namespace Storage.API.Features.Export.Requests;

public class ExecuteExport(string? identifier, ExportResource export, bool metsOnly = false) : IRequest<Result<ExportResource>>
{
    public string? Identifier { get; } = identifier;
    public ExportResource Export { get; } = export;
    
    public bool MetsOnly { get; } = metsOnly;
}

public class ExecuteExportHandler(
    IStorageMapper storageMapper,
    IAmazonS3 s3Client,
    IExportResultStore exportResultStore,
    ILogger<ExecuteExportHandler> logger) : IRequestHandler<ExecuteExport, Result<ExportResource>>
{
    public async Task<Result<ExportResource>> Handle(ExecuteExport request, CancellationToken cancellationToken)
    {
        var export = request.Export;
        
        logger.LogInformation("Exporting Archival Group {ArchivalGroup}", export.ArchivalGroup);
        var destination = new AmazonS3Uri(export.Destination);
        var destinationBucket = destination.Bucket;
        var destinationKey = destination.Key;
        if (destinationKey.EndsWith('/')) destinationKey = destinationKey[..^1];
        
        export.Files = [];
        var errors = new List<Error>();
        logger.LogInformation("Executing Export {RequestIdentifier} for {ExportArchivalGroup}; metsOnly: {RequestMetsOnly}", 
            request.Identifier, export.ArchivalGroup, request.MetsOnly);
        try
        {
            var storageMap = await storageMapper.GetStorageMap(export.ArchivalGroup, export.SourceVersion);
            if (export.SourceVersion.HasText() && storageMap.Version.OcflVersion != export.SourceVersion)
            {
                return Result.FailNotNull<ExportResource>(ErrorCodes.Conflict,
                    $"Storage map version {storageMap.Version.OcflVersion} does not match requested version {export.SourceVersion}.");
            }

            export.SourceVersion = storageMap.Version.OcflVersion;
            export.DateBegun = DateTime.UtcNow;
            var filesToExport = request.MetsOnly
                ? storageMap.Files.Where(file => MetsUtils.IsMetsFile(file.Value.FullPath))
                : storageMap.Files;
            foreach (var (logicalPath, originFile) in filesToExport)
            {
                var copy = await CopyAndVerify(storageMap, logicalPath, originFile, destinationBucket, destinationKey, cancellationToken);
                if (copy.Error is null)
                {
                    export.Files.Add(copy.Destination);
                }
                else
                {
                    errors.Add(copy.Error);
                }
            }
            export.DateFinished = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not Execute Export {RequestIdentifier} for {ExportArchivalGroup}; metsOnly: {RequestMetsOnly}", 
                request.Identifier, request.Export.ArchivalGroup, request.MetsOnly);
            errors.Add(new Error
            {
                // export.Id is null for /exportMetsOnly (ExecuteExport is called with no minted
                // identifier there), and new Uri("#error") throws - which escaped this catch as a
                // 500 instead of the errors array every other export failure is reported in.
                Id = export.Id is null ? null : new Uri(export.Id + "#error"),
                Message = ex.Message
            });
        }

        export.Errors = errors.ToArray();
        if (!request.MetsOnly && request.Identifier.HasText())
        {
            await exportResultStore.UpdateExportResult(request.Identifier, export, cancellationToken);
        }

        return Result.OkNotNull(export);
    }
    
    /// <summary>
    /// Copies one file of the OCFL object to the export destination and checks the copy's SHA-256
    /// against the digest the storage map records: the one S3 computes for a single copy, or, above
    /// 5 GB, one from reading the multipart copy back (RFC 009, #456). A mismatch (or no checksum
    /// back from S3) is reported as an Error rather than thrown, so one bad file doesn't stop the rest.
    /// </summary>
    private async Task<(Uri Destination, Error? Error)> CopyAndVerify(StorageMap storageMap, string logicalPath,
        OriginFile originFile, string destinationBucket, string destinationKey, CancellationToken cancellationToken)
    {
        var req = new CopyObjectRequest
        {
            SourceBucket = storageMap.Root,
            SourceKey = SafeJoin(storageMap.ObjectPath, originFile.FullPath),
            DestinationBucket = destinationBucket,
            DestinationKey = SafeJoin(destinationKey, logicalPath.UnEscapePathElementsNoHashes())
        };
        var copied = await s3Client.CopyVerified(req, originFile.Hash, cancellationToken);
        var hexChecksum = copied.CopiedDigest;
        if (copied.Matches)
        {
            return (req.GetDestinationS3Uri(), null);
        }
        return (req.GetDestinationS3Uri(), new Error
        {
            Id = req.GetDestinationS3Uri(),
            Message = "Checksum of moved file " +
                      $"[ source: {req.GetSourceS3Uri()} - {originFile.Hash}, dest: {req.GetDestinationS3Uri()} - {hexChecksum} ]" +
                      " does not match expected value"
        });
    }

    private static string SafeJoin(params string[] parts) => string.Join("/", parts).Replace("//", "/");
}