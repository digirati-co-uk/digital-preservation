using System.Net;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Search;
using DigitalPreservation.Common.Model.Storage;
using Storage.API.Fedora.Model;
using Storage.Repository.Common;

namespace Storage.API.Fedora;

/// <summary>
/// Interface for interacting with Fedora
/// </summary>
/// <remarks>
/// We may want to split this eventually (ie read/write or for different operations) but single interface for now
/// </remarks>
public interface IFedoraClient
{
    /// <summary>
    /// Basic ping to check Fedora API is alive. 
    /// </summary>
    /// <remarks>This is intended for testing only, will be removed</remarks>
    /// <returns>true if alive, else false</returns>
    Task<ConnectivityCheckResult> IsAlive(CancellationToken cancellationToken = default);

    /// <summary>
    /// Get a resource from fedora
    /// </summary>
    /// <param name="pathUnderFedoraRoot">The path within the repository - i.e., not including /fcrepo/rest/ or /repository/</param>
    /// <param name="transaction"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    Task<Result<PreservedResource?>> GetResource(string? pathUnderFedoraRoot, Transaction? transaction = null, CancellationToken cancellationToken = default);
    Task<Result<string?>> GetResourceType(string? pathUnderFedoraRoot, Transaction? transaction = null);
    Task<Result<ObjectVersion>> GetArchivalGroupVersion(string? pathUnderFedoraRoot, Transaction? transaction = null);

    /// <summary>
    /// How many versions Fedora itself lists for a resource (its fcr:versions), as opposed to
    /// <see cref="GetArchivalGroupVersion"/>, which reads the OCFL inventory in S3. The two disagree
    /// when Fedora died between OCFL committing a version and its own database committing (issue #459).
    /// </summary>
    Task<Result<int>> GetFedoraVersionCount(string? pathUnderFedoraRoot);

    // This is the only operation that takes a version
    Task<Result<PreservedResource?>> GetResourceLightweight(string? pathUnderFedoraRoot, string? version, Transaction? transaction = null);
    
    Task<Result<Container?>> CreateContainer(string pathUnderFedoraRoot, string callerIdentity, string? name, Transaction? transaction = null, CancellationToken cancellationToken = default);
    Task<Result<Container?>> CreateContainerWithinArchivalGroup(string pathUnderFedoraRoot, string callerIdentity, string? name, Transaction? transaction = null, CancellationToken cancellationToken = default);
    Task<Result<ArchivalGroup?>> CreateArchivalGroup(string pathUnderFedoraRoot, string callerIdentity, string name, Transaction transaction, CancellationToken cancellationToken = default);
    Task<Result<Binary?>> PutBinary(Binary binary, string callerIdentity, Transaction transaction, CancellationToken cancellationToken = default);
    Task<Result<ArchivalGroup?>> GetValidatedArchivalGroupForImportJob(string pathUnderFedoraRoot, Transaction? transaction = null);
    /// <summary>
    /// What an import job needs to know before it starts, without building the group (issue #515):
    /// the existing Archival Group's current version, or null when nothing is at the path and a group
    /// can be created there. Makes the same checks as <see cref="GetValidatedArchivalGroupForImportJob"/>,
    /// including that Fedora's versions agree with OCFL's, but doesn't load every child.
    /// </summary>
    Task<Result<ObjectVersion?>> GetArchivalGroupVersionForImportJob(string pathUnderFedoraRoot, Transaction? transaction = null);
   Task<Result<PreservedResource>> Delete(PreservedResource resource, string callerIdentity, Transaction transaction, CancellationToken cancellationToken = default);
   Task<Result> DeleteContainerOutsideOfArchivalGroup(string pathUnderFedoraRoot, string callerIdentity, bool purge, CancellationToken cancellationToken);
   /// <summary>
   /// Replaces a Container's or Binary's display name (dc:title) with its Name - issue #347. Never
   /// changes the id, slug or path. For a Binary the title is on its fcr:metadata.
   /// </summary>
   Task<Result<PreservedResource>> Rename(PreservedResource resource, string callerIdentity, Transaction transaction, CancellationToken cancellationToken = default);
   Task<Result> UpdateContainerMetadata(string pathUnderFedoraRoot, string? name, string callerIdentity, Transaction transaction, CancellationToken cancellationToken = default);
   Task<Result<SearchCollectiveFedora?>> GetBasicSearchResults(string text, int page, int pageSize, CancellationToken cancellationToken = default);

    // Transactions
    Task<Transaction> BeginTransaction();
    Task<HttpStatusCode> GetTransactionHttpStatus(Transaction tx);

    /// <summary>
    /// As <see cref="GetTransactionHttpStatus(Transaction)"/>, but abandoned when
    /// <paramref name="cancellationToken"/> is cancelled: a GET of a transaction past its expiry blocks
    /// until the commit ends, which can take far longer than a caller is willing to wait.
    /// </summary>
    Task<HttpStatusCode> GetTransactionHttpStatus(Transaction tx, CancellationToken cancellationToken);
    Task KeepTransactionAlive(Transaction tx);
    Task CommitTransaction(Transaction tx, CancellationToken cancellationToken);
    Task RollbackTransaction(Transaction tx);
}