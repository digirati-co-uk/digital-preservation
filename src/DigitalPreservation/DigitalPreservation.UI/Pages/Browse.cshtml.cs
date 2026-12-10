using System.Xml.Linq;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.AccessConditions;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Mets;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Core.Web;
using DigitalPreservation.UI.Features.Preservation;
using DigitalPreservation.UI.Features.Preservation.Requests;
using DigitalPreservation.UI.Features.Repository.Requests;
using DigitalPreservation.UI.Infrastructure;
using DigitalPreservation.Utils;
using System.Net;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Preservation.Client;

namespace DigitalPreservation.UI.Pages;

public class BrowseModel(
    IOptions<PreservationOptions> preservationOptions,
    IMediator mediator, 
    IPreservationApiClient preservationApiClient, 
    ILogger<BrowseModel> logger,
    IMemoryCache memoryCache,
    IMetsParser metsParser) : PageModel
{
    public bool HasPredictableIIIFPath { get; set; }
    public PreservedResource? Resource { get; set; }

    /// <summary>
    /// Why the resource couldn't be read, when the reason isn't that it doesn't exist (#560).
    /// </summary>
    public string? ReadFailure { get; set; }

    public List<Deposit> ActiveDepositsForArchivalGroupsInContainer { get; set; } = [];
    public string? PathUnderRoot { get; set; }
    public string? ArchivalGroupPath { get; set; }
    
    // When browsing an Archival Group, use the OCFL object for speed
    public ArchivalGroup? CachedArchivalGroup { get; set; }
    public WorkingFile? WorkingFile { get; set; }
    public WorkingDirectory? WorkingDirectory { get; set; }
    public WorkingDirectory? MetsWorkingDirectory { get; set; }
    /// <summary>
    /// The installation's access condition profile (issue #433), so the metadata column labels
    /// statements and derived values as the deposit page does. Null when it can't be fetched: the
    /// column then shows them by METS type and value.
    /// </summary>
    public AccessConditionProfile? AccessConditionProfile { get; private set; }
    
    
    // When we are on an archival group
    public List<Deposit> Deposits { get; set; } = [];
    public Dictionary<string, List<ImportJobResult>> ImportJobResultsForNewDeposits { get; set; } = new();

    
    public async Task<IActionResult> OnGet(string? pathUnderRoot, [FromQuery] string? view, CancellationToken cancellationToken)
    {
        string? version = null;
        PathUnderRoot = pathUnderRoot;
        var profileResult = await preservationApiClient.GetAccessConditions(cancellationToken);
        if (profileResult.Success) AccessConditionProfile = profileResult.Value;
        var resourcePath = $"{PreservedResource.BasePathElement}/{pathUnderRoot ?? string.Empty}";
        Resource = await TryGetResourceFromCachedArchivalGroup(pathUnderRoot, cancellationToken);
        if (archivalGroupReadFailure is { } groupFailure)
        {
            // The resource itself may read, but everything this page shows for it comes from its
            // Archival Group, so show why that can't be read rather than a page with half of it (#560).
            return ShowReadFailure(resourcePath, groupFailure);
        }
        if (Resource != null && CachedArchivalGroup != null)
        {
            Resource.PartOf = CachedArchivalGroup.Id;
            version = CachedArchivalGroup.Version!.OcflVersion!;
            await TrySetWorkingFileAndDirectoryFromMets(version);
        }
        if(ShouldRedirectToMetsView(pathUnderRoot, view))
        {
            return Redirect("/browse/" + CachedArchivalGroup!.GetPathUnderRoot() 
                                      + "?view=mets" + (version.HasText() ? "&version=" + version : ""));           
        }
        if (Resource == null)
        {
            // The resource is not an Archival Group and is not in an Archival Group
            var result = await mediator.Send(new GetResource(resourcePath), cancellationToken);
            if (result.Success)
            {
                Resource = result.Value;
            }
            else if (ReadFailureFor(result) is { } failure)
            {
                // Not "not found": the resource may well exist, and saying it doesn't sends whoever
                // is looking the wrong way (#560, seen in the Fedora 7.0.0 rollback rehearsal).
                return ShowReadFailure(resourcePath, failure);
            }
        }

        if (Resource == null)
        {
            return NotFound();
        }
        
        if (Resource is Container container)
        {
            var path = container.Id!.PathAndQuery;
            if (path.Split('/', StringSplitOptions.RemoveEmptyEntries).Length > 2)
            {
                var query = new DepositQuery
                {
                    ArchivalGroupPathParent = path
                };
                var potentialGhostDepositResult = await mediator.Send(new GetDeposits(query), cancellationToken);
                if (potentialGhostDepositResult.Success)
                {
                    ActiveDepositsForArchivalGroupsInContainer = potentialGhostDepositResult.Value!.Deposits
                        .Where(d => !d.ArchivalGroup!.PathAndQuery.RemoveStart(path + "/")!.Contains('/'))
                        .ToList();
                }
            }
        }
        
        var name = Resource.Name ?? Resource.Id!.GetSlug()?.UnEscapeFromUriNoHashes();
        switch (Resource.Type)
        {
            case nameof(ArchivalGroup):
                
                if (view is ViewValues.Mets or ViewValues.ParsedMets)
                {
                    var metsResult = await preservationApiClient.GetMetsStream(resourcePath, view == ViewValues.ParsedMets, cancellationToken);
                    if (metsResult is { Item1: not null, Item2: not null })
                    {
                        return File(metsResult.Item1, metsResult.Item2);
                    }
                }
                ViewData["Title"] = $"📦 {name}";
                ArchivalGroupPath = PathUnderRoot;
                var parentSlug = ArchivalGroupPath?.GetParent()?.GetSlug();
                HasPredictableIIIFPath = parentSlug != null
                    && preservationOptions.Value.IiifPredictableParents.Contains(parentSlug);
                var query = new DepositQuery
                {
                    ArchivalGroupPath = PathUnderRoot,
                    OrderBy = DepositQuery.Created,
                    ShowAll = true
                };
                var depositsResult = await mediator.Send(new GetDeposits(query), cancellationToken);
                if (depositsResult.Success)
                {
                    Deposits = depositsResult.Value!.Deposits;
                    await GetJobsForActiveDeposits(cancellationToken);
                }
                break;
            case nameof(Container):
                ViewData["Title"] = $"📁 {name}";
                break;
            case nameof(Binary):
                ViewData["Title"] = $"🗎 {name}";
                break;
            case "RepositoryRoot":
                ViewData["Title"] = $"Browse Repository";
                break;
        }

        if (Resource.PartOf != null)
        {
            ArchivalGroupPath = Resource.PartOf.GetPathUnderRoot();
        }
     
        return Page();
    }

    private bool ShouldRedirectToMetsView(string? pathUnderRoot, string? view)
    {
        return (view != ViewValues.Mets && view != ViewValues.ParsedMets) && 
               CachedArchivalGroup != null && 
               WorkingDirectory == null && 
               WorkingFile == null && 
               MetsUtils.IsMetsFile(pathUnderRoot!.GetSlug());
    }

    private async Task TrySetWorkingFileAndDirectoryFromMets(string version)
    {
        var agResourcePath = CachedArchivalGroup!.Id!.AbsolutePath;
        
        var cacheKey = $"METS-{agResourcePath}?version={version}";
        var metsWrapper = memoryCache.TryGetValue(cacheKey, out MetsFileWrapper? wrapper) ? wrapper : null;
        if (metsWrapper == null)
        {
            var metsResult = await preservationApiClient.GetMetsStream(agResourcePath);
            if (metsResult is { Item1: not null, Item2: not null })
            {
                try
                {
                    var xMets = XDocument.Load(metsResult.Item1);
                    var result = metsParser.GetMetsFileWrapperFromXDocument(CachedArchivalGroup.Id, xMets);
                    if (result is { Success: true, Value: not null })
                    {
                        metsWrapper = result.Value;
                        memoryCache.Set(cacheKey, metsWrapper, TimeSpan.FromMinutes(3));
                    }
                }
                catch (Exception e)
                {
                    logger.LogError(e, "Failed to load mets file");
                }
            }
        }
        if(metsWrapper?.PhysicalStructure == null)
        {
            logger.LogWarning("Could not obtain METS file for archival group.");
            return;
        }

        MetsWorkingDirectory = metsWrapper.PhysicalStructure;
        
        // The METS file reflects the original layout

        var localPath = GetLocalPath(Resource!);
        if (Resource is Container)
        {
            WorkingDirectory = MetsWorkingDirectory.FindDirectory(localPath, create:false);
        }
        else if (Resource is Binary)
        {
            WorkingFile = MetsWorkingDirectory.FindFile(localPath!);
        }
    }

    public string? GetLocalPath(PreservedResource resource)
    {
        if (CachedArchivalGroup == null)
        {
            return null;
        }
        return resource.Id
            .GetPathUnderRoot(true)!
            .UnEscapePathElementsNoHashes()
            .RemoveStart(CachedArchivalGroup.GetPathUnderRoot() ?? "")
            .RemoveStart("/");
    }

    /// <summary>
    /// Set when the resource's Archival Group, found through its PartOf, couldn't be read for a
    /// reason other than not being there.
    /// </summary>
    private (int StatusCode, string Message)? archivalGroupReadFailure;

    private PageResult ShowReadFailure(string resourcePath, (int StatusCode, string Message) failure)
    {
        logger.LogWarning("Could not read {ResourcePath}: {Message}", resourcePath, failure.Message);
        ReadFailure = failure.Message;
        ViewData["Title"] = "This can't be read";
        Response.StatusCode = failure.StatusCode;
        return Page();
    }

    /// <summary>
    /// Microsoft.Identity.Web's code for "no token could be got for this user without them signing
    /// in again" (MsalUiRequiredException), as it appears in the failure's message.
    /// </summary>
    internal const string SignInRequiredErrorCode = "IDW10502";

    /// <summary>The longest API message shown; the full one is in the log.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>
    /// A failed read that isn't a 404, as the status to answer with and a message to show. A 404 is
    /// null: the page still answers Not Found for that. Anything else, a 500 from the Storage API, a
    /// refused token, a timeout, a deleted resource, says what happened, with the API's own message,
    /// because the resource may exist (#560).
    /// </summary>
    public static (int StatusCode, string Message)? ReadFailureFor(Result result)
    {
        if (result.Success || result.ErrorCode == ErrorCodes.NotFound)
        {
            return null;
        }
        var status = result.ToProblemDetails().Status ?? (int)HttpStatusCode.InternalServerError;
        var signInAgain = string.Empty;
        if (status == (int)HttpStatusCode.Unauthorized)
        {
            // A 401 here is one of two things, and the UI can't tell which. Most likely the API
            // refused the signed-in person's own delegated token (AuthTokenInjector gets it with
            // GetAccessTokenForUserAsync), for example after consent was revoked; signing in again
            // may fix that. But the Preservation API also passes on a 401 from the Storage API,
            // which refused the Preservation API's own credentials; signing in again won't fix that.
            // So say both. Don't send them to sign in automatically: if the API goes on refusing,
            // every sign-in would come straight back here, in a loop. And this page can't answer
            // 401 itself, with no challenge to go with it, so it answers 502.
            status = (int)HttpStatusCode.BadGateway;
            signInAgain = " The request wasn't authorised. If it was your sign-in that wasn't accepted, signing out and " +
                          "in again may fix it. If that doesn't, the problem is between the platform's own services.";
        }
        else if (result.ErrorMessage?.Contains(SignInRequiredErrorCode, StringComparison.Ordinal) == true)
        {
            // The UI couldn't get a token for the person at all (Microsoft.Identity.Web's
            // MsalUiRequiredException, which the client reports as UnknownError): typically a
            // sign-in that has outlived its tokens. Signing in again is the fix.
            signInAgain = " Your sign-in needs renewing: sign out and in again.";
        }
        var reason = result.ErrorMessage.HasText() ? result.ErrorMessage! : "No reason was given.";
        if (reason.Length > MaxReasonLength)
        {
            // Some messages carry a whole upstream error page.
            reason = reason[..MaxReasonLength] + "…";
        }
        return (status, $"The Preservation API couldn't read this ({result.ErrorCode ?? ErrorCodes.UnknownError}): {reason}{signInAgain}");
    }

    private async Task<PreservedResource?> TryGetResourceFromCachedArchivalGroup(string? pathUnderRoot, CancellationToken cancellationToken)
    {
        var resourcePath = $"{PreservedResource.BasePathElement}/{pathUnderRoot}";
        if (pathUnderRoot is null or "/" or "")
        {
            return null;
        }
        var parts = pathUnderRoot.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            // cannot be an AG or in an AG, we don't allow them in the root
            return null;
        }

        // Is there an archival group in the cache that matches this resourcePath, or is the parent of this resourcePath?
        var testPath = pathUnderRoot;
        while (testPath.HasText() && testPath != "/" && testPath.Contains('/'))
        {
            var cacheKey = CacheKey(testPath);
            logger.LogInformation("Seeing if there is an Archival Group in the cache for {CacheKey}", cacheKey);
            CachedArchivalGroup = memoryCache.TryGetValue(cacheKey, out ArchivalGroup? archivalGroup) ? archivalGroup : null;
            if (CachedArchivalGroup != null)
            {
                logger.LogInformation("Archival Group was found for {CacheKey}", cacheKey);
                break;
            }
            testPath = testPath.GetParent();
        }

        if (CachedArchivalGroup != null && Request.Headers.CacheControl == "no-cache")
        {
            // A hard-refresh from the client will force a rebuild of the cached version
            CachedArchivalGroup = null;
        }

        if (CachedArchivalGroup == null)
        {
            // If not, get the resource.
            var result = await mediator.Send(new GetResource(resourcePath), cancellationToken);
            if (result.Success)
            {
                ArchivalGroup? archivalGroupToBeCached = null;
                var preservedResource = result.Value;
                if (preservedResource == null)
                {
                    // This is going to cause a problem in the rest of the flow
                    logger.LogWarning("No resource returned for {ResourcePath}", resourcePath);
                    return null;
                }
                if (preservedResource is ArchivalGroup group)
                {
                    // If it is an archival group, hang on to it.
                    logger.LogInformation("{ResourcePath} is an Archival Group", resourcePath);
                    archivalGroupToBeCached = group;
                }
                else if (preservedResource.PartOf != null)
                {
                    // If it's partOf an archival group, get the archival group.
                    result = await mediator.Send(new GetResource(preservedResource.PartOf.AbsolutePath), cancellationToken);
                    archivalGroupReadFailure = ReadFailureFor(result) is { } groupFailure
                        ? (groupFailure.StatusCode, $"This is part of an Archival Group that couldn't be read. {groupFailure.Message}")
                        : null;
                    archivalGroupToBeCached = result.Value as ArchivalGroup;
                    if (archivalGroupToBeCached != null)
                    {
                        logger.LogInformation("ArchivalGroup {ArchivalGroup} recovered from .PartOf for {ResourcePath}",
                            archivalGroupToBeCached.Id!.AbsolutePath, resourcePath);
                    }
                    else
                    {
                        logger.LogInformation("No archival group found on path {ResourcePath}", resourcePath);
                    }
                }

                if (archivalGroupToBeCached != null)
                {
                    var agPathUnderRoot = archivalGroupToBeCached.GetPathUnderRoot();
                    // The Storage API caches archival groups for a long time, because they are by definition immutable.
                    // But we can still avoid requesting huge AGs on every request by caching here for a short time.
                    memoryCache.Set(CacheKey(agPathUnderRoot!), archivalGroupToBeCached, TimeSpan.FromMinutes(3));
                    CachedArchivalGroup = archivalGroupToBeCached;
                }
            }
        }

        if (CachedArchivalGroup == null)
        {
            logger.LogInformation("No CachedArchivalGroup retrievable.");
            return null;
        }

        if (CachedArchivalGroup.Id!.AbsolutePath.RemoveStart("/") == resourcePath.RemoveStart("/"))
        {
            logger.LogInformation("{ResourcePath} is the archival group itself, returning", resourcePath);
            return CachedArchivalGroup;
        }
        
        // /repository/folder/folder/ag/folder/folder/file
        var localPath = resourcePath
            .RemoveStart("/")
            .RemoveStart(CachedArchivalGroup.Id.AbsolutePath.RemoveStart("/")!)
            .RemoveStart("/");
        var resourceInAg = CachedArchivalGroup.FindResource(localPath);
        if (resourceInAg is not null)
        {
            logger.LogInformation("Found resource of type {Type} for {LocalPath} within ArchivalGroup {ArchivalGroup}",
                resourceInAg.Type, localPath, CachedArchivalGroup.Id.AbsolutePath);
        }
        else
        {
            logger.LogInformation("No resource found at path {LocalPath} within Archival Group {ArchivalGroup}",
                localPath, CachedArchivalGroup.Id.AbsolutePath);
        }
        return resourceInAg;

        string CacheKey(string s) => $"AG-UI-{s}";
    }

    private async Task GetJobsForActiveDeposits(CancellationToken cancellationToken)
    {
        foreach (var deposit in Deposits)
        {
            if (deposit.Status == DepositStates.New)
            {
                var result = await DepositJobResultFetcher.GetImportJobResults(deposit.Id!.GetSlug()!, mediator, cancellationToken);
                if (result is { Success: true, Value: not null })
                {
                    ImportJobResultsForNewDeposits[deposit.Id!.GetSlug()!] = result.Value;
                }
            }
        }
    }

    public async Task<IActionResult> OnPost(string? pathUnderRoot, string? containerSlug, string? containerTitle, CancellationToken cancellationToken)
    {
        if (containerSlug.IsNullOrWhiteSpace())
        {
            TempData[TempDataKeys.ContainerError] = "Missing container name";
            return Redirect(Request.Path);
        }

        var slug = containerSlug.ToLowerInvariant();
        var slugValidResult = ValidateNewContainerSlug(slug);
        if (slugValidResult.Success)
        {
            var result = await mediator.Send(new CreateContainer(pathUnderRoot, slug, containerTitle), cancellationToken);
            if(result is { Success: true, Value: not null })
            {
                TempData[TempDataKeys.ContainerCreated] = ContainerCreatedMessage(result.Value);
            }
            else
            {
                TempData[TempDataKeys.ContainerError] = "Failed to create Container: " + result.CodeAndMessage();
            }
            return Redirect(Request.Path);
        }

        TempData[TempDataKeys.ContainerError] = slugValidResult.ErrorMessage;
        return Redirect(Request.Path);
    }

    /// <summary>
    /// "Created Container", with the new container's name linking to it. HTML, rendered raw, so
    /// everything that came from the caller is encoded here.
    /// </summary>
    public static string ContainerCreatedMessage(Container container)
    {
        var href = WebUtility.HtmlEncode($"/browse/{container.GetPathUnderRoot()}");
        var name = WebUtility.HtmlEncode(container.Name ?? container.GetSlug() ?? "");
        // alert-link: the alert's own dark text colour. Bootstrap's default link blue fails WCAG AA
        // contrast on the success alert's green (3.46:1).
        return $"Created Container {container.StringIcon} <a class=\"alert-link\" href=\"{href}\">{name}</a>";
    }

    private static Result ValidateNewContainerSlug(string slug)
    {
        if (PreservedResource.ValidSlug(slug, out var reason))
        {
            return Result.Ok();
        }

        return Result.Fail(ErrorCodes.BadRequest, reason);
    }

    public string GetIIIFManifest()
    {
        return $"{preservationOptions.Value.ManifestHost}/{Resource?.GetPathUnderRoot()}";
    }
}