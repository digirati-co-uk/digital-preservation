using System.Text.Json.Serialization;
using DigitalPreservation.Common.Model.Transit.Extensions;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;

namespace DigitalPreservation.Common.Model.Transit;

public class WorkingFile : WorkingBase
{
    [JsonPropertyOrder(0)]
    [JsonPropertyName("type")]
    public override string Type { get; set; } = nameof(WorkingFile); 
    
    /// <summary>
    /// For files in deposits, this will be the mimetype supplied at upload time,
    /// or determined by the MimeTypes library, or determined by AWS S3, in that
    /// order. Compare with the same property on FileFormatMetadata.
    ///
    /// For files in METS, this is the mets:file element's MIMETYPE property.
    /// </summary>
    [JsonPropertyName("contentType")]
    [JsonPropertyOrder(14)]
    public string? ContentType { get; set; }

    [JsonPropertyName("digest")]
    [JsonPropertyOrder(15)]
    public string? Digest { get; set; }

    /// <summary>
    /// For files in deposits: where <see cref="Digest"/> came from: <see cref="DigestSources.S3"/>,
    /// <see cref="DigestSources.S3Metadata"/> or <see cref="DigestSources.PlatformVerifiedCopy"/> (#492).
    /// </summary>
    [JsonPropertyName("digestSource")]
    [JsonPropertyOrder(15)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DigestSource { get; set; }

    /// <summary>
    /// For files in METS: which digests the file had, as the METS recorded them in the fixity's
    /// <c>messageDigestOriginator</c>, such as "declared: BagIt; observed: S3, Brunnhilde" (#492).
    /// </summary>
    [JsonPropertyName("digestOriginator")]
    [JsonPropertyOrder(15)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DigestOriginator { get; set; }
    
    [JsonPropertyName("size")]
    [JsonPropertyOrder(16)]
    public long? Size { get; set; }

    [JsonPropertyName("links")]
    [JsonPropertyOrder(50)]
    public List<FileLink> Links { get; set; } = [];

    /// <summary>
    /// The extent a person entered for this file, from its MODS (issue #508); null when none was.
    /// Kept apart from <see cref="Metadata"/>, which is what tools measured and what is written back
    /// to the PREMIS: an entered value must never become a measured one.
    /// </summary>
    [JsonPropertyName("enteredExtent")]
    [JsonPropertyOrder(51)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EnteredExtent? EnteredExtent { get; set; }
    
    public WorkingFile ToRootLayout()
    {
        if (!LocalPath.StartsWith($"{FolderNames.BagItData}/"))
        {
            return this;
        }

        return new WorkingFile
        {
            LocalPath = LocalPath.RemoveStart($"{FolderNames.BagItData}/")!,
            MetsExtensions = MetsExtensions,
            Modified = Modified,
            Name = Name,
            ContentType = ContentType,
            Digest = Digest,
            Size = Size,
            Metadata = Metadata
        };
    }

    // TODO - how to spread this out to each specific class, so this doesn't know about implementations of Metadata
    /// <summary>
    /// Create a single FileFormatMetadata object from potentially more than one source (eg two different tools that ran)
    /// </summary>
    /// <returns></returns>
    public FileFormatMetadata? GetFileFormatMetadata()
    {
        var fileFormatMetadata = Metadata
            .OfType<FileFormatMetadata>()
            .ToList();

        if (fileFormatMetadata.Count == 0 && FolderNames.IsMetadata(LocalPath))
        {
            var digestMetadata = GetDigestMetadata();
            // These have not been analysed by file format pipelines
            var syntheticMetadata = new FileFormatMetadata
            {
                Source = "Synthetic",
                Timestamp = Modified,
                Digest = digestMetadata?.Digest ?? Digest,
                Size = Size,
                ContentType = ContentType
            };

            if (
                (ContentType == "application/octet-stream" || string.IsNullOrEmpty(ContentType)) 
                && 
                MimeTypes.TryGetMimeType(LocalPath.GetSlug(), out var foundMimeType))
            {
                syntheticMetadata.ContentType = foundMimeType;
            }

            return syntheticMetadata;
        }
        if (fileFormatMetadata.Count <= 1)
        {
            return fileFormatMetadata.SingleOrDefault();
        }

        var pronomKeys = fileFormatMetadata
            .Where(m => m.PronomKey.HasText())
            .Select(m => m.PronomKey!)
            .ToList();
        var contentTypes = fileFormatMetadata
            .Where(m => m.ContentType.HasText())
            .Select(m => m.ContentType!)
            .ToList();
        var size = fileFormatMetadata
            .Where(m => m is { Size: > 0 })
            .Select(m => m.Size!)
            .ToList();
        var formatNames = fileFormatMetadata
            .Where(m => m.FormatName.HasText())
            .Select(m => m.FormatName!)
            .ToList();
        var originalNames = fileFormatMetadata
            .Where(m => m.OriginalName.HasText())
            .Select(m => m.OriginalName!)
            .ToList();
        var storageLocations = fileFormatMetadata
            .Where(m => m.StorageLocation != null)
            .Select(m => m.StorageLocation!)
            .ToList();
        var digests = fileFormatMetadata
            .Where(m => m.Digest.HasText())
            .Select(m => m.Digest!)
            .ToList();

        // Should we require that ALL of these agree?
        // Pronom keys should definitely agree.
        // In practice, as Brunnhilde is using Siegfried, they should always agree.
        
        // Content types may be different from different sources - so while we can coalesce
        // them here, we must check them elsewhere.

        // (for now - we may have other sources later)
        if (pronomKeys.Count > 0 && pronomKeys.All(x => x == pronomKeys[0]))
        {
            return new FileFormatMetadata
            {
                Digest = digests[0], // check the digests metadata for mismatch
                PronomKey = pronomKeys[0],
                ContentType = contentTypes.FirstOrDefault(),
                Size = size[0],
                FormatName = formatNames[0],
                OriginalName = originalNames.FirstOrDefault(),
                StorageLocation = storageLocations.FirstOrDefault(),
                Source = string.Join(',', fileFormatMetadata.Select(m => m.Source)),
                Timestamp = fileFormatMetadata.Select(m => m.Timestamp).Max()
            };
        }

        // There is only one, or none
        return fileFormatMetadata.SingleOrDefault();
    }

    /// <summary>
    /// Every source that gave this deposit file a digest: S3 or a declaration, for
    /// <see cref="Digest"/>, then each tool or manifest in its metadata (#492). It doesn't check
    /// they agree; <see cref="GetDigestMetadata"/> does.
    /// </summary>
    public List<string> GetDigestSources()
    {
        var sources = new List<string>();
        if (Digest.HasText() && DigestSource.HasText())
        {
            sources.Add(DigestSource);
        }
        sources.AddRange(Metadata
            .OfType<IDigestMetadata>()
            .Where(m => m.Digest.HasText())
            .Select(m => m.Source));
        return sources;
    }

    public DigestMetadata? GetDigestMetadata()
    {
        var digestMetadata = Metadata
            .OfType<IDigestMetadata>()
            .Where(m => m.Digest.HasText())
            .ToList();
        var digests = digestMetadata
            .Select(m => m.Digest!)
            .ToList();
        if (digests.Count == 0)
        {
            return null;
        }
        if (digests.All(x => x == digests[0]))
        {
            return new DigestMetadata
            {
                Digest = digests[0],
                Source = string.Join(',', digestMetadata.Select(m => m.Source)),
                Timestamp = digestMetadata.Select(m => m.Timestamp).Max()
            };
        }
        // Mismatched digests stop the file being added to the METS. Name each source and digest, so
        // the person can see which disagree (#531 review): S3's own first, then the rest.
        var named = new List<string>();
        if (Digest.HasText())
        {
            named.Add($"{DigestSource ?? "the deposit file"} {Digest}");
        }
        named.AddRange(digestMetadata.Select(m => $"{m.Source} {m.Digest}"));
        throw new MetadataException($"Digests for {LocalPath} are not all the same: {string.Join(", ", named)}.");
    }

    public VirusScanMetadata? GetVirusScanMetadata()
    {
        return Metadata.OfType<VirusScanMetadata>().SingleOrDefault();
    }

    public ExifMetadata? GetExifMetadata()
    {
        return Metadata.OfType<ExifMetadata>().SingleOrDefault();
    }

    /// <summary>
    /// The file's extent: each value as measured when there is one, otherwise as entered by hand
    /// (issue #508). Null when there is neither.
    /// </summary>
    public EffectiveExtent? GetEffectiveExtent()
    {
        var measured = GetMeasuredExtent();
        var entered = EnteredExtent;
        var duration = measured.Duration ?? Positive(entered?.Duration);
        var width = measured.PixelWidth ?? Positive(entered?.PixelWidth);
        var height = measured.PixelHeight ?? Positive(entered?.PixelHeight);
        if (duration is null && width is null && height is null)
        {
            return null;
        }
        return new EffectiveExtent(duration, width, height,
            DurationEntered: measured.Duration is null && duration is not null,
            PixelWidthEntered: measured.PixelWidth is null && width is not null,
            PixelHeightEntered: measured.PixelHeight is null && height is not null);
    }

    /// <summary>
    /// What tools measured, each value only if positive: a tool reporting a duration or size of 0
    /// hasn't measured anything a person could not do better (issue #508).
    /// </summary>
    public (double? Duration, int? PixelWidth, int? PixelHeight) GetMeasuredExtent()
    {
        var measured = GetExtentMetadata();
        return (Positive(measured?.Duration), Positive(measured?.PixelWidth), Positive(measured?.PixelHeight));
    }

    private static double? Positive(double? value) => value is > 0 ? value : null;
    private static int? Positive(int? value) => value is > 0 ? value : null;

    public ExtentMetadata? GetExtentMetadata()
    {
        var items = Metadata.OfType<ExtentMetadata>().ToList();
        if (items.Count == 0) return null;

        var durations = items.Where(e => e.Duration.HasValue).Select(e => e.Duration!.Value).Distinct().ToList();
        var widths    = items.Where(e => e.PixelWidth.HasValue).Select(e => e.PixelWidth!.Value).Distinct().ToList();
        var heights   = items.Where(e => e.PixelHeight.HasValue).Select(e => e.PixelHeight!.Value).Distinct().ToList();

        if (durations.Count > 1) throw new MetadataException($"Duration values for {LocalPath} are not all the same");
        if (widths.Count > 1)    throw new MetadataException($"PixelWidth values for {LocalPath} are not all the same");
        if (heights.Count > 1)   throw new MetadataException($"PixelHeight values for {LocalPath} are not all the same");

        return new ExtentMetadata
        {
            Source      = string.Join(',', items.Select(e => e.Source).Where(s => s != null).Distinct()),
            Duration    = durations.Count > 0 ? durations[0] : null,
            PixelWidth  = widths.Count > 0    ? widths[0]    : null,
            PixelHeight = heights.Count > 0   ? heights[0]   : null,
        };
    }

}


