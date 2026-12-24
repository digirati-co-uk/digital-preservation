using System.Security.Claims;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.LogHelpers;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Combined;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Core.Auth;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using MediatR;
using Preservation.API.Mutation;
using Storage.Client;
using Storage.Repository.Common;

namespace Preservation.API.Features.ImportJobs.Requests;

public class GetDiffImportJob(Deposit deposit, ClaimsPrincipal principal) : IRequest<Result<ImportJob>>
{
    public Deposit Deposit { get; } = deposit;
    public ClaimsPrincipal Principal { get; } = principal;
}

public class GetDiffImportJobHandler(
    WorkspaceManagerFactory workspaceManagerFactory,
    ILogger<GetDiffImportJobHandler> logger,
    IStorageApiClient storageApi,
    ResourceMutator resourceMutator) : IRequestHandler<GetDiffImportJob, Result<ImportJob>>
{
    public async Task<Result<ImportJob>> Handle(GetDiffImportJob request, CancellationToken cancellationToken)
    {
        logger.LogInformation("GetDiffImportJob handler called for deposit {DepositSummary}", request.Deposit.LogSummary());
        if (request.Deposit.ArchivalGroup == null)
        {
            logger.LogWarning("Deposit {DepositId} doesn't have Archival Group specified.", request.Deposit.Id);
            return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest,
                "Deposit doesn't have Archival Group specified.");
        }

        if (request.Deposit.Files == null)
        {
            logger.LogWarning("Deposit {DepositId} doesn't have Deposit location (Files).", request.Deposit.Id);
            return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest, "No Deposit location provided.");
        }


        ArchivalGroup? existingArchivalGroup = null;
        var agPathUnderRoot = request.Deposit.ArchivalGroup.GetPathUnderRoot()!;
        // Here as well as in test-path, which is only asked when the group doesn't exist yet (issue #525)
        var insideContainer = PreservedResource.ArchivalGroupIsInsideContainer(agPathUnderRoot);
        if (insideContainer.Failure)
        {
            logger.LogWarning("Deposit {DepositId}'s Archival Group is at the repository root.", request.Deposit.Id);
            return Result.FailNotNull<ImportJob>(insideContainer.ErrorCode!, insideContainer.ErrorMessage);
        }
        var archivalGroupResult = await storageApi.GetArchivalGroup(request.Deposit.ArchivalGroup.AbsolutePath);
        if (archivalGroupResult is { Success: true, Value: not null })
        {
            logger.LogInformation("Archival group is valid");
            existingArchivalGroup = archivalGroupResult.Value;
            resourceMutator.MutateStorageResource(existingArchivalGroup);
        }
        else
        {
            // why did it fail?
            if (archivalGroupResult.ErrorCode == ErrorCodes.NotFound)
            {
                logger.LogInformation("Archival group not found, seeing if path is valid to create one");
                // Is it still a valid path for an archival group - that we can create?
                var testPathResult = await storageApi.TestArchivalGroupPath(agPathUnderRoot);
                if (testPathResult.Failure)
                {
                    logger.LogWarning("Test path returned {CodeAndMessage}", testPathResult.CodeAndMessage());
                    return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest, testPathResult.CodeAndMessage());
                }
                logger.LogInformation("Archival group path {AgPathUnderRoot} would be OK to create at.", agPathUnderRoot);
            }
            else
            {
                logger.LogWarning("Archival group invalid for other reasons: {CodeAndMessage}", archivalGroupResult.CodeAndMessage());
                // should this return here?
                return Result.FailNotNull<ImportJob>(archivalGroupResult.ErrorCode!, archivalGroupResult.ErrorMessage);
            }
        }
        
        var workspace = await workspaceManagerFactory.CreateAsync(request.Deposit, true);
        var combinedResult = workspace.GetRootCombinedDirectory();
        if (combinedResult is not { Success: true, Value: not null })
        {
            return Result.FailNotNull<ImportJob>(combinedResult.ErrorCode!, combinedResult.ErrorMessage);
        }
        var combined = combinedResult.Value;
        // Before ToContainer: a declaration that disagrees with S3 is also two different digests,
        // which ToContainer refuses with a general 400 that blames the METS. Checked here first, so
        // the diff says what is actually wrong (#492, digital-preservation-e2e-tests#146).
        if (FirstDeclaredDigestDisagreement(combined) is { } declaredDisagreement)
        {
            logger.LogWarning(declaredDisagreement);
            return Result.FailNotNull<ImportJob>(ErrorCodes.Conflict, declaredDisagreement);
        }
        // We might update this from the METS file later
        var agName = request.Deposit.ArchivalGroupName ?? existingArchivalGroup?.Name ?? combined.DirectoryInDeposit!.Name;
        if (agName.IsNullOrWhiteSpace() || agName == WorkingDirectory.DefaultRootName)
        {
            // We don't mind no name, but we don't want it to be the default name.
            agName = null;
        }
        logger.LogInformation("(get import source) concluded AG name is {AgName}", agName);

        var origin = FolderNames.GetFilesLocation(request.Deposit.Files, workspace.IsBagItLayout);
        var allEncounteredProcessedUris = new List<Uri>();
        var importContainerResult = combined.ToContainer(request.Deposit.ArchivalGroup, origin, workspace.MetsPath, allEncounteredProcessedUris);
        if (importContainerResult.Failure || importContainerResult.Value is null)
        {
            return Result.FailNotNull<ImportJob>(importContainerResult.ErrorCode ?? ErrorCodes.BadRequest, importContainerResult.ErrorMessage);
        }
        var distinctUris = new HashSet<string>();
        var duplicates = allEncounteredProcessedUris.Where(item => !distinctUris.Add(item.ToString())).ToList();
        if (duplicates.Count > 0)
        {
            var message = "Duplicate URIs found after making safe URIs: " + string.Join(", ", duplicates);
            logger.LogWarning(message);
            return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest, message);
        }
        var (sourceContainers, sourceBinaries) = importContainerResult.Value.Flatten();

        var notForImport = $"{agPathUnderRoot}/{IStorage.DepositFileSystem}";
        var removed = sourceBinaries.RemoveAll(b => b.Id.GetPathUnderRoot(true) == notForImport);
        logger.LogInformation("Removed {Removed} file matching {NotForImport}", removed, notForImport);
 
        var agLocalPath = request.Deposit.ArchivalGroup.LocalPath;

        var combinedFilesByBinaryId = new Dictionary<Uri, CombinedFile>();
        foreach (var binary in sourceBinaries)
        {
            var relativeLocalPath = binary.Id!.LocalPath.GetPathBelow(agLocalPath)!.UnEscapePathElementsNoHashes();
            var combinedFile = combined.FindFile(relativeLocalPath)!; // because it came from a URI not a file path
            combinedFilesByBinaryId[binary.Id] = combinedFile;
            
            if (combinedFile.FileInMets is null)
            {
                var message = $"Could not find file {relativeLocalPath} in METS file.";
                logger.LogWarning(message);
                return Result.FailNotNull<ImportJob>(ErrorCodes.Unprocessable, message);
            }
            if (combinedFile.FileInMets.Digest.IsNullOrWhiteSpace())
            {
                var message = $"File {relativeLocalPath} has no digest in METS file.";
                logger.LogWarning(message);
                return Result.FailNotNull<ImportJob>(ErrorCodes.Unprocessable, message);
            }

            // The incoming METS file should have the correct digest for this file, even if
            // the one in the AG doesn't - in which case it will be identified as a PATCH later
            if (binary.Digest.HasText() && binary.Digest != combinedFile.FileInMets.Digest)
            {
                var message = $"File {relativeLocalPath} has different digest in METS and import source.";
                logger.LogWarning(message);
                return Result.FailNotNull<ImportJob>(ErrorCodes.Conflict, message);
            }

            binary.Digest = combinedFile.FileInMets.Digest;
            binary.DigestSources = combinedFile.GetDigestSourcesDescription(); // decision B, #492
            binary.Name = combinedFile.FileInMets.Name;
            if (binary.ContentType.IsNullOrWhiteSpace())
            {
                throw new Exception("We should have set this by now");
            }
        }

        var missingTheirChecksum = sourceBinaries
            .Where(b => b.Digest.IsNullOrWhiteSpace())
            .Where(b => b.Id!.GetSlug() != IStorage.DepositFileSystem)
            .ToList();
        if (missingTheirChecksum.Count > 0)
        {
            var first = missingTheirChecksum[0].Id!.GetSlug()?.UnEscapeFromUriNoHashes();
            var message = $"{missingTheirChecksum.Count} file(s) do not have a checksum, including {first}";
            logger.LogWarning(message);
            return Result.FailNotNull<ImportJob>(ErrorCodes.Unprocessable, message);
        }
        
        foreach (var container in sourceContainers)
        {
            var relativeLocalPath = container.Id!.LocalPath.GetPathBelow(agLocalPath)!.UnEscapePathElementsNoHashes();
            var combinedDirectory = combined.FindDirectory(relativeLocalPath);
            var metsDirectory = combinedDirectory?.DirectoryInMets;

            if (metsDirectory is null)
            {
                // LPII-133: a folder can legitimately exist on the deposit's filesystem side with no
                // corresponding METS entry - e.g. a metadata/ad-hoc scaffold folder on a deposit cloned
                // from an Archival Group whose own preserved METS predates that folder, or is third-party
                // and not ours to edit (CreateDepositBase/GetDepositBase deliberately do not force such
                // folders into a METS we can't/shouldn't write to). If the folder - and everything beneath
                // it - is empty, there's no preservable payload being silently dropped by leaving it
                // unlisted in METS, so skip it rather than failing the whole diff. A folder that does
                // contain real content but is genuinely missing from METS is still a real problem and
                // continues to fail below - this only relaxes the check for the no-payload case.
                if (combinedDirectory is null || !HasAnyDescendantFile(combinedDirectory))
                {
                    logger.LogInformation(
                        "Folder {RelativeLocalPath} has no corresponding METS entry but is empty; skipping rather than failing the diff",
                        relativeLocalPath);
                    continue;
                }

                var message = $"Could not find folder {relativeLocalPath} in METS file.";
                logger.LogWarning(message);
                return Result.FailNotNull<ImportJob>(ErrorCodes.Unprocessable, message);
            }
            if (metsDirectory.Name.HasText())
            {
                container.Name = metsDirectory.Name;
            }
        }

        if (agName == null && workspace.MetsName.HasText())
        {
            // No overriding name is being provided
            agName = workspace.MetsName;
        }

        var callerIdentity = request.Principal.GetCallerIdentity();
        var now = DateTime.UtcNow;
        var importJob = new ImportJob
        {
            Id = new Uri($"{request.Deposit.Id}/importjobs/transient/{now.Ticks}"),
            ArchivalGroup = request.Deposit.ArchivalGroup,
            Created = now,
            CreatedBy = resourceMutator.GetAgentUri(callerIdentity),
            LastModified = now,
            LastModifiedBy = resourceMutator.GetAgentUri(callerIdentity),
            Source = request.Deposit.Files,
            ArchivalGroupName = agName,
            IsUpdate = existingArchivalGroup != null,
            Deposit = request.Deposit.Id
        };
        
        if (importJob.IsUpdate)
        {
            importJob.SourceVersion = existingArchivalGroup!.Version;
            logger.LogInformation("Import Job is update, will populate Diff tasks.");
            PopulateDiffTasks(combined, existingArchivalGroup, sourceContainers, sourceBinaries, importJob);
        }
        else
        {
            // This is a new object
            importJob.ContainersToAdd = sourceContainers;
            importJob.BinariesToAdd = sourceBinaries;
        }
        
        // Now validate that any binary that needs adding or patching is present in the Deposit
        var binariesToCheck = new List<Binary>();
        binariesToCheck.AddRange(importJob.BinariesToAdd);
        binariesToCheck.AddRange(importJob.BinariesToPatch);
        foreach (var binaryId in binariesToCheck.Select(binary => binary.Id))
        {
            var fileInDeposit = combinedFilesByBinaryId[binaryId!].FileInDeposit;
            if (fileInDeposit == null)
            {
                var message = $"Binary {binaryId!.LocalPath} has no file in the Deposit.";
                logger.LogWarning(message);
                return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest, message);
            }
        }
        importJob.NotScanned = NotScannedBinaries(binariesToCheck, combinedFilesByBinaryId);
        importJob.Infected = InfectedBinaries(binariesToCheck, combinedFilesByBinaryId);

        var validateMetsResult = workspace.ValidateImportJob(importJob, combined, existingArchivalGroup);
        if (validateMetsResult.Failure)
        {
            return Result.FailNotNull<ImportJob>(ErrorCodes.BadRequest, validateMetsResult.ErrorMessage);
        }

        logger.LogInformation("Diff Import Job created: {ImportJobSummary}", importJob.LogSummary());
        return Result.OkNotNull(importJob);
    }

    private static bool HasAnyDescendantFile(CombinedDirectory directory)
    {
        return directory.Files.Count > 0 || directory.Directories.Any(HasAnyDescendantFile);
    }

    
    private void PopulateDiffTasks(
        CombinedDirectory combined,
        ArchivalGroup archivalGroup, 
        List<Container> sourceContainers,
        List<Binary> sourceBinaries,
        ImportJob importJob)
    {
        var (allExistingContainers, allExistingBinaries) = archivalGroup.Flatten();
        
        var agLocalPath = archivalGroup.Id!.LocalPath;

        importJob.BinariesToAdd.AddRange(sourceBinaries.Where(
            sourceBinary => !allExistingBinaries.Exists(b => b.Id.UnescapedEquals(sourceBinary.Id))));

        foreach (var binary in allExistingBinaries)
        {
            var path = binary.Id!.LocalPath.GetPathBelow(agLocalPath)!;
            var sourceFile = combined.FindFile(path);
            if (sourceFile is null)
            {
                logger.LogWarning("Binary {Path} is in Archival Group but not in deposit files or METS", path);
                importJob.BinariesToDelete.Add(binary);
            }
        }
        
        foreach(var sourceBinary in sourceBinaries.Where(
                    sb => !importJob.BinariesToAdd.Exists(b => b.Id.UnescapedEquals(sb.Id))))
        {
            // files not already put in FilesToAdd
            var existingBinary = allExistingBinaries.Single(eb => eb.Id.UnescapedEquals(sourceBinary.Id));
            if (string.IsNullOrEmpty(existingBinary.Digest) || string.IsNullOrEmpty(sourceBinary.Digest))
            {
                throw new Exception("Missing digest on existing binary in diff operation for " + existingBinary.Id);
            }

            if (existingBinary.Digest != sourceBinary.Digest)
            {
                importJob.BinariesToPatch.Add(sourceBinary);
            }
        }
        
        importJob.BinariesToRename.AddRange(sourceBinaries.Where(BinaryHasDifferentName));

        importJob.ContainersToAdd.AddRange(sourceContainers.Where(
            sc => !allExistingContainers.Exists(existingContainer => existingContainer.Id.UnescapedEquals(sc.Id))));

        importJob.ContainersToDelete.AddRange(allExistingContainers.Where(
            existingContainer => !sourceContainers.Exists(sc => sc.Id.UnescapedEquals(existingContainer.Id))));
        
        importJob.ContainersToRename.AddRange(sourceContainers.Where(ContainerHasDifferentName));

        return;

        bool BinaryHasDifferentName(Binary sourceBinary)
        {
            var existing = allExistingBinaries.SingleOrDefault(b => b.Id.UnescapedEquals(sourceBinary.Id));
            return existing != null && IsRename(existing.Name, sourceBinary.Name);
        }
        
        bool ContainerHasDifferentName(Container sourceContainer)
        {
            var existing = allExistingContainers.SingleOrDefault(c => c.Id.UnescapedEquals(sourceContainer.Id));
            return existing != null && IsRename(existing.Name, sourceContainer.Name);
        }
    }

    /// <summary>
    /// Whether an existing resource's name should be replaced by the import source's (issue #347).
    /// A source with no name is never a rename: the METS parser gives a file div with LABEL=""
    /// an empty name, and emitting that would make the Storage API refuse the whole job (a rename
    /// to an empty name would leave the resource with no title) when the user only left a LABEL
    /// blank. Keeping the existing name is the same outcome a folder div already gets, whose METS
    /// name is only applied when it has text.
    /// </summary>
    internal static bool IsRename(string? existingName, string? sourceName) =>
        sourceName.HasText() && existingName != sourceName;

    /// <summary>
    /// The first deposit file that can't be preserved because its declared SHA-256 disagrees with S3's own
    /// whole-file one, or null when none does (#492, Tom's decision, RFC 009 amended in
    /// digital-preservation-docs#99). A declaration is the depositor's statement of what the file
    /// should be, so a difference means something has gone wrong. The platform's label on its own
    /// verified copy is held to the same rule.
    /// </summary>
    internal static string? FirstDeclaredDigestDisagreement(CombinedDirectory combined)
    {
        var (_, files) = combined.Flatten();
        return files
            .Select(f => DeclaredDigestDisagreement(f.FileInDeposit, f.LocalPath ?? f.FileInDeposit?.LocalPath ?? ""))
            .FirstOrDefault(d => d is not null);
    }

    /// <summary>
    /// One file's declared-digest disagreement; see <see cref="FirstDeclaredDigestDisagreement"/>.
    /// </summary>
    internal static string? DeclaredDigestDisagreement(WorkingFile? fileInDeposit, string relativeLocalPath)
    {
        if (fileInDeposit is null || !fileInDeposit.Digest.HasText())
        {
            return null;
        }
        var differing = fileInDeposit.Metadata
            .OfType<DigestMetadata>()
            .FirstOrDefault(m => m.Source is DigestSources.S3Metadata or DigestSources.PlatformVerifiedCopy
                                 && m.Digest.HasText() && m.Digest != fileInDeposit.Digest);
        if (differing is null)
        {
            return null;
        }
        var what = differing.Source == DigestSources.PlatformVerifiedCopy
            ? "the platform's label on its copy says"
            : "its S3 metadata declares";
        return $"File {relativeLocalPath} has S3's SHA-256 {fileInDeposit.Digest}, but {what} {differing.Digest}.";
    }

    /// <summary>
    /// The binaries being added or patched whose virus scan didn't complete: ClamAV skipped them at
    /// one of its limits (#371). Listed on the import job, not refused (RFC 009 decision C, #492).
    /// Null when there are none.
    /// </summary>
    internal static List<Uri>? NotScannedBinaries(IEnumerable<Binary> binaries, IReadOnlyDictionary<Uri, CombinedFile> combinedFiles)
    {
        var ids = binaries
            .Where(binary => combinedFiles.TryGetValue(binary.Id!, out var file) && file.GetVirusMetadata() is { NotScanned: true })
            .Select(binary => binary.Id!)
            .ToList();
        return ids.Count > 0 ? ids : null;
    }

    /// <summary>
    /// The binaries being added or patched in which the virus scan found something, with what it
    /// found (#551). Null when there are none. Whether a job that has any may run is decided when it
    /// is posted (ImportJobsController), not here: the diff only says what is there.
    /// </summary>
    internal static List<InfectedFile>? InfectedBinaries(IEnumerable<Binary> binaries, IReadOnlyDictionary<Uri, CombinedFile> combinedFiles)
    {
        var infected = new List<InfectedFile>();
        foreach (var binary in binaries)
        {
            if (combinedFiles.TryGetValue(binary.Id!, out var file) && file.AsInfectedFile(binary.Id) is { } infectedFile)
            {
                infected.Add(infectedFile);
            }
        }
        return infected.Count > 0 ? infected : null;
    }
}
