using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Import;
using DigitalPreservation.Core.Configuration;
using DigitalPreservation.UI.Features.Preservation.Requests;
using DigitalPreservation.UI.Infrastructure;
using DigitalPreservation.Utils;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Options;

namespace DigitalPreservation.UI.Pages.Deposits.ImportJobs;

public class ImportJobModel(IMediator mediator, IOptions<FeatureFlagOptions> featureFlags) : PageModel
{
    /// <summary>
    /// Whether to offer "keep this out of the Activity Stream" alongside Preserve. The same flag
    /// that puts "Normalise METS IDs" on the deposit's Actions menu, because that is the change it
    /// is for - a migration done by hand should be able to leave the same clean history the bulk
    /// tool does.
    /// </summary>
    public bool ShowNormaliseMetsIds => featureFlags.Value.ShowNormaliseMetsIds;

    public async Task OnGet(string depositId, string importJobId, CancellationToken cancellationToken)
    {
        ImportJobId = importJobId;
        if (importJobId == "diff")
        {
            ViewData["Title"] = "Diff for deposit " + depositId;
            var result = await mediator.Send(new GetDiffImportJob(depositId), cancellationToken);
            List<PreservedResource> itemsWithInvalidSlugs = [];
            string? invalidSlugMessage = null;
            if (result.Value != null)
            {
                (itemsWithInvalidSlugs, invalidSlugMessage) = result.Value.ItemsWithInvalidSlugs();
            }
            if (result is { Success: true, Value: not null })
            {
                ImportJob = result.Value;
                ItemsWithInvalidSlugs = itemsWithInvalidSlugs;
                ItemsWithInvalidSlugsMessage = invalidSlugMessage;
                AddedBinariesWithInvalidContentTypes = ImportJob.AddedBinariesWithInvalidContentTypes();
                ViewData["Title"] = $"Diff from {depositId} to {ImportJob.ArchivalGroupName ?? ImportJob.ArchivalGroup.GetPathUnderRoot()}";
                return;
            }
            TempData[TempDataKeys.Error] = result.CodeAndMessage() + (invalidSlugMessage != null ? $" ({invalidSlugMessage})" : "");
        }
        else if (importJobId == "custom")
        {
            ViewData["Title"] = "To be implemented" ;
            TempData[TempDataKeys.Error] = "Custom import Job UI not implemented yet";
        }
        else
        {
            ViewData["Title"] = "Import Job Result " + importJobId ;
            var result = await mediator.Send(new GetImportJobResult(depositId, importJobId), cancellationToken);
            if (result.Success)
            {
                // Display the existing job, which may be running or may not
                ImportJobResult = result.Value;
                return;
            }
            TempData[TempDataKeys.Error] = result.CodeAndMessage();
        }
    }

    public async Task<IActionResult> OnPostExecuteDiffDirect(
        [FromRoute] string depositId,
        [FromRoute] string importJobId,
        [FromForm] bool suppressActivityStreamEvent,
        [FromForm] int notScannedCount,
        [FromForm] bool confirmNotScanned,
        [FromForm] int infectedCount,
        [FromForm] bool confirmInfected,
        [FromForm] string[]? infectedPath,
        [FromForm] string[]? infectedFound,
        [FromForm] string[]? infectedDigest)
    {
        if (InfectedRefusal(infectedCount, confirmInfected) is { } infectedRefusal)
        {
            TempData[TempDataKeys.Error] = infectedRefusal;
            return Redirect($"/deposits/{depositId}/importjobs/diff");
        }

        if (NotScannedRefusal(notScannedCount, confirmNotScanned) is { } refusal)
        {
            TempData[TempDataKeys.Error] = refusal;
            return Redirect($"/deposits/{depositId}/importjobs/diff");
        }

        // Only now that nothing on this page stops the import: the tick is recorded against the
        // deposit, for exactly the files this page showed, with the content it showed (#551).
        // If the deposit has another by now, the API refuses the job and the page shows it.
        var toAcknowledge = InfectedFilesShown(infectedPath, infectedFound, infectedDigest);
        if (confirmInfected && toAcknowledge.Count > 0)
        {
            var acknowledged = await mediator.Send(new AcknowledgeInfectedFiles(depositId, toAcknowledge), CancellationToken.None);
            if (acknowledged.Failure)
            {
                TempData[TempDataKeys.Error] = acknowledged.CodeAndMessage();
                return Redirect($"/deposits/{depositId}/importjobs/diff");
            }
        }

        // Belt and braces: the checkbox is only rendered under the flag, but a posted form is not
        // where the decision should be trusted from.
        var suppress = suppressActivityStreamEvent && ShowNormaliseMetsIds;

        // Deliberately CancellationToken.None, not the request's own token (review feedback on
        // #418): SendDiffImportJob's round trip to the Preservation API hands the job to the
        // Storage API and then records it in the Preservation API's own database - once the
        // Storage API has accepted the job, it is already running, so a browser disconnect at that
        // exact moment must not be allowed to abort the follow-up save and leave the job queued in
        // Storage but unrecorded here (see issue #428, which fixes the same gap from the Preservation
        // API's side for every caller, not just this one). Every other call on this page is a single
        // round trip to one system, where cancelling on disconnect is the right default and stays on
        // the real token.
        var result = await mediator.Send(new SendDiffImportJob(depositId, suppress), CancellationToken.None);
        if (result.Success)
        {
            var importJobResult = result.Value;
            return Redirect($"/deposits/{depositId}/importjobs/{importJobResult!.Id!.GetSlug()}");
        }
        
        TempData[TempDataKeys.Error] = result.CodeAndMessage();
        return Redirect($"/deposits/{depositId}/importjobs/diff");
    }

    /// <summary>
    /// RFC 009 decision C (#492): when the diff listed files that weren't fully virus-scanned, the
    /// checkbox asking to preserve them anyway is required. It's checked here as well as in the
    /// browser. The API has no such flag, by design: it lists them, and the UI asks.
    /// </summary>
    /// <returns>Why the import can't run yet, or null when it can.</returns>
    public static string? NotScannedRefusal(int notScannedCount, bool confirmNotScanned) =>
        notScannedCount > 0 && !confirmNotScanned
            ? $"{notScannedCount} file(s) were not fully virus-scanned. Tick the box to preserve them anyway."
            : null;

    /// <summary>
    /// #551: when the diff listed files with a virus that nobody has acknowledged, the checkbox
    /// asking to preserve them anyway is required. Checked here as well as in the browser, and
    /// again by the API, which refuses a job that includes an unacknowledged infected file.
    /// </summary>
    /// <param name="infectedCount">How many unacknowledged infected files the page showed.</param>
    /// <returns>Why the import can't run yet, or null when it can.</returns>
    public static string? InfectedRefusal(int infectedCount, bool confirmInfected) =>
        infectedCount > 0 && !confirmInfected
            ? $"A virus was found in {infectedCount} file(s). Tick the box to preserve them anyway, or remove them from the deposit."
            : null;

    /// <summary>
    /// The infected files the page showed beside the tick box, from its three parallel hidden fields:
    /// the path, what was found and the file's digest ("-" for a value there isn't one of).
    /// </summary>
    public static List<InfectedFile> InfectedFilesShown(string[]? paths, string[]? found, string[]? digests = null)
    {
        var files = new List<InfectedFile>();
        for (var i = 0; i < (paths?.Length ?? 0); i++)
        {
            if (!string.IsNullOrWhiteSpace(paths![i]))
            {
                files.Add(new InfectedFile { Path = paths[i], VirusFound = At(found, i), Digest = At(digests, i) });
            }
        }
        return files;
    }

    private static string? At(string[]? values, int i) =>
        values != null && i < values.Length && values[i] != "-" ? values[i] : null;

    public string? ImportJobId { get; set; }

    public ImportJob? ImportJob { get; set; }
    public List<PreservedResource> ItemsWithInvalidSlugs { get; set; } = [];
    public string? ItemsWithInvalidSlugsMessage { get; set; }
    public List<Binary> AddedBinariesWithInvalidContentTypes { get; set; } = [];
    
    public ImportJobResult? ImportJobResult { get; set; }
}