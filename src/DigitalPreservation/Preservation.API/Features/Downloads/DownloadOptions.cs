using System.Security.Claims;

namespace Preservation.API.Features.Downloads;

public class DownloadOptions
{
    public const string Downloads = "Downloads";

    /// <summary>In <see cref="Roles"/>, lets every caller download, whatever roles they have.</summary>
    public const string AnyCaller = "*any*";

    /// <summary>
    /// The Entra app roles that may download preserved files; a caller needs one of them. Empty
    /// means nobody may. <see cref="AnyCaller"/> is for use until the role exists in Entra.
    /// </summary>
    public string[] Roles { get; set; } = [];

    /// <summary>How long a copy stays available before it is removed.</summary>
    public int LifetimeDays { get; set; } = 7;

    /// <summary>How long to wait for a copy to appear before reporting that it failed.</summary>
    public int CopyTimeoutMinutes { get; set; } = 15;

    /// <summary>
    /// Extra minutes to wait for each GiB above 5 GiB. Above that size the Storage API makes a
    /// multipart copy and reads it all back to verify it, and only then reports it ready (RFC 009,
    /// #512 review), which takes longer the bigger the file. One minute a GiB allows for a read-back
    /// at about 17 MB/s, well below what the Storage API reads at, so it only fails a copy that has
    /// really stalled.
    /// </summary>
    public int CopyTimeoutMinutesPerGibOver5Gib { get; set; } = 1;

    /// <summary>The Storage API's limit for a single copy; larger files are copied in parts.</summary>
    private const long SingleCopyMaxBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>How long to wait for the copy of a file of <paramref name="size"/> bytes.</summary>
    public TimeSpan CopyTimeoutFor(long size)
    {
        var timeout = TimeSpan.FromMinutes(CopyTimeoutMinutes);
        if (size <= SingleCopyMaxBytes)
        {
            return timeout;
        }
        const long gib = 1024L * 1024 * 1024;
        var gibOver = (size - SingleCopyMaxBytes + gib - 1) / gib;
        return timeout + TimeSpan.FromMinutes(gibOver * CopyTimeoutMinutesPerGibOver5Gib);
    }

    public bool Permits(ClaimsPrincipal caller) =>
        Roles.Contains(AnyCaller) || Roles.Any(role => caller.IsInRole(role) || caller.HasClaim("roles", role));
}
