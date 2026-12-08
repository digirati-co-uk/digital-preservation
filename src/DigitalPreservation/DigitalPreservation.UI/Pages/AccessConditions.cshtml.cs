using System.Text;
using DigitalPreservation.UI.Pages.Shared;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Preservation.Client;

namespace DigitalPreservation.UI.Pages;

/// <summary>
/// The installation's access condition profile, laid out for the people who choose access
/// conditions (issue #536). Read-only: it shows the same profile the Deposit page writes METS from.
/// </summary>
public class AccessConditionsModel(IPreservationApiClient preservationApiClient) : PageModel
{
    public AccessConditionsReference? Reference { get; private set; }
    public string? Error { get; private set; }

    public async Task OnGet(CancellationToken cancellationToken)
    {
        await Load(cancellationToken);
    }

    /// <summary>The statements as a CSV file, for keeping beside other systems' lists.</summary>
    public async Task<IActionResult> OnGetCsv(CancellationToken cancellationToken)
    {
        await Load(cancellationToken);
        if (Reference?.Statements == null) return NotFound();

        // The byte order mark makes Excel read the file as UTF-8.
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(Reference.StatementsCsv())).ToArray();
        return File(bytes, "text/csv", FileName(Reference.Profile.Version));
    }

    public static string FileName(string? version)
    {
        var safeVersion = new string((version ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_').ToArray());
        return safeVersion.Length == 0 ? "access-conditions.csv" : $"access-conditions-{safeVersion}.csv";
    }

    private async Task Load(CancellationToken cancellationToken)
    {
        var result = await preservationApiClient.GetAccessConditions(cancellationToken);
        if (result is { Success: true, Value: not null })
        {
            Reference = AccessConditionsReference.From(result.Value);
        }
        else
        {
            Error = result.ErrorMessage ?? "The Preservation API returned no access condition profile.";
        }
    }
}
