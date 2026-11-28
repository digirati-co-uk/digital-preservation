using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;

namespace DigitalPreservation.Common.Model;

public static class ContentTypes
{
    private const string AudioPrefix = "audio/";
    private const string VideoPrefix = "video/";
    private const string ImagePrefix = "image/";

    // AV formats that are registered under application/ (issue #508).
    private static readonly HashSet<string> TimeBasedApplicationTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/ogg", "application/mxf", "application/x-matroska", "application/vnd.rn-realmedia"
    };

    /// <summary>Whether a file of this type has a duration: audio and video (issue #508).</summary>
    public static bool IsTimeBased(string? contentType)
    {
        var type = contentType?.Split(';')[0].Trim();
        return type is not null
               && (type.StartsWith(AudioPrefix, StringComparison.OrdinalIgnoreCase)
                   || type.StartsWith(VideoPrefix, StringComparison.OrdinalIgnoreCase)
                   || TimeBasedApplicationTypes.Contains(type));
    }

    /// <summary>Whether a file of this type has a width and height: images and video (issue #508).</summary>
    public static bool IsSpatial(string? contentType)
    {
        var type = contentType?.Split(';')[0].Trim();
        return type is not null
               && (type.StartsWith(ImagePrefix, StringComparison.OrdinalIgnoreCase)
                   || type.StartsWith(VideoPrefix, StringComparison.OrdinalIgnoreCase)
                   || type.Equals("application/mxf", StringComparison.OrdinalIgnoreCase)
                   || type.Equals("application/x-matroska", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// This is never served over the web, it's an internal marker
    /// </summary>
    public const string NotIdentified = "dlip/not-identified";

    /// <summary>
    /// Different names for the same format, mapped to the one we prefer. Browsers and S3 often give
    /// the unregistered x- form (e.g., audio/x-m4a for an .m4a upload) where Siegfried gives the
    /// registered one (audio/mp4); without this they look like a disagreement nobody can resolve.
    /// </summary>
    private static readonly Dictionary<string, string> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["audio/x-m4a"] = "audio/mp4",
        ["audio/m4a"] = "audio/mp4",
        ["audio/x-wav"] = "audio/wav",
        ["audio/wave"] = "audio/wav",
        ["audio/vnd.wave"] = "audio/wav",
        ["audio/mp3"] = "audio/mpeg",
        ["audio/x-mp3"] = "audio/mpeg",
        ["audio/x-mpeg"] = "audio/mpeg",
        ["image/jpg"] = "image/jpeg",
        ["image/pjpeg"] = "image/jpeg",
        ["application/x-pdf"] = "application/pdf",
        ["application/x-zip-compressed"] = "application/zip"
    };

    /// <summary>
    /// The preferred name for this content type; anything not known to have a synonym comes back unchanged.
    /// </summary>
    public static string? Normalise(string? contentType)
    {
        if (contentType is null)
        {
            return null;
        }
        return Synonyms.GetValueOrDefault(contentType, contentType);
    }

    public static List<string> GetAllContentTypes(WorkingFile? fileInDeposit)
    {
        return fileInDeposit is null ? [] : GetDistinctTypes(fileInDeposit);
    }

    public static string? GetBestContentType(WorkingFile? fileInDeposit)
    {
        if (fileInDeposit is null)
        {
            return null;
        }
        var distinctTypes = GetDistinctTypes(fileInDeposit);
        if (distinctTypes.Count == 1)
        {
            return distinctTypes[0];
        }
        RemoveExtraGenericContentTypes(distinctTypes);
        if (distinctTypes.Count == 1)
        {
            return distinctTypes[0];
        }
        
        // This is our jumping off point for more detailed investigation, using the tool outputs 
        // of EXIF and maybe FFProbe in future to determine what the file is.
        var contentTypeFromAdHocRules = GetContentTypeFromSpecificRules(distinctTypes);
        return contentTypeFromAdHocRules;
    }

    /// <summary>
    /// What to tell a caller about a deposit file whose content types disagree and can't be
    /// settled, or null if there is nothing to say. Such a file goes into the METS with no content
    /// type, and the diff later refuses it (issue #486).
    /// </summary>
    public static string? WarningIfUnsettled(WorkingFile file)
    {
        var contentTypes = GetAllContentTypes(file);
        if (contentTypes.Count < 2 || GetBestContentType(file) is not null)
        {
            return null;
        }
        return $"{file.LocalPath} has more than one content type and none could be chosen: "
               + $"{string.Join(", ", contentTypes)}. It is in the METS without a content type, "
               + "and can't be preserved until they agree.";
    }

    private static string? GetContentTypeFromSpecificRules(List<string> distinctTypes)
    {
        var applicationCount = distinctTypes.Count(ct => ct.StartsWith("application/"));

        if (applicationCount == 1)
        {
            var imageCount = distinctTypes.Count(ct => ct.StartsWith("image/"));
            if (imageCount == 1)
            {
                return distinctTypes.Single(ct => ct.StartsWith("image/"));
            }
            
            var videoCount = distinctTypes.Count(ct => ct.StartsWith("video/"));
            if (videoCount == 1)
            {
                return distinctTypes.Single(ct => ct.StartsWith("video/"));
            }
            
            var audioCount = distinctTypes.Count(ct => ct.StartsWith("audio/"));
            if (audioCount == 1)
            {
                return distinctTypes.Single(ct => ct.StartsWith("audio/"));
            }
            
            if (distinctTypes.Count == 2)
            {
                var textCount = distinctTypes.Count(ct => ct.StartsWith("text/"));
                if (textCount == 1)
                {
                    var textForm = distinctTypes.Single(ct => ct.StartsWith("text/"));
                    if (textForm == "text/rtf")
                    {
                        return "text/rtf";
                    }
                    if (textForm == "text/xml")
                    {
                        return "application/xml";
                    }
                }
            }
        }

        // Do we just keep adding new scenarios here?
        if (applicationCount == 2 && distinctTypes.Contains("application/rtf") && distinctTypes.Contains("application/msword"))
        {
            return "application/rtf";
        }

        // Windows calls a .csv file an Excel document, going by its extension. Siegfried has read
        // the file. Not a synonym: a real .xls is application/vnd.ms-excel from both sources.
        if (distinctTypes.Count == 2 && distinctTypes.Contains("text/csv") && distinctTypes.Contains("application/vnd.ms-excel"))
        {
            return "text/csv";
        }

        return null;
    }

    private static List<string> GetDistinctTypes(WorkingFile fileInDeposit)
    {
        var contentTypesFromFileFormatMetadata = fileInDeposit
            .Metadata
            .OfType<FileFormatMetadata>()
            .Where(m => m.ContentType.HasText())
            .Select(m => Normalise(m.ContentType)!)
            .Distinct()
            .ToList();

        var distinctTypes = contentTypesFromFileFormatMetadata;
        if (fileInDeposit.ContentType.HasText())
        {
            distinctTypes = contentTypesFromFileFormatMetadata
                .Union([Normalise(fileInDeposit.ContentType)!])
                .Distinct()
                .ToList();
        }

        return distinctTypes;
    }

    /// <summary>
    /// Will only remove these generic types if one or more other types are present
    /// </summary>
    /// <param name="distinctTypes"></param>
    public static void RemoveExtraGenericContentTypes(List<string> distinctTypes)
    {
        if (distinctTypes.Count > 1)
        {
            // It might really be application/octet-stream, which is OK if that's the best we can do
            distinctTypes.RemoveAll(ct => ct == "application/octet-stream");
        }

        if (distinctTypes.Count > 1)
        {
            // It might really be binary/octet-stream, which is OK if that's the best we can do
            distinctTypes.RemoveAll(ct => ct == "binary/octet-stream");
        }

        if (distinctTypes.Count > 1)
        {
            distinctTypes.RemoveAll(ct => ct == "application/x-www-form-urlencoded");
        }
    }
}