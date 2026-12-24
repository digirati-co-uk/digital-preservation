using System.Text;
using DigitalPreservation.Common.Model.ToolOutput.Siegfried;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;
using Microsoft.Extensions.Logging;
using Storage.Repository.Common;
using System.Text.RegularExpressions;
using File = DigitalPreservation.Common.Model.ToolOutput.Siegfried.File;
using StringUtils = DigitalPreservation.Utils.StringUtils;

namespace DigitalPreservation.Workspace;

public class MetadataReader : IMetadataReader
{
    private readonly IStorage storage;
    private readonly Uri rootUri;
    private Uri workingRootUri;

    private Dictionary<string, string>? bagItSha256Values;
    private SiegfriedOutput? siegfriedSiegfriedOutput;
    private SiegfriedOutput? brunnhildeSiegfriedOutput;
    private List<VirusModel> infectedFiles = [];
    // Whether ClamAV's log shows a scan that actually ran (issue #507). Until it does, no file gets a
    // virus check: a file absent from the list of hits is clean only if something looked.
    private bool clamScanRan;
    // Paths ClamAV reported it couldn't scan ("<path>: <reason> ERROR"): the files at or under them
    // are recorded as not scanned, never as clean or infected.
    private readonly List<ClamError> clamErrors = [];
    private readonly ILogger? logger;
    private List<ExifModel> exifMetadataList = [];
    
    private readonly Dictionary<string, List<Metadata>> metadataByFiles =  new();

    public static async Task<MetadataReader> Create(IStorage storage, Uri rootUri, ILogger? logger = null)
    {
        var reader = new MetadataReader(storage, rootUri, logger);
        await reader.FindMetadata();
        return reader;
    }

    private MetadataReader(IStorage storage, Uri rootUri, ILogger? logger)
    {
        this.storage = storage;
        this.rootUri = rootUri;
        this.logger = logger;
        workingRootUri = rootUri;
    }

    /// <summary>
    /// Nothing in S3 predates S3. A last-modified time below this did not come from a stored object,
    /// so it is an absent value wearing a date.
    /// </summary>
    private static readonly DateTime EarliestPlausibleScanTime = new(2006, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// A scan time we are willing to write, or <c>default</c> when we do not have one.
    /// </summary>
    /// <remarks>
    /// The tempting fallback - the time we happened to read the output - is worse than no value at
    /// all. It changes on every read, so a redelivered job would mint a fresh eventDateTime each
    /// time and <c>MetadataManager.AlreadyRecorded</c> would never match, silently restoring the
    /// duplicate events this exists to prevent (issue #221), with nothing failing to say so.
    /// Returning <c>default</c> routes that case to the writer's explicit "no scan time" branch,
    /// which prefers a duplicated event to an unrecorded scan - the same outcome, but as a decision
    /// taken in the open rather than one arrived at by accident.
    /// <para>
    /// Tested by plausibility rather than <c>!= default</c> because <see cref="IStorage.GetStream"/>
    /// normalises with <c>ToUniversalTime()</c>, and on a host west of UTC that shifts an unset
    /// <see cref="DateTime"/> to 0001-01-01T05:00 - meaningless as a date, but no longer equal to
    /// <c>default</c>.
    /// </para>
    /// </remarks>
    private static DateTime ScanTimeFrom(DateTime lastModified)
        => lastModified > EarliestPlausibleScanTime ? lastModified : default;

    private async Task FindMetadata()
    {
        var timestamp = DateTime.UtcNow;
        var bagitTimestamp = DateTime.UtcNow;
        bool isBagItLayout = false;
        // use storage to read and parse all sources of metadata
        var bagitSha256ManifestResult = await storage.GetStream(rootUri.AppendEscapedSlug("manifest-sha256.txt"));
        if (bagitSha256ManifestResult is { Success: true, Value.ResponseStream: not null })
        {
            isBagItLayout = true;
            await ReadBagItSha256(bagitSha256ManifestResult.Value.ResponseStream);
            bagitTimestamp = bagitSha256ManifestResult.Value.LastModified;
            // Look for other bagit manifests? (non sha-256)
        }
        // It still might be a bagit layout but without any root bagit files yet
        var bagItRoot = FolderNames.GetFilesLocation(rootUri, isBagItLayout: true);
        if (!isBagItLayout)
        {
            isBagItLayout = await storage.Exists(bagItRoot);
        }
        workingRootUri = isBagItLayout ? bagItRoot : rootUri;
        
        var siegfriedUri = await FindSiegfriedOutput();
        if (siegfriedUri is not null)
        {
            siegfriedSiegfriedOutput = await ParseSiegfriedOutput(siegfriedUri);
        }

        // take care - in S3 brunnhildeRoot does not exist!
        // need to probe for an actual file, not a directory
        var brunnhildeRoot = workingRootUri.AppendEscapedSlug("metadata").AppendEscapedSlug("brunnhilde");
        var brunnhildeProbe = brunnhildeRoot.AppendEscapedSlug("report.html"); // could use a different probe perhaps
        var brunnhildeAVResult = await storage.GetStream(brunnhildeRoot.AppendEscapedSlug("logs").AppendEscapedSlug("viruscheck-log.txt"));

        if (await storage.Exists(brunnhildeProbe))
        {
            brunnhildeSiegfriedOutput = await ParseSiegfriedOutput(brunnhildeRoot.AppendEscapedSlug("siegfried.csv"));
            if (brunnhildeAVResult is { Success: true, Value.ResponseStream: not null })
            {
                infectedFiles = await ReadInfectedFilePaths(brunnhildeAVResult.Value.ResponseStream);
            }
            var brunnhildeHtmlResult = await storage.GetStream(brunnhildeRoot.AppendEscapedSlug("report.html"));
            if (brunnhildeHtmlResult is { Success: true, Value.ResponseStream: not null })
            {
                var brunnhildeHtml = await GetTextFromStream(brunnhildeHtmlResult.Value.ResponseStream);
                GetMetadataList("metadata/brunnhilde/report.html").Add(
                    new ToolOutput
                    {
                        Source = "Brunnhilde",
                        Timestamp = timestamp,
                        Content = brunnhildeHtml,
                        ContentType = "text/html"
                    });
            }
        }

        // when parsing files with paths, find the common origin and look for objects/ and metadata/
        string? bagItCommonParent;
        if (bagItSha256Values is { Count: > 0 })
        {
            // Bagit paths are made AFTER bagging, example:
            // data/objects/nyc/DSCF0969.JPG
            bagItCommonParent = StringUtils.GetCommonParent(bagItSha256Values.Keys);
            // => data/objects
            bagItCommonParent = AllowForObjectsAndMetadata(bagItCommonParent);
            // => data
            foreach (var kvp in bagItSha256Values)
            {
                var localPath = kvp.Key.RemoveStart(bagItCommonParent).RemoveStart("/");
                var metadataList = GetMetadataList(localPath!);
                metadataList.Add(new DigestMetadata
                {
                    Source = "BagIt",
                    Digest = kvp.Value.ToLowerInvariant(),
                    Timestamp = bagitTimestamp
                });
            }
        }
        string? siegfriedSiegfriedCommonParent;
        if (siegfriedSiegfriedOutput is { Files.Count: > 0 })
        {
            // Siegfried paths will probably have the item folder at their root, example:
            // bc-example-1/objects/nyc/DSCF0969.JPG
            siegfriedSiegfriedCommonParent = StringUtils.GetCommonParent(siegfriedSiegfriedOutput.Files.Select(f => f.Filename!));
            // => bc-example-1/objects
            siegfriedSiegfriedCommonParent = AllowForObjectsAndMetadata(siegfriedSiegfriedCommonParent);
            // => bc-example-1
            AddFileFormatMetadata(siegfriedSiegfriedOutput, siegfriedSiegfriedCommonParent, "Siegfried", timestamp);
        }
        var brunnhildeSiegfriedCommonParent = string.Empty;
        if (brunnhildeSiegfriedOutput is { Files.Count: > 0 })
        {
            // Siegfried via Brunnhilde might be a full path, example:
            // /home/tomcrane/__packing_area/bc-example-1/objects/nyc/DSCF0969.JPG
            brunnhildeSiegfriedCommonParent = StringUtils.GetCommonParent(brunnhildeSiegfriedOutput.Files.Select(f => f.Filename!));
            // => /home/tomcrane/__packing_area/bc-example-1/objects
            brunnhildeSiegfriedCommonParent = AllowForObjectsAndMetadata(brunnhildeSiegfriedCommonParent);
            // => /home/tomcrane/__packing_area/bc-example-1
            // => bc-example-1
            AddFileFormatMetadata(brunnhildeSiegfriedOutput, brunnhildeSiegfriedCommonParent, "Brunnhilde", timestamp);
        }

        var virusDefinitionRoot = workingRootUri.AppendEscapedSlug("metadata").AppendEscapedSlug("virus-definition").AppendEscapedSlug("virus-definition.txt");

        var virusDefinition = string.Empty;
        var virusDefinitionFileExists = await storage.Exists(virusDefinitionRoot);
        if (virusDefinitionFileExists && brunnhildeAVResult is { Success: true, Value.ResponseStream: not null })
        {
            var virusDefinitionResult = await storage.GetStream(virusDefinitionRoot);
            if (virusDefinitionResult is { Success: true, Value.ResponseStream: not null })
            {
                virusDefinition = await GetTextFromStream(virusDefinitionResult.Value.ResponseStream);
            }
        }

        if (!virusDefinitionFileExists || string.IsNullOrEmpty(virusDefinition))
        {
            var brunnhildeVirusLogResult = await storage.GetStream(brunnhildeRoot.AppendEscapedSlug("logs").AppendEscapedSlug("viruscheck-log.txt"));

            if (brunnhildeVirusLogResult is { Success: true, Value.ResponseStream: not null })
            {
                virusDefinition = await GetVirusDefinitionFromBrunnhilde(brunnhildeVirusLogResult.Value.ResponseStream);
            }
        }

        var brunnhildeCommonPrefix = StringUtils.GetCommonParent(infectedFiles.Select(s => s.Filepath));
        brunnhildeCommonPrefix = AllowForObjectsAndMetadata(brunnhildeCommonPrefix);

        var brunnhildeFiles = brunnhildeSiegfriedOutput is { Files.Count: > 0 } ? brunnhildeSiegfriedOutput.Files : [];

        // When the scan actually ran, not when we happened to read its output. A virus scan becomes a
        // PREMIS event, and an event's date is the date of the event - so it has to survive being read
        // again later, or a redelivered pipeline job produces two events that look like two scans
        // (issue #221). The ClamAV log is written by the scan itself, so its last-modified time is the
        // closest thing to a scan time we have without changing Brunnhilde's output.
        var virusScanTimestamp = ScanTimeFrom(brunnhildeAVResult.Success
            ? brunnhildeAVResult.Value.LastModified
            : default);

        // Only when the log shows ClamAV actually scanned (issue #507): every file not among its hits
        // is recorded as clean, so a log with no scan in it - ClamAV missing, or with no signatures to
        // scan with - would otherwise pass everything.
        if (brunnhildeAVResult.Success && clamScanRan)
            AddVirusScanMetadata(brunnhildeFiles, brunnhildeCommonPrefix, brunnhildeSiegfriedCommonParent, "ClamAv", virusScanTimestamp, virusDefinition);
        else if (brunnhildeAVResult.Success)
            logger?.LogWarning("ClamAV's log in {Root} shows no completed scan, so no file gets a virus check from it", rootUri);

        exifMetadataList = await GetExifOutputForAllFiles();

        if (!exifMetadataList.Any())
        {
            AddMetadataToolOutput(timestamp);
            return;
        }

        brunnhildeCommonPrefix = StringUtils.GetCommonParent(exifMetadataList.Select(s => s.Filepath));
        brunnhildeCommonPrefix = AllowForObjectsAndMetadata(brunnhildeCommonPrefix);
        AddExifMetadata(brunnhildeCommonPrefix, "ExifTool", timestamp);

        AddMetadataToolOutput(timestamp);
    }

    private void AddFileFormatMetadata(SiegfriedOutput siegfriedOutput, string commonParent, string source, DateTime timestamp)
    {
        foreach (var file in siegfriedOutput.Files)
        {
            if (file.Matches.Count != 1)
            {
                continue;
            }
            var localPath = file.Filename.RemoveStart(commonParent).RemoveStart("/");
            var metadataList = GetMetadataList(localPath!);
            metadataList.Add(new FileFormatMetadata
            {
                Source = source,
                Digest = file.Sha256?.ToLowerInvariant(),
                Size = file.Filesize,
                PronomKey = file.Matches[0].Id,
                FormatName = file.Matches[0].Format,
                ContentType = file.Matches[0].Mime,
                Timestamp = timestamp
            });
        }
    }

    /// <summary>
    /// The signature name ClamAV reports for a file it skipped for exceeding a configured size
    /// limit (MaxFileSize/MaxScanSize/MaxRecursion/...) with AlertExceedsMax enabled, rather than
    /// a genuine detection - see issue #371. Checked as a prefix because the suffix varies by which
    /// limit was hit (MaxFileSize, MaxScanSize, MaxFiles, ...).
    /// </summary>
    private const string LimitsExceededPrefix = "Heuristics.Limits.Exceeded.";

    private void AddVirusScanMetadata(List<File> objectsFiles, string infectedFilesCommonParent, string siegfriedFilesCommonParent, string source,
        DateTime timestamp, string virusDefinition)
    {
        var scannedPaths = objectsFiles.Select(file => file.Filename).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var infectedLocalPaths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in infectedFiles)
        {
            var localPath = LocalPathOfDetection(file.Filepath, scannedPaths, infectedFilesCommonParent, siegfriedFilesCommonParent);
            infectedLocalPaths.Add(localPath);

            // A size-limit skip is reported as a "hit" the same as a real detection (clamdscan has
            // no separate outcome for it), so without this check it would be recorded as infected -
            // a false positive as wrong in its own way as the false-clean this issue is about.
            // TrimStart here, not on the stored value: clamdscan's "<path>: <signature> FOUND"
            // format always leaves a leading space after the colon, and VirusFound keeps it
            // verbatim (see ReadInfectedFilePaths) for the real-detection case.
            var exceedsLimit = file.VirusFound.TrimStart().StartsWith(LimitsExceededPrefix, StringComparison.Ordinal);

            var metadataList = GetMetadataList(localPath);
            metadataList.Add(new VirusScanMetadata
            {
                Source = source,
                HasVirus = !exceedsLimit,
                NotScanned = exceedsLimit,
                VirusFound = file.VirusFound,
                Timestamp = timestamp,
                VirusDefinition = virusDefinition
            });
        }

        var errors = clamErrors.Select(e => WithScannedPath(e, scannedPaths)).ToList();
        foreach (var filename in objectsFiles.Select(file => file.Filename))
        {
            var localPath = filename.RemoveStart(siegfriedFilesCommonParent).RemoveStart("/"); // check this!

            // The whole path, not part of it: an infected a.exe says nothing about a.exe.bak (issue #556).
            if (localPath != null && infectedLocalPaths.Contains(localPath))
                continue;

            // A file ClamAV couldn't reach - itself, or a folder it is in - was not scanned: neither
            // clean nor infected (issue #507). Matched on the absolute paths both tools report.
            var error = errors.FirstOrDefault(e => filename != null && IsAtOrUnder(filename, e.Path));

            var metadataList = GetMetadataList(localPath!);
            metadataList.Add(new VirusScanMetadata
            {
                Source = source,
                HasVirus = false,
                NotScanned = error != null,
                VirusFound = error?.Message ?? string.Empty,
                Timestamp = timestamp,
                VirusDefinition = virusDefinition
            });
        }
    }

    /// <summary>
    /// The path, within the deposit, of a file ClamAV reported. It has to be the path the same file has
    /// in Siegfried's output: the files not reported are recorded as clean, so a detection put on any
    /// other path would leave the infected file recorded as clean (issue #556).
    /// </summary>
    private string LocalPathOfDetection(string path, HashSet<string> scannedPaths, string infectedFilesCommonParent,
        string siegfriedFilesCommonParent)
    {
        if (scannedPaths.Contains(path))
        {
            return path.RemoveStart(siegfriedFilesCommonParent).RemoveStart("/")!;
        }

        // The two tools can have been run from different places. Then the file is the one whose path
        // within the deposit ends the path ClamAV gives; the longest, where more than one does.
        var sameEnding = scannedPaths
            .Select(scanned => scanned.RemoveStart(siegfriedFilesCommonParent).RemoveStart("/")!)
            .Where(local => path == local || path.EndsWith("/" + local, StringComparison.Ordinal))
            .MaxBy(local => local.Length);
        if (sameEnding != null)
        {
            return sameEnding;
        }

        if (scannedPaths.Count > 0)
        {
            logger?.LogWarning("ClamAV reported {Path} in {Root}, which matches none of the files Siegfried identified",
                path, rootUri);
        }
        return path.RemoveStart(infectedFilesCommonParent).RemoveStart("/")!;
    }

    /// <summary>
    /// An error whose path is that of a file, or a folder of files, that was there to scan. Both a file
    /// name and ClamAV's reason can contain ": ", so the line alone doesn't say where the path ends
    /// (issue #556). The longest path that fits is used; the error is unchanged if none does.
    /// </summary>
    private static ClamError WithScannedPath(ClamError error, HashSet<string> scannedPaths)
    {
        var line = $"{error.Path}:{error.Message}";
        for (var colon = line.LastIndexOf(": ", StringComparison.Ordinal);
             colon > error.Path.Length;
             colon = line.LastIndexOf(": ", colon - 1, StringComparison.Ordinal))
        {
            var path = line[..colon];
            if (scannedPaths.Any(scanned => IsAtOrUnder(scanned, path)))
            {
                return new ClamError(path, line[(colon + 1)..]);
            }
        }
        return error;
    }

    private void AddExifMetadata(string exifFilesCommonParent, string source, DateTime timestamp)
    {
        foreach (var exifMetadata in exifMetadataList)
        {
            var localPath = exifMetadata.Filepath.RemoveStart(exifFilesCommonParent).RemoveStart("/"); // check this!

            var metadataList = GetMetadataList(localPath!);
            metadataList.Add(new ExifMetadata
            {
                Source = source,
                Timestamp = timestamp,
                Tags = exifMetadata.ExifMetadata
            });

        }
    }

    private List<Metadata> GetMetadataList(string localPath)
    {
        if (metadataByFiles.TryGetValue(localPath, out var metadataList))
        {
            return metadataList;
        }
        metadataList = [];
        metadataByFiles[localPath] = metadataList;

        return metadataList;
    }

    private string AllowForObjectsAndMetadata(string naiveCommonParent)
    {
        // What do we do about things like
        //   /some/path/objects/blah/objects/foo
        //   /some/path/objects/blah/objects/bar
        // ... where we really want /some/path even though /some/path/objects/blah is the dumb answer
        // and also theoretical
        //   objects/foo
        //   objects/bar
        // and the combination
        //   objects/blah/objects/foo
        //   objects/blah/objects/bar
        // and things like
        //   objects/images/1
        //   objects/images/2
        var startsSlash = naiveCommonParent.StartsWith('/');
        var forcedRoot = startsSlash ? naiveCommonParent : $"/{naiveCommonParent}";
        if (ExtractObjectsIndex("objects", out var adjustedForObjects))
        {
            return adjustedForObjects;
        }
        if (ExtractObjectsIndex("metadata", out var adjustedForMetadata))
        {
            // It would be unusual for a deposit to have metadata but not objects. But just in case
            return adjustedForMetadata;
        }

        return naiveCommonParent;
        
        bool ExtractObjectsIndex(string testDir, out string s)
        {
            var index = forcedRoot.IndexOf($"/{testDir}/", StringComparison.InvariantCulture);
            if (index == -1 && forcedRoot.EndsWith($"/{testDir}"))
            {
                index = forcedRoot.Length - (testDir.Length + 1);
            }

            if (index != -1)
            {
                var actualIndex = startsSlash ? index : index - 1;
                s = naiveCommonParent[..actualIndex];
                return true;
            }
            s = string.Empty;
            return false;
        }
    }

    private async Task<List<VirusModel>> ReadInfectedFilePaths(Stream stream)
    {
        var result = await GetClamScanOutput(stream);
        clamScanRan = ScanRan(result);
        clamErrors.AddRange(result.Hits.Select(PathError).OfType<ClamError>());
        var model = new List<VirusModel>();

        // Only a detection is a hit (issue #507): ClamAV also writes "<path>: <reason> ERROR" for
        // what it couldn't scan, and warnings, which are not infections.
        foreach (var fileVirus in result.Hits.Where(line => line.TrimEnd().EndsWith(" FOUND", StringComparison.Ordinal)))
        {
            // The last ": ", because a file or folder name can contain a colon and a signature name
            // can't contain a space (issue #556).
            var colon = fileVirus.LastIndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0)
            {
                continue;
            }
            model.Add(new VirusModel
            {
                Filepath = fileVirus[..colon],
                // NOT trimmed: this is the stored value, and it already carries a leading space
                // today for a genuine detection (clamdscan's "<path>: <signature> FOUND" format) -
                // the e2e suite asserts that exact string, and CombinedFile compares it against
                // what's already in METS for files pipelined before this change. Trim only where
                // it's being checked (AddVirusScanMetadata), not where it's stored.
                VirusFound = fileVirus[(colon + 1)..]
            });
        }
        return model;
    }

    private static async Task<ClamScanResult> GetClamScanOutput(Stream stream)
    {
        var txt = await GetTextFromStream(stream);
        var result = ConvertClamResultStringToJson(txt);
        return result;
    }

    /// <summary>
    /// Whether a ClamAV log (Brunnhilde's viruscheck-log.txt) shows a scan that actually ran: it has
    /// a scan summary with an <c>Infected files</c> count, which clamscan and clamdscan both write
    /// after scanning, and does not say it scanned with no signatures (<c>Known viruses: 0</c>).
    /// A log with no summary is what Brunnhilde leaves when ClamAV is missing or fails to start
    /// (issue #507).
    /// </summary>
    public static bool ScanRan(string clamLog) => ScanRan(ConvertClamResultStringToJson(clamLog));

    private static bool ScanRan(ClamScanResult result)
    {
        string? Value(string name) => result.Summary
            .Select(line => line.Split(':', 2))
            .Where(parts => parts.Length == 2 && parts[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(parts => parts[1].Trim())
            .FirstOrDefault();

        if (Value("Infected files") is null)
        {
            return false;
        }
        var knownViruses = Value("Known viruses");
        if (knownViruses is not null && !(long.TryParse(knownViruses, out var count) && count > 0))
        {
            return false;
        }
        // clamdscan writes a summary with "Infected files: 0" even when it never reached clamd - clamd
        // down, or its socket left behind by a crash; the only sign is "Total errors". Errors that name
        // a path only make those paths unscanned; any error that names none means nothing was scanned.
        var pathErrors = result.Hits.Count(line => PathError(line) != null);
        var unattributedErrors = result.Hits.Count(line =>
            PathError(line) == null && line.Contains("ERROR", StringComparison.Ordinal));
        var totalErrors = long.TryParse(Value("Total errors"), out var total) ? total : 0;
        return unattributedErrors == 0 && totalErrors <= pathErrors;
    }

    /// <summary>
    /// What a ClamAV log says it couldn't scan: each "&lt;path&gt;: &lt;reason&gt; ERROR" line, as the
    /// pipeline reports it (issue #507). Empty for a log with none.
    /// </summary>
    public static IReadOnlyList<ClamError> ScanErrors(string clamLog) =>
        ConvertClamResultStringToJson(clamLog).Hits.Select(PathError).OfType<ClamError>().ToList();

    private static ClamError? PathError(string line)
    {
        var text = line.TrimEnd();
        if (!text.EndsWith(" ERROR", StringComparison.Ordinal))
        {
            return null;
        }
        var colon = text.IndexOf(": ", StringComparison.Ordinal);
        if (colon <= 0)
        {
            return null;
        }
        var path = text[..colon];
        // An absolute path, as ClamAV reports one: "/..." or "C:\...". "ERROR: Could not connect to
        // clamd ..." and the like name no path.
        var isPath = path.StartsWith('/') || (path.Length > 2 && char.IsLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');
        return isPath ? new ClamError(path.TrimEnd('/', '\\'), text[(colon + 1)..]) : null;
    }

    private static bool IsAtOrUnder(string filename, string path) =>
        filename == path
        || filename.StartsWith(path + "/", StringComparison.Ordinal)
        || filename.StartsWith(path + "\\", StringComparison.Ordinal);

    public static ClamScanResult ConvertClamResultStringToJson(string clamResultStr)
    {
        // Split the string by newlines and filter out any empty entries
        var clamResultList = clamResultStr.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToList();

        // Find the index of the scan summary marker
        var resultsMarker = clamResultList.IndexOf("----------- SCAN SUMMARY -----------");

        if (resultsMarker == -1)
        {
            // Return an empty result if the marker is not found
            return new ClamScanResult { Hits = [], Summary = [] };
        }

        // Get the hits (lines before the marker)
        var hitList = clamResultList.Take(resultsMarker).ToList();

        // Get the summary (lines after the marker)
        var summaryList = clamResultList.Skip(resultsMarker + 1).ToList();

        return new ClamScanResult { Hits = hitList, Summary = summaryList };
    }

    private async Task<SiegfriedOutput?> ParseSiegfriedOutput(Uri siegfriedUri)
    {
        var streamResult = await storage.GetStream(siegfriedUri);
        if (streamResult is not { Success: true, Value.ResponseStream: not null })
        {
            return null;
        }
        var txt = await GetTextFromStream(streamResult.Value.ResponseStream);

        // first assume that the extension corresponds to the data - it might not!
        // (if siegfried used without format and > output.xxx being consistent)
        if (siegfriedUri.ToString().ToLowerInvariant().EndsWith("csv"))
        {
            try
            {
                var output = SiegfriedOutput.FromCsvString(txt);
                if (output.Files.Any())
                {
                    return output;
                }
            }
            catch
            {
                // ignored
            }
        }
        
        // Now try the YAML variant
        try
        {
            var output = SiegfriedOutput.FromYamlString(txt);
            if (output.Files.Any())
            {
                return output;
            }
        }
        catch
        {
            // ignored
        }

        return null;
    }

    private async Task<Uri?> FindSiegfriedOutput()
    {
        // Allow as much leeway as possible without going over the top
        // find {}/metadata/siegfried/siegfried.yml
        // find {}/metadata/siegfried/siegfried.yaml
        // find {}/metadata/siegfried/siegfried.csv
        var listing = await storage.GetListing(workingRootUri, "/metadata/siegfried/");
        var candidateStrings = listing
            .Select(u => u.ToString().ToLowerInvariant())
            .Where(s => s.EndsWith(".yaml") || s.EndsWith(".yml") || s.EndsWith(".csv"))
            .ToList();
        if (candidateStrings.Count == 0)
        {
            return null;
        }

        if (candidateStrings.Count > 1)
        {
            candidateStrings.RemoveAll(s => !s.Split('/')[^1].StartsWith("siegfried."));
        }
        
        // ideally, this is one of the three above:
        return new Uri(candidateStrings[0]);
        
    }

    private async Task ReadBagItSha256(Stream stream)
    {
        bagItSha256Values = await BagItManifest.ParseAsync(stream);
    }

    private static async Task<string> GetTextFromStream(Stream stream)
    {
        using var reader = new StreamReader(stream);
        var txt = await reader.ReadToEndAsync();
        return txt;
    }

    public void Decorate(WorkingBase workingBase)
    {
        // look up in the built sources any metadata you have for this file or folder
        var adjustedContentLocalPath = FolderNames.RemovePathPrefix(workingBase.LocalPath);
        if (adjustedContentLocalPath.IsNullOrWhiteSpace())
        {
            return;
        }
        if (metadataByFiles.TryGetValue(adjustedContentLocalPath, out var metadataList))
        {
            workingBase.Metadata = metadataList;
        }
    }

    private static async Task<string> GetVirusDefinitionFromBrunnhilde(Stream stream)
    {
        var result = await GetClamScanOutput(stream);
        var knownViruses = string.Empty;
        var engineVersion = string.Empty;

        foreach (var summaryInfo in result.Summary)
        {
            var summaryStringSplit = summaryInfo.Split(':');

            if (summaryStringSplit[0].ToLower() == "known viruses")
                knownViruses = summaryStringSplit[1];
            if (summaryStringSplit[0].ToLower() == "engine version")
                engineVersion = summaryStringSplit[1];
        }

        // Unchanged in form (spacing included): METS written from it is compared with it again. A log
        // without these values has no scan in it, so nothing is recorded with this (issue #507).
        return $"ClamAV {engineVersion} Known viruses {knownViruses} ";
    }

    private async Task<List<ExifModel>> GetExifOutputForAllFiles()
    {
        var metadataRoot = workingRootUri.AppendEscapedSlug("metadata");
        var exifResult = await storage.GetStream(metadataRoot.AppendEscapedSlug("exif").AppendEscapedSlug("exif_output.txt"));

        if (exifResult.Value.ResponseStream == null) return [];
        var txt = await GetTextFromStream(exifResult.Value.ResponseStream);
        return ParseExifToolOutput(txt);

    }

    public static List<ExifModel> ParseExifToolOutput(string exifResultStr)
    {
        try
        {
            var exifResultList = exifResultStr.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries).ToList();
            var result = new List<ExifModel>();

            var exifModel = new ExifModel { Filepath = string.Empty, ExifMetadata = [] };
            var i = 0;
            var exifMetadataForFile = new List<ExifTag>();

            var sbRawOutput = new StringBuilder();

            foreach (var str in exifResultList)
            {
                if (!IsFileBoundaryLine(str))
                {
                    AppendExifFieldLine(str, sbRawOutput, exifMetadataForFile);
                    continue;
                }

                if (i > 0)
                {
                    FinalizeCurrentFile(exifModel, exifMetadataForFile, sbRawOutput, result);
                    if (str.Contains("directories scanned")) break;
                }

                exifModel = new ExifModel { Filepath = str.Replace("========", string.Empty).Trim() };
                i++;
            }

            return result;
        }
        catch (Exception)
        {
            return [];
        }
    }

    // ExifTool always emits the file-boundary marker as the first characters of the
    // line ("======== <path>") - matching with StartsWith (rather than Contains)
    // avoids treating an embedded metadata value that merely contains "========"
    // (e.g. inside a raw ICC profile dump) as a spurious new-file boundary, which
    // would otherwise split or merge real files' fields into the wrong file's block.
    private static bool IsFileBoundaryLine(string str) =>
        str.StartsWith("========", StringComparison.Ordinal) || str.Contains("directories scanned");

    private static void FinalizeCurrentFile(ExifModel exifModel, List<ExifTag> exifMetadataForFile,
        StringBuilder sbRawOutput, List<ExifModel> result)
    {
        exifModel.ExifMetadata = new List<ExifTag>(exifMetadataForFile)
        {
            new() { TagName = "RawOutput", TagValue = sbRawOutput.ToString() }
        };

        exifMetadataForFile.Clear();
        sbRawOutput.Clear();
        result.Add(exifModel);
    }

    private static void AppendExifFieldLine(string str, StringBuilder sbRawOutput, List<ExifTag> exifMetadataForFile)
    {
        sbRawOutput.Append(str);
        sbRawOutput.Append("\\n");

        // Not every line is a "Field : Value" pair - stray warnings or crashed-tool
        // text can end up mixed into the combined stdout for the whole batch. Skip
        // anything without a colon rather than throwing: one malformed line used to
        // abort parsing for every file in the deposit via the catch-all below.
        var metadataPair = str.Split(":", 2);
        if (metadataPair.Length < 2) return;

        var rgx = new Regex("[^a-zA-Z0-9]");
        var key = rgx.Replace(metadataPair[0].Trim(), "");

        exifMetadataForFile.Add(new ExifTag
        {
            TagName = key,
            TagValue = metadataPair[1].Trim()
        });
    }

    public static void SetMetadataHtml(List<Metadata>? metadataList, ExifModel? exifMetadata, DateTime timestamp)
    {
        if (metadataList == null) return;
        var brunnhildeMetadata = metadataList.FirstOrDefault(x => x.Source.ToLower() == "brunnhilde");
        var clamMetadata = metadataList.FirstOrDefault(x => x.Source.ToLower() == "clamav");

        IDictionary<string, string>? brunnhildeMetadataDictionary = null;
        IDictionary<string, string>? clamMetadataDictionary = null;

        if (brunnhildeMetadata is not null)
            brunnhildeMetadataDictionary = CollectionUtils.GetValues(brunnhildeMetadata);


        if (clamMetadata is not null)
            clamMetadataDictionary = CollectionUtils.GetValues(clamMetadata);

        IEnumerable<string>? brunnhildeStrings;
        var brunnhildeHtml = string.Empty;
        IEnumerable<string>? clamStrings;
        var clamHtml = string.Empty;

        brunnhildeStrings = brunnhildeMetadataDictionary?.Select(x => $"{x.Key}: {x.Value}");
        if (brunnhildeStrings is not null) 
            brunnhildeHtml = string.Join("<br>", brunnhildeStrings);

        clamStrings = clamMetadataDictionary?.Select(x => $"{x.Key}: {x.Value}");
        if (clamStrings is not null) 
            clamHtml = string.Join("<br>", clamStrings);

        var rawOutput = exifMetadata?.ExifMetadata.FirstOrDefault(x => x.TagName?.ToLower() == "rawoutput")?.TagValue;
        var replaceNewLineRawOutput = rawOutput?.Replace("\\n", "<br>");

        var htmlBody = new StringBuilder();

        if (!string.IsNullOrEmpty(brunnhildeHtml))
            htmlBody.Append($@"<h1>File format</h1>
                           <pre>{brunnhildeHtml}</pre>");

        if (!string.IsNullOrEmpty(clamHtml))
            htmlBody.Append($@"<h1>Viruses</h1>
                           <pre>{clamHtml}</pre>");

        if (!string.IsNullOrEmpty(replaceNewLineRawOutput))
            htmlBody.Append($@"<h1>Exif</h1>
                           <pre>{replaceNewLineRawOutput}</pre>");

        metadataList.Add(new ToolOutput
        {
            Source = "Exif",
            Timestamp = timestamp,
            Content = $@"<html>
                            {GetStyle()}
                            <body>
                                {htmlBody}
                            </body>
                        </html>",
            ContentType = "text/html"
        });

        htmlBody.Clear();
    }

    private static string GetStyle()
    {
        return @"
            <head>
            <title>Metadata report</title>
            <meta charset=""utf-8"">
            <style type=""text/css"">
            body {
              font-family: Arial, Helvetica, sans-serif;
              margin: 20px 20px 20px 20px;
              padding: 10px;
              width: 95%;
            }

            header {
              position: fixed;
              top: 0;
              width: 95%;
              padding-bottom: 10px;
              border-bottom: 2px solid #000;
              background: white;
              z-index: 1001;
            }

            h1 {
              margin-bottom: 10px;
            }

            nav a {
              padding-right: 10px;
            }

            nav a:not(:first-child) {
              padding-left: 10px;
            }

            nav a:not(:last-child) {
              border-right: 1px solid #ddd;
            }

            div {
              padding-bottom: 10px;
            }

            table {
              border-collapse: collapse;
            }

            td {
              border-bottom: 1px solid #ddd;
              padding: 10px 20px 6px 20px;
            }

            td:not(:last-child) {
              border-right: 1px solid #ddd;
            }

            th {
              border-bottom: 2px solid #ddd;
              padding: 10px 20px 6px 20px;
              background-color: #f5f5f5;
            }

            th:not(:last-child) {
              border-right: 1px solid #ddd;
            }

            tr:hover {
              background-color: #f5f5f5;
            }

            a {
              color: #007BFF;
              text-decoration: none;
            }

            a.anchor {
              display: block;
              position: relative;
              top: -120px;
              visibility: hidden;
            }

            hr {
              width: 25%;
              color: #ddd;
              text-align: left;
              margin-left: 0;
            }

            .hidden {
              display: none;
            }
            </style>
            </head>";
    }

    private void AddMetadataToolOutput(DateTime timestamp)
    {
        string brunnhildeSiegfriedCommonParent;
        if (brunnhildeSiegfriedOutput is { Files.Count: > 0 })
        {
            brunnhildeSiegfriedCommonParent = StringUtils.GetCommonParent(brunnhildeSiegfriedOutput.Files.Select(f => f.Filename!));
            brunnhildeSiegfriedCommonParent = AllowForObjectsAndMetadata(brunnhildeSiegfriedCommonParent);
            foreach (var file in brunnhildeSiegfriedOutput.Files)
            {
                var localPath = file.Filename.RemoveStart(brunnhildeSiegfriedCommonParent).RemoveStart("/");
                var metadataList = GetMetadataList(localPath!);
                var exifMetadata = !string.IsNullOrEmpty(localPath) ?  exifMetadataList.FirstOrDefault(x => x.Filepath.Contains(localPath)) : null;

                SetMetadataHtml(metadataList, exifMetadata, timestamp);
            }
        }
    }
}

// Define a class to represent the JSON output structure
public class ClamScanResult
{
    public required List<string> Hits { get; set; }
    public required List<string> Summary { get; set; }
}

/// <summary>A path ClamAV reported it couldn't scan, and why (issue #507).</summary>
public sealed record ClamError(string Path, string Message);

public class VirusModel
{
    public required string Filepath { get; set; }
    public required string VirusFound { get; set; }
}

public class ExifModel
{
    public required string Filepath { get; set; }
    public List<ExifTag> ExifMetadata { get; set; } = [];
}