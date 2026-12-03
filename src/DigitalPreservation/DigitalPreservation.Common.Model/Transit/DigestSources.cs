using DigitalPreservation.Utils;

namespace DigitalPreservation.Common.Model.Transit;

/// <summary>
/// Where a file's SHA-256 came from (RFC 009 decision B, #492). A digest isn't required from any
/// particular source, but the platform records which a file had, and shows them.
/// </summary>
/// <remarks>
/// A <b>declared</b> digest comes from the depositor: a supplied METS file, a BagIt manifest, or
/// <c>x-amz-meta-sha256</c> on the S3 object. An <b>observed</b> one is computed by the platform from
/// its own copy: S3's whole-file SHA-256 from the upload, the pipeline's Siegfried hash (recorded
/// under Brunnhilde, which runs it), or the read-back of a copy the platform made itself. Every one
/// of them has to agree before a file is preserved. The names are written into preserved METS, so
/// they say what each source is, for a reader who has nothing else to go on.
/// </remarks>
public static class DigestSources
{
    /// <summary>Observed: S3's SHA-256 of the whole file, computed as it was uploaded.</summary>
    public const string S3 = "S3";

    /// <summary>Declared: a SHA-256 in the S3 object's metadata, <c>x-amz-meta-sha256</c>.</summary>
    public const string S3Metadata = "S3 metadata";

    /// <summary>
    /// Observed: the SHA-256 the platform labelled its own copy with, after reading the copy back
    /// (an export of a large file: <c>x-amz-meta-sha256-source: platform-verified-copy</c>, #527).
    /// Not a depositor's declaration (#528 review).
    /// </summary>
    public const string PlatformVerifiedCopy = "Platform verified copy";

    /// <summary>Declared: the deposit's BagIt <c>manifest-sha256.txt</c>.</summary>
    public const string BagIt = "BagIt";

    /// <summary>Declared: a METS file the depositor supplied.</summary>
    public const string Mets = "METS";

    private static readonly HashSet<string> DeclaredSources =
        new([S3Metadata, BagIt, Mets], StringComparer.OrdinalIgnoreCase);

    public static bool IsDeclared(string source) => DeclaredSources.Contains(source);

    /// <summary>
    /// For example <c>declared: BagIt; observed: S3, Brunnhilde</c>, or null when there are none.
    /// This is what the METS records as the fixity's <c>messageDigestOriginator</c>.
    /// </summary>
    /// <summary>The sources in a description <see cref="Describe"/> wrote, such as a METS records.</summary>
    public static List<string> Parse(string? description) =>
        (description ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(WithoutKind)
            .SelectMany(part => part.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .ToList();

    private static string WithoutKind(string part)
    {
        foreach (var kind in (string[])["declared:", "observed:"])
        {
            if (part.StartsWith(kind, StringComparison.OrdinalIgnoreCase))
            {
                return part[kind.Length..];
            }
        }
        return part;
    }

    /// <summary>
    /// Both descriptions' sources together, for a digest that hasn't changed (#528 review): a file
    /// re-added to a METS keeps the sources recorded for it before, as well as gaining any new ones.
    /// </summary>
    public static string? Merge(string? recorded, string? incoming) =>
        Describe(Parse(recorded).Concat(Parse(incoming)));

    public static string? Describe(IEnumerable<string?> sources)
    {
        var distinct = sources
            .SelectMany(s => (s ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Where(s => s.HasText())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var declared = distinct.Where(IsDeclared).ToList();
        var observed = distinct.Where(s => !IsDeclared(s)).ToList();
        var parts = new List<string>();
        if (declared.Count > 0) parts.Add("declared: " + string.Join(", ", declared));
        if (observed.Count > 0) parts.Add("observed: " + string.Join(", ", observed));
        return parts.Count > 0 ? string.Join("; ", parts) : null;
    }
}
