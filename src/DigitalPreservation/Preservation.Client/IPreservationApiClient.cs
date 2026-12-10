using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.AccessConditions;
using DigitalPreservation.Common.Model.ChangeDiscovery;
using DigitalPreservation.Common.Model.DepositArchiver;
using DigitalPreservation.Common.Model.Download;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Common.Model.PipelineApi;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Search;
using DigitalPreservation.Common.Model.Storage;
using Microsoft.AspNetCore.Mvc;
using Storage.Repository.Common;

namespace Preservation.Client;

public interface IPreservationApiClient
{
    /// <summary>
    /// Retrieve a resource, which may be a container, binary, ArchivalGroup or the repository root.
    /// </summary>
    /// <param name="path">The full path including the /repository/ initial path element</param>
    /// <returns></returns>
    Task<Result<PreservedResource?>> GetResource(string path);
    
    /// <summary>
    /// A low-cost way to determine the type of a resource, or whether a resource exists at the path.
    /// </summary>
    /// <param name="path">The full path including the /repository/ initial path element</param>
    /// <returns></returns>
    Task<Result<string?>> GetResourceType(string path);
    
    Task<Result<StorageMap>> GetStorageMap(string path, string? version);
    
    Task<Result<PreservedResource?>> GetLightweightResource(string requestPathUnderRoot, string? requestVersion);
    
    Task<Result<Container?>> CreateContainer(string path, string? name = null);
    Task<Result<Deposit?>> CreateDeposit(
        string? archivalGroupRepositoryPath, 
        string? archivalGroupProposedName, 
        string? submissionText, 
        TemplateType templateType, 
        bool export,
        string? exportVersion,
        CancellationToken cancellationToken);
    
    Task<Result<Deposit?>> CreateDepositFromIdentifier(string schema, string identifier, TemplateType templateType, CancellationToken cancellationToken);
    Task<Result<DepositQueryPage>> GetDeposits(DepositQuery? query, CancellationToken cancellationToken = default);
    Task<Result<Deposit?>> GetDeposit(string id, CancellationToken cancellationToken = default);
    Task<Result<Deposit?>> UpdateDeposit(Deposit deposit, CancellationToken cancellationToken);
    Task<Result> DeleteDeposit(string id, CancellationToken cancellationToken);
    Task<Result<List<ImportJobResult>>> GetImportJobResultsForDeposit(string depositId, CancellationToken cancellationToken);
    Task<Result<ImportJobResult>> GetImportJobResult(string depositId, string importJobResultId, CancellationToken cancellationToken);
    Task<Result<ImportJob>> GetDiffImportJob(string depositId, CancellationToken cancellationToken);
    /// <summary>
    /// Post the deposit's diff import job. <paramref name="suppressActivityStreamEvent"/> keeps the
    /// resulting version out of the published Activity Stream, for maintenance that changes how an
    /// object is recorded rather than what it holds.
    /// </summary>
    Task<Result<ImportJobResult>> SendDiffImportJob(string depositId, bool suppressActivityStreamEvent, CancellationToken cancellationToken);

    /// <summary>
    /// Records that these infected files in a deposit are to be preserved as they are (#551). An
    /// import job that includes one is refused until this has been done for it.
    /// </summary>
    Task<Result<List<InfectedFile>>> AcknowledgeInfectedFiles(string depositId, List<InfectedFile> files, CancellationToken cancellationToken);
    Task<Result> DeleteContainer(string path, bool requestPurge, CancellationToken cancellationToken);
    Task<Result<List<Uri>>> GetAllAgents(CancellationToken cancellationToken);
    
    Task<Result<(string, string)>> GetMetsWithETag(string depositId, CancellationToken cancellationToken);

    /// <summary>
    /// Rewrite the deposit's METS IDs into the form the platform mints now (issue #188 step 3).
    /// A report whose Changed is false means the document already conformed and was not written.
    /// Pass the deposit's current METS ETag as <paramref name="metsETag"/> and the API returns 409
    /// instead of silently overwriting a version someone else has just written; null skips the
    /// check, which is only right for a caller that read and normalises in one breath.
    /// </summary>
    Task<Result<MetsIdNormalisationReport>> NormaliseDepositMetsIds(
        string depositId, string? metsETag, CancellationToken cancellationToken);

    Task<Result<string>> GetParsedDepositMets(string depositId, CancellationToken cancellationToken);
    Task<Result<string>> GetIIIF(string depositId, CancellationToken cancellationToken);

    /// <summary>
    /// The tokenised URL of a Deposit's IIIF Manifest: where GET /deposits/{id}/iiif redirects to.
    /// It needs no token of its own, so a person can hand it to a IIIF viewer (issue #261).
    /// </summary>
    Task<Result<Uri>> GetIIIFManifestUri(string depositId, CancellationToken cancellationToken);
    
    Task<Result<ArchivalGroup?>> TestArchivalGroupPath(string archivalGroupPathUnderRoot);

    // Downloading preserved files (RFC 011)
    Task<Result<Download>> RequestDownload(string path, string? reason, CancellationToken cancellationToken);
    Task<Result<List<Download>>> GetDownloads(CancellationToken cancellationToken);
    Task<Result<DownloadLink>> IssueDownloadLink(string id, CancellationToken cancellationToken);
    Task<Result> DeleteDownload(string id, CancellationToken cancellationToken);

    Task<(Stream?, string?)> GetMetsStream(string archivalGroupPathUnderRoot, bool parsedJson = false, CancellationToken cancellationToken = default);
    
    Task<Result> LockDeposit(Deposit deposit, bool force, CancellationToken cancellationToken);
    Task<Result> ReleaseDepositLock(Deposit deposit, CancellationToken cancellationToken);

    Task<Result> RunPipeline(Deposit deposit, CancellationToken cancellationToken);
    Task<OrderedCollection?> GetOrderedCollection(string stream);
    Task<OrderedCollectionPage?> GetOrderedCollectionPage(string stream, int index);
    
    // Healthchecks and housekeeping
    
    /// <summary>
    /// Basic ping to check Preservation API is alive. 
    /// </summary>
    /// <remarks>This is intended for testing only, will be removed</remarks>
    /// <returns>true if alive, else false</returns>
    Task<ConnectivityCheckResult?> IsAlive(CancellationToken cancellationToken = default);
    Task<ConnectivityCheckResult?> CanTalkToS3(CancellationToken cancellationToken);
    Task<ConnectivityCheckResult?> CanSeeThatStorageCanTalkToS3(CancellationToken cancellationToken);
    Task<Result<SearchCollection?>> Search(string text, int? page = 0, int? pageSize = 50, SearchType type = SearchType.All, int otherPage = 0, CancellationToken cancellationToken = default);
    Task<Result<List<ProcessPipelineResult>>> GetPipelineJobResultsForDeposit(string depositId,
        CancellationToken cancellationToken);

    Task<Result<ProcessPipelineResult>> GetPipelineJobResult(string depositId, string pipelineJobResultId,
        CancellationToken cancellationToken);

    Task<Result<LogPipelineStatusResult>> LogPipelineRunStatus([FromBody] PipelineDeposit pipelineDeposit, CancellationToken cancellationToken);

    Task<Result> ActivateDeposit(Deposit deposit, CancellationToken cancellationToken);
    Task<Result> DeactivateDeposit(Deposit deposit, CancellationToken cancellationToken);
    Task<Result<ArchiveJobResult>> GetArchiveJobResult(string depositId, CancellationToken cancellationToken);
    Task<Result<ArchiveJobResult>> ArchiveDeposit([FromBody] ArchiveDepositJob archiveDepositJob,
        CancellationToken cancellationToken);

    /// <summary>
    /// The installation's access-condition profile (issue #433): the restriction vocabulary and,
    /// with a statement profile, the statements and derived conditions. Cached briefly; a missing
    /// body is an empty profile.
    /// </summary>
    Task<Result<AccessConditionProfile>> GetAccessConditions(CancellationToken cancellationToken = default);
    Task<Result<List<string>>> GetRangeTypes(CancellationToken cancellationToken = default);
}