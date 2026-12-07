using System.Globalization;
using System.Xml.Linq;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;
using Microsoft.Extensions.Logging;

namespace DigitalPreservation.Mets;

public class MetsParser(
    IMetsLoader loader,
    ILogger<MetsParser> logger) : IMetsParser
{
    /// <summary>
    /// Pre-built lookup dictionaries for O(1) access to METS elements by ID.
    /// This mirrors the Python implementation's amd_map, file_map, and tech_map.
    /// </summary>
    private sealed record MetsLookupMaps(
        Dictionary<string, XElement> AmdSecMap,
        Dictionary<string, XElement> DmdSecMap,
        Dictionary<string, XElement> FileMap,
        Dictionary<string, XElement> TechMdMap,
        Dictionary<string, XElement> DigiprovMdMap,
        Dictionary<string, XElement> PhysDivMap,
        Dictionary<string, string> FileGrpUseMap
    );
    
    /// <summary>
    /// A path taken from a METS document becomes a WorkingFile or WorkingDirectory LocalPath, and from
    /// there a key in the deposit's storage - including, for a METS-only entry, a key to delete when
    /// tool output is refreshed. Paths in a METS are relative to the deposit root, so a dot segment,
    /// a backslash, or a separator spelled as <c>%2f</c>/<c>%5c</c> inside a segment has no legitimate
    /// meaning and is refused rather than allowed to name something outside the deposit. Nothing else
    /// about the value is judged here: third-party METS carry absolute <c>https:</c> references and
    /// other shapes that the rest of the parser already handles.
    /// </summary>
    private static void RejectDotSegments(string path, string what)
    {
        if (path.Contains('\\') || path.Split('/').Any(segment =>
                UriPathX.IsDotSegment(segment) || UriPathX.ContainsEncodedSeparator(segment)))
        {
            throw new NotSupportedException(
                $"{what} '{path}' contains a dot segment, backslash or encoded separator; METS paths must be relative to the deposit root and may not climb out of it");
        }
    }

    /// <summary>
    /// Resolves the one premis:storage element that is ours - the one whose storageMedium is
    /// our own agent name, mirroring how PremisManager.Read already does it, and how
    /// PremisManager.Create marks the one it writes. A techMD may legitimately carry others:
    /// migrated-from provenance with no storageMedium (every recent EPrints migration), or
    /// (once the platform edits and exports such an item) that provenance sitting alongside our
    /// own marked one. Those are preserved as metadata elsewhere, but must never be read as *the*
    /// storage location, and must never make this throw just because there is more than one
    /// (issue #236).
    /// </summary>
    private static Uri? ResolveOurStorageLocation(XElement amdOrTechMd)
    {
        var ourStorage = amdOrTechMd.Descendants(XNames.PremisStorage)
            .FirstOrDefault(storage => storage.Descendants(XNames.PremisStorageMedium)
                .Any(medium => medium.Value == Constants.MetsCreatorAgent));
        var contentLocationValue = ourStorage?.Descendants(XNames.PremisContentLocationValue).FirstOrDefault()?.Value;
        return contentLocationValue.HasText() ? new Uri(contentLocationValue) : null;
    }

    /// <summary>
    /// Builds lookup dictionaries for efficient O(1) access to METS elements by ID.
    /// This is equivalent to the Python version's amd_map, file_map, and tech_map.
    /// </summary>
    private static MetsLookupMaps BuildLookupMaps(XDocument xMets, XElement physicalStructMap)
    {
        // Build amdSec map: ID -> XElement
        var amdSecMap = xMets.Descendants(XNames.MetsAmdSec)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build DMD Sec map: ID -> XElement (for access conditions, rights, recordInfo)
        var dmdSecMap = xMets.Descendants(XNames.MetsDmdSec)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build file map: ID -> XElement (from fileSec)
        var fileMap = xMets.Descendants(XNames.MetsFile)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build techMD map: ID -> XElement
        var techMdMap = xMets.Descendants(XNames.MetsTechMD)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build digiprovMD map: ID -> XElement (for virus scan lookups)
        var digiprovMdMap = xMets.Descendants(XNames.MetsDigiprovMD)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build physical div map: ID -> XElement (for smLink logical→physical resolution)
        var physDivMap = physicalStructMap.Descendants(XNames.MetsDiv)
            .Where(el => el.Attribute("ID") != null)
            .ToDictionary(el => el.Attribute("ID")!.Value, el => el);

        // Build fileGrp USE map: file ID -> USE attribute of parent fileGrp
        var fileGrpUseMap = xMets.Descendants(XNames.MetsFileGrp)
            .SelectMany(grp => grp.Elements(XNames.MetsFile).Select(f => (
                Id: f.Attribute("ID")?.Value,
                Use: grp.Attribute("USE")?.Value ?? "")))
            .Where(x => x.Id != null)
            .ToDictionary(x => x.Id!, x => x.Use);

        return new MetsLookupMaps(amdSecMap, dmdSecMap, fileMap, techMdMap, digiprovMdMap, physDivMap, fileGrpUseMap);
    }

    /// <summary>
    /// The most recent virus-scan digiprovMD for one file: the plain conventional ID for its
    /// first scan, then the numbered forms, because scans accumulate as separate events and
    /// each needs a unique xs:ID.
    /// </summary>
    /// <remarks>
    /// Taking the plain ID alone would resolve only the FIRST scan a file ever had, so a file
    /// rescanned and found infected could still report clean — the very failure the accumulating
    /// model exists to prevent, arriving by the fallback path instead.
    /// Every candidate is matched in full against this file's own identifier, so no other
    /// file's event can be selected: numbering later scans between the prefix and the identifier
    /// is what makes that possible, since a trailing counter would be indistinguishable from
    /// part of another file's path.
    /// </remarks>
    private static XElement? LatestByConventionalKey(
        IReadOnlyDictionary<string, XElement> digiprovMdMap, string? identifier)
    {
        if (identifier == null)
        {
            return null;
        }

        // ONE pass over the map. The dictionary is keyed ordinally, so a case-insensitive
        // lookup cannot use TryGetValue; probing per candidate would mean a full scan for the
        // plain ID and another for every numbered one.
        XElement? latest = null;
        var highest = -1;

        foreach (var (key, element) in digiprovMdMap)
        {
            var occurrence = ScanOccurrence(key, identifier);
            if (occurrence > highest)
            {
                highest = occurrence;
                latest = element;
            }
        }

        return latest;
    }

    /// <summary>
    /// The time a virus-check event says it happened, read the same way on every server: the
    /// invariant culture, and UTC when the value names no zone. That covers what the platform has
    /// written ("2026-03-18T12:00:00Z" since #221, "Wednesday, 18 March 2026" before it).
    /// A date that is missing, blank or unreadable is not a reason to refuse the whole document
    /// (#482), so it is treated as a missing one always was: the time of reading.
    /// </summary>
    internal static DateTime ReadEventDateTime(string? value) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var when)
            ? when
            : DateTime.UtcNow;

    /// <summary>
    /// Whether a digiprovMD holds one of our virus-scan events, judged by its premis:eventType.
    /// Provenance with no eventType at all is legal METS and is simply not ours to interpret.
    /// </summary>
    private static bool IsVirusCheckEvent(XElement digiprovMd) =>
        digiprovMd.Descendants(XNames.PremisEventType)
            .Any(eventType => string.Equals(
                eventType.Value.Trim(), Constants.VirusCheckEventType, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Which scan of <paramref name="identifier"/> this digiprovMD ID names: 0 for the plain
    /// conventional form, N for a numbered one, and -1 when the ID belongs to another file or
    /// is not a virus-scan event at all.
    /// </summary>
    private static int ScanOccurrence(string key, string identifier)
    {
        if (!key.StartsWith(Constants.VirusProvEventPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        var remainder = key.AsSpan(Constants.VirusProvEventPrefix.Length);
        if (remainder.Equals(identifier, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        var separator = remainder.IndexOf('_');
        if (separator <= 0 || !remainder[(separator + 1)..].Equals(identifier, StringComparison.OrdinalIgnoreCase))
        {
            return -1;
        }

        var digits = remainder[..separator];
        foreach (var character in digits)
        {
            if (!char.IsAsciiDigit(character))
            {
                return -1;
            }
        }

        return int.TryParse(digits, out var occurrence) ? occurrence : -1;
    }
    
    public async Task<Result<(Uri root, Uri? file)>> GetRootAndFile(Uri metsLocation)
    {
        // If metsLocation ends with .xml, it's assumed to be the METS file itself.
        // If not, it's assumed to be either its DIRECT containing directory / key,
        // or if the location contains no direct XML files but does contain a data/ directory
        // then we look in the data directory (a BagIt layout).
        // No other possibilities are supported.
        Uri root;
        Uri? file = null;
        var slug = metsLocation.GetSlug();
        if (slug.HasText() && slug.ToLowerInvariant().EndsWith(".xml"))
        {
            // If we have been explicitly given an .xml path, we assume the caller knows this is METS
            file = metsLocation;
            root = metsLocation.GetParentUri(trimTrailingSlash:false)!;
        }
        else
        {
            if (metsLocation.AbsoluteUri.EndsWith('/'))
            {
                root = metsLocation;
            }
            else
            {
                root = new Uri(metsLocation.AbsoluteUri + "/");
            }
        }

        if (file is not null)
        {
            // We assume that the caller knew that metsLocation is a file
            return Result.Ok((root, (Uri?)file));
        }

        // we haven't found the METS file yet
        file = await loader.FindMetsFile(root);
        return Result.Ok((root, file));
    }


    public async Task<Result<MetsFileWrapper>> GetMetsFileWrapper(Uri metsLocation, bool parse = true)
    {
        // might be a file path or an S3 URI
        var fileLocResult = await GetRootAndFile(metsLocation);
        var (root, file) = fileLocResult.Value;
        var mets = new MetsFileWrapper
        {
            RootUri = root,
            MetsUri = file,
            PhysicalStructure = WorkingDirectory.RootDirectory()
        };

        if (file is not null)
        {
            try
            {
                mets.Self = await loader.LoadMetsFileAsWorkingFile(file);
            }
            catch (Exception e)
            {
                logger.LogError(e, "Unable to Load Mets File (file URI: {FileUri}) at location {MetsLocation}", file.AbsoluteUri, metsLocation);
                return Result.FailNotNull<MetsFileWrapper>(ErrorCodes.UnknownError, e.Message);
            }
        }
        if(file is not null && mets.Self is not null)
        {
            try
            {
                var (xMets, eTag) = await loader.ExamineXml(file, mets.Self.Digest, parse);
                mets.ETag = eTag;
                if (parse && xMets is not null)
                {
                    PopulateFromMets(mets, xMets);
                }
                mets.XDocument = xMets;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Unable to Parse Mets XML File");
                return Result.FailNotNull<MetsFileWrapper>(ErrorCodes.UnknownError, e.Message);
            }
            if (mets.PhysicalStructure.FindFile(mets.Self.LocalPath) is null)
            {
                // If the METS file doesn't include itself in the root
                mets.PhysicalStructure.Files.Add(mets.Self);
            }
            if (mets.Files.SingleOrDefault(f => f.LocalPath == mets.Self.LocalPath) is null)
            {
                // and in the flat list
                mets.Files.Add(mets.Self);
            }
            mets.Editable = mets.Agent == Constants.MetsCreatorAgent;
        }
        return Result.OkNotNull(mets);
    }


    public Result<MetsFileWrapper> GetMetsFileWrapperFromXDocument(Uri metsUri, XDocument metsXDocument)
    {
        var mets = new MetsFileWrapper
        {
            MetsUri = metsUri,
            RootUri = metsUri.GetParentUri(),
            XDocument = metsXDocument,
            PhysicalStructure = WorkingDirectory.RootDirectory()
        };
        PopulateFromMets(mets, metsXDocument);
        mets.Editable = mets.Agent == Constants.MetsCreatorAgent;
        return Result.OkNotNull(mets);
    }


    private void PopulateFromMets(MetsFileWrapper mets, XDocument xMets)
    {
        var modsScope = xMets.Descendants(XNames.mods + "mods").FirstOrDefault();
        // EPrints mods is not wrapped in a <mods:mods> element
        if (modsScope == null)
        {
            modsScope = xMets.Root;
        }

        var modsTitle = modsScope?.Descendants(XNames.mods + "title").FirstOrDefault()?.Value;
        var modsName = modsScope?.Descendants(XNames.mods + "name").FirstOrDefault()?.Value;
        string? name = modsTitle ?? modsName;
        if (!string.IsNullOrWhiteSpace(name))
        {
            mets.Name = name;
        }

        var agent = xMets.Descendants(XNames.mets + "agent").FirstOrDefault();
        if (agent is not null)
        {
            mets.Agent = agent.Descendants(XNames.mets + "name").FirstOrDefault()?.Value;
        }

        // There may be more than one, and they may or may not be qualified as physical or logical
        XElement? physicalStructMap = null;
        foreach (var sm in xMets.Descendants(XNames.MetsStructMap))
        {
            var typeAttr = sm.Attribute("TYPE");
            if (typeAttr?.Value != null)
            {
                if (typeAttr.Value.ToLowerInvariant() == "physical")
                {
                    physicalStructMap = sm;
                    break;
                }

                if (typeAttr.Value.ToLowerInvariant() == "logical")
                {
                    continue;
                }
            }

            if (physicalStructMap == null)
            {
                // This may get overwritten if we find a better one in the loop
                // EPRints METS files structMap don't have type
                physicalStructMap = sm;
            }
        }

        if (physicalStructMap == null)
        {
            throw new NotSupportedException("METS file must have a physical structMap");
        }

        // Now walk down the structMap
        // Each div either contains 1 (or sometimes more) mets:fptr, or it contains child DIVs.
        // If a DIV containing a mets:fptr has a LABEL (not ORDERLABEL) then that is the name of the file
        // If those DIVs have TYPE="Directory" and a LABEL, that gives us the name of the directory.
        // We need to see the path of the file, too.

        // A DIV TYPE="Directory" should never directly contain a file

        // GOOBI METS at Wellcome contain images and ALTO in the same DIV; the ADM_ID is for the Image not the ALTO.
        // Not sure how to be formal about that.

        var parent = physicalStructMap;

        // This relies on all directories having labels not just some
        Stack<string> directoryLabels = new();

        // Build lookup maps once before traversal for O(1) access during processing
        var lookupMaps = BuildLookupMaps(xMets, physicalStructMap);

        ProcessChildStructDivs(mets, parent, directoryLabels, lookupMaps);

        // We should now have a flat list of WorkingFile, and a set of WorkingDirectories, with correct names
        // if supplied. Now assign the files to their directories.

        foreach (var file in mets.Files)
        {
            var folder = mets.PhysicalStructure!.FindDirectory(file.LocalPath.GetParent(), false);
            if (folder is null)
            {
                throw new Exception("Our folder logic is wrong");
            }

            folder.Files.Add(file);
        }

        // Parse structLink file-to-file links (arcrole-based, e.g. audio→transcript)
        ParseStructLinks(xMets, lookupMaps, mets.Files);

        // Infer file links from physical div groupings (e.g. OBJECTS+ALTO in same div → transcript)
        InferFileLinksFromPhysicalDivs(physicalStructMap, lookupMaps, mets.Files);

        // Parse logical structMaps into LogicalRange trees
        mets.LogicalStructures.AddRange(ParseLogicalStructMaps(xMets, lookupMaps));

        // Build flat maps of logical div ID → range and → depth for smLink resolution
        var (logicalRangeMap, logicalDivDepth) = BuildLogicalRangeMapAndDepth(mets.LogicalStructures);

        // Resolve smLink logical→physical associations: populate LogicalRange.Files (deepest-only)
        // and build fileToAssociatedRange for metadata inheritance of all files in referenced physical divs
        var fileToAssociatedRange = ApplySmLinkLogicalFileRefs(xMets, logicalRangeMap, logicalDivDepth, lookupMaps);

        // Build map of file paths to logical ranges that reference them as whole-file fptrs
        var fileToWholeFileRanges = BuildFileToWholeFileRangesMap(mets.LogicalStructures);

        // Compute effective (inherited) metadata for all physical and logical resources
        ComputeEffectiveMetadata(mets, fileToWholeFileRanges, fileToAssociatedRange);
    }

    private void ProcessChildStructDivs(MetsFileWrapper mets, XElement parent,
        Stack<string> directoryLabels, MetsLookupMaps lookupMaps)
    {
        // We want to create MetsFileWrapper::PhysicalStructure (WorkingDirectories and WorkingFiles).
        // We can traverse the physical structmap, finding div type=Directory and div type=File
        // But we have a problem - if a directory has no files in it, we don't know the path of that 
        // directory. If it has grandchildren we can eventually populate it. But if not we will have
        // to rely on the AMD premis:originalName as the local path.
        foreach (var div in parent.Elements(XNames.MetsDiv))
        {
            var (accessRestrictions, rightsStatement, recordInfo, rightsExplicitlySet, otherAccessConditions, enteredExtent) = GetDmdForDiv(div, lookupMaps);

            var type = div.Attribute("TYPE")?.Value.ToLowerInvariant();
            var label = div.Attribute("LABEL")?.Value;
            if (type == "directory")
            {
                if (string.IsNullOrEmpty(label))
                {
                    throw new NotSupportedException("If a mets:div has type Directory, it must have a label");
                }

                directoryLabels.Push(label);

                
                var admId = div.Attribute("ADMID")?.Value;
                if (admId.HasText())
                {
                    // IDREFS-aware: whole value first (single or legacy space-containing ID),
                    // then per-token (schema-valid multi-reference)
                    var amd = IdRefs.ResolveSingle(admId, id => lookupMaps.AmdSecMap.GetValueOrDefault(id));
                    if (amd != null)
                    {
                        var originalName = amd.Descendants(XNames.PremisOriginalName).SingleOrDefault()?.Value;
                        var storageLocation = ResolveOurStorageLocation(amd);

                        if (originalName != null)
                        {
                            RejectDotSegments(originalName, "premis:originalName");
                            // Only in this scenario can we create a directory
                            var workingDirectory = mets.PhysicalStructure!.FindDirectory(originalName, true);
                            if (workingDirectory!.Name.IsNullOrWhiteSpace())
                            {
                                var nameFromPath = originalName.GetSlug();
                                var nameFromLabel = directoryLabels.Any() ? directoryLabels.Pop() : null;
                                workingDirectory.Name = nameFromLabel ?? nameFromPath;
                                workingDirectory.LocalPath = originalName;
                                workingDirectory.MetsExtensions = new MetsExtensions
                                {
                                    AdmId = admId,
                                    DivId = div.Attribute("ID")?.Value
                                };
                                workingDirectory.Metadata =
                                [
                                    new StorageMetadata
                                    {
                                        Source = Constants.Mets,
                                        OriginalName = originalName,
                                        StorageLocation = storageLocation
                                    }
                                ];
                                workingDirectory.AccessRestrictions = accessRestrictions;
                                workingDirectory.RightsStatement = rightsStatement;
                                workingDirectory.RightsStatementSuppressed = rightsExplicitlySet && rightsStatement == null;
                                workingDirectory.OtherAccessConditions = otherAccessConditions;
                                workingDirectory.RecordInfo = recordInfo;
                            }
                        }
                    }
                }
                else
                {
                    // No ADMID: this is a structural-only div (e.g. PHYS_ROOT) that cannot
                    // create a WorkingDirectory. If it carries a DMDID with access/rights/
                    // recordInfo, store those on the root PhysicalStructure so that logical
                    // ranges can inherit from it (DMD_PHYS_ROOT inheritance rule).
                    if (accessRestrictions != null)
                        mets.PhysicalStructure!.AccessRestrictions ??= accessRestrictions;
                    if (rightsStatement != null)
                        mets.PhysicalStructure!.RightsStatement ??= rightsStatement;
                    if (recordInfo != null)
                        mets.PhysicalStructure!.RecordInfo ??= recordInfo;
                    if (otherAccessConditions != null)
                        mets.PhysicalStructure!.OtherAccessConditions ??= otherAccessConditions;
                }
            }
            else if (type == null && !div.Elements(XNames.MetsFptr).Any())
            {
                // Not typed as a Directory, and not a File div either (no mets:fptr of its own -
                // those are on CHILD divs instead, handled individually as this method recurses).
                // Real EPrints METS carries DMDID and ADMID directly on the structMap's root div
                // with no TYPE attribute at all, wrapping the whole item rather than naming a
                // folder (issue #237 review: the namespace fix in GetDmdForDiv alone wasn't
                // enough, because nothing applied what it found - this div is neither branch
                // above, so its recordInfo/access/rights were silently discarded). Same root-level
                // inheritance anchor as the untyped-structural-div case just above, for the same
                // reason: nothing more specific is ever going to claim this div's own DMD.
                if (accessRestrictions != null)
                    mets.PhysicalStructure!.AccessRestrictions ??= accessRestrictions;
                if (rightsStatement != null)
                    mets.PhysicalStructure!.RightsStatement ??= rightsStatement;
                if (recordInfo != null)
                    mets.PhysicalStructure!.RecordInfo ??= recordInfo;
                if (otherAccessConditions != null)
                    mets.PhysicalStructure!.OtherAccessConditions ??= otherAccessConditions;
            }

            // type may be Directory, we need to match them up to file paths
            // but there might not be any directories in the structmap, just implied by flocats.

            // build all the files first on one pass then re=parse to make directories?

            bool haveUsedAdmIdAlready = false;
            foreach (var fptr in div.Elements(XNames.MetsFptr))
            {
                var admId = div.Attribute("ADMID")?.Value;
                // Goobi METS has the ADMID on the mets:div. But that means we can use it only once!
                // Going to make an assumption for now that the first encountered mets:fptr is the one that gets the ADMID
                // - this is true for Goobi at Wellcome. But in reality we'd need a stricter check than that.
                
                // In contrast, we assume (for now) that DMDID is always on the mets:div; no file itself has DMD.

                var fileId = fptr.GetRequiredFileId();
                var fileEl = lookupMaps.FileMap[fileId];
                var mimeType =
                    fileEl.Attribute("MIMETYPE")
                        ?.Value; // Archivematica does not have this, have to get it from PRONOM, even reverse lookup
                var flocat = fileEl.Elements(XNames.MetsFLocat).Single().Attribute(XNames.XLinkHref)!.Value;
                RejectDotSegments(flocat, "mets:FLocat xlink:href");
                if (admId == null)
                {
                    admId = fileEl.Attribute("ADMID")?.Value; // EPrints and Archivematica METS have ADMID on the mets:file
                    haveUsedAdmIdAlready = false;
                }

                string? digest = null;
                string? digestOriginator = null;
                long size = 0;
                string? originalName = null;
                Uri? storageLocation = null;
                FileFormatMetadata? premisMetadata = null;
                VirusScanMetadata? virusScanMetadata = null;
                ExifMetadata? exifMetadata = null;
                ExtentMetadata? extentMetadata = null;
                XElement? techMd = null;
                if (!haveUsedAdmIdAlready && admId != null)
                {
                    // IDREFS-aware, preserving the techMD-then-amdSec fallback per candidate id
                    // (Archivematica points ADMID at the amdSec rather than the techMD).
                    // The candidate must actually contain PREMIS: ADMID is a LIST and its order
                    // carries no meaning, so a file may legitimately name a shared rightsMD
                    // before the section holding its own technical metadata - Archivematica does
                    // exactly that. Taking the first candidate that merely EXISTS would stop on
                    // the rights section and lose the fixity, leaving the binary with no SHA256
                    // (issue #215).
                    // Resolve, then select. A section with no premis:object holds none of
                    // what is read below - and worse, treating it as this file's would scope the
                    // virus-scan lookup to it, which for a SHARED rights section means reporting
                    // another file's scan as this one's.
                    techMd = IdRefs
                        .ResolveAll(
                            admId,
                            id => lookupMaps.TechMdMap.GetValueOrDefault(id)
                                  ?? lookupMaps.AmdSecMap.GetValueOrDefault(id))
                        .FirstOrDefault(candidate => candidate.Descendants(XNames.PremisObject).Any());

                    if (techMd == null)
                    {
                        haveUsedAdmIdAlready = true;
                    }
                    else
                    {
                        var fixity = techMd.Descendants(XNames.PremisFixity).SingleOrDefault();
                        if (fixity != null)
                        {
                            var algorithm = fixity.Element(XNames.PremisMessageDigestAlgorithm)?.Value
                                .ToLowerInvariant().Replace("-", "");
                            if (algorithm == "sha256")
                            {
                                digest = fixity.Element(XNames.PremisMessageDigest)?.Value;
                                digestOriginator = fixity.Element(XNames.PremisMessageDigestOriginator)?.Value;
                            }
                        }

                        var sizeEl = techMd.Descendants(XNames.PremisSize).SingleOrDefault();
                        if (sizeEl != null)
                        {
                            long.TryParse(sizeEl.Value, out size);
                        }

                        originalName = techMd.Descendants(XNames.PremisOriginalName).SingleOrDefault()?.Value;
                        try
                        {
                            storageLocation = ResolveOurStorageLocation(techMd);
                        }
                        catch (Exception e)
                        {
                            logger.LogError(e, "Unable to parse storage location for techMD {TechMdId}", techMd.Attribute("ID")?.Value);
                        }

                        haveUsedAdmIdAlready = true;
                        var format = techMd.Descendants(XNames.PremisFormat).SingleOrDefault();
                        if (format != null)
                        {
                            var name = format.Descendants(XNames.PremisFormatName).SingleOrDefault()?.Value;
                            var key = format.Descendants(XNames.PremisFormatRegistryKey).SingleOrDefault()?.Value;
                            if (name.HasText() && key.HasText())
                            {
                                premisMetadata = new FileFormatMetadata
                                {
                                    Digest = digest,
                                    DigestOriginator = digestOriginator,
                                    Source = Constants.Mets,
                                    PronomKey = key,
                                    FormatName = name,
                                    Size = size,
                                    ContentType = mimeType
                                };
                            }
                        }

                        premisMetadata ??= new FileFormatMetadata
                        {
                            Source = Constants.Mets,
                            PronomKey = "UNKNOWN",
                            FormatName = "",
                            Digest = digest,
                            DigestOriginator = digestOriginator
                        };

                        extentMetadata = ParseExtentMetadata(techMd);
                    } // end else (techMd != null)
                }

                // The virus-scan event is a digiprovMD in the same amdSec as the file's
                // techMD, so read it structurally from the RESOLVED element (identified among
                // its siblings by the platform's "digiprovMD_ClamAV_" ID prefix) rather than
                // deriving its full ID by string convention - the derived key breaks for
                // genuine multi-token ADMIDs and for IDs the platform didn't mint.
                // LAST, not first: scans accumulate as separate events, so the file's current
                // virus status is the most recently appended one. Everything else in the
                // amdSec - earlier scans, and provenance from tools we don't recognise - is
                // simply not ours to interpret.
                // A scan event is recognised by what it SAYS it is, not by how its ID is spelt.
                // The writer's guarantee is a premis:event whose eventType is "virus check"; the
                // ID convention is only a naming habit, and reading meaning out of an ID is the
                // thing IDs are not for (see 02d, "Opaque to code, legible to people"). Matching
                // on the event type is also more tolerant: provenance from tools we do not
                // recognise is passed over rather than mistaken for a scan because of its name.
                var amdScope = techMd?.Name == XNames.MetsAmdSec ? techMd : techMd?.Parent;
                var digiprovMd = amdScope?.Elements(XNames.MetsDigiprovMD)
                    .LastOrDefault(IsVirusCheckEvent);
                if (digiprovMd == null)
                {
                    // Conventional-key fallback for documents where nothing resolved
                    // structurally. Every candidate ID is built from THIS file's identifier and
                    // matched in full, case-insensitively: a looser test cross-talks between
                    // files whose identifiers are prefixes of each other ("ADM_a" inside
                    // "ADM_a2"), reporting one file's virus status as another's.
                    var identifier = techMd?.Attribute("ID")?.Value ?? admId;
                    digiprovMd = LatestByConventionalKey(lookupMaps.DigiprovMdMap, identifier);
                }

                // The digiprovMD was chosen because it CONTAINS a virus-check event, so take that
                // event rather than assume it is the only one wrapped. A digiprovMD holding several
                // premis:events is legal METS, and it is reachable now that eventType rather than
                // an ID prefix decides what counts as a scan: third-party provenance is in scope,
                // and its shape is not ours to predict. The conventional-key fallback above matches
                // on our own ID prefix, so fall back to the event it wrapped when nothing there
                // names itself a virus check.
                var premisEvents = digiprovMd?.Descendants(XNames.PremisEvent).ToList() ?? [];
                var virusEvent = premisEvents.LastOrDefault(IsVirusCheckEvent) ?? premisEvents.FirstOrDefault();
                if (virusEvent != null)
                {
                    // FirstOrDefault throughout, not SingleOrDefault. PREMIS allows several
                    // eventOutcomeInformation elements on one event, and a producer we have never
                    // seen may repeat others too; a parser whose whole job is tolerating other
                    // people's METS must not turn a cardinality it did not expect into an exception.
                    var eventDatetime = virusEvent.Descendants(XNames.PremisEventDateTime).FirstOrDefault();
                    var eventOutcomeInformation = virusEvent.Descendants(XNames.PremisEventOutcomeInformation)
                        .FirstOrDefault();

                    XElement? eventOutcomeDetailNote = null;
                    var eventOutcomeDetail = eventOutcomeInformation?.Descendants(XNames.PremisEventOutcomeDetail)
                        .FirstOrDefault();
                    if (eventOutcomeDetail != null)
                    {
                        eventOutcomeDetailNote = eventOutcomeDetail.Descendants(XNames.PremisEventOutcomeDetailNote)
                            .FirstOrDefault();
                    }

                    var eventOutcome = eventOutcomeInformation?
                        .Descendants(XNames.PremisEventOutcome)
                        .FirstOrDefault();

                    var eventDetailInformation = virusEvent
                        .Descendants(XNames.PremisEventDetailInformation)
                        .FirstOrDefault();

                    XElement? eventDetail = null;
                    if (eventDetailInformation != null)
                    {
                        eventDetail = eventDetailInformation
                            .Descendants(XNames.PremisEventDetail)
                            .FirstOrDefault();
                    }

                    virusScanMetadata = new VirusScanMetadata
                    {
                        Source = "ClamAV",
                        HasVirus = eventOutcome?.Value.ToLower() == "fail",
                        NotScanned = string.Equals(eventOutcome?.Value, Constants.VirusCheckNotScannedOutcome,
                            StringComparison.OrdinalIgnoreCase),
                        VirusFound = eventOutcomeDetailNote != null ? eventOutcomeDetailNote.Value : string.Empty,
                        Timestamp = ReadEventDateTime(eventDatetime?.Value),
                        VirusDefinition = eventDetail != null ? eventDetail.Value : string.Empty
                    };
                }
                
                
                var exifAmd = admId == null
                    ? null
                    : IdRefs.ResolveSingle(admId, id => lookupMaps.AmdSecMap.GetValueOrDefault(id));
                if (exifAmd != null)
                {
                    var exifMetadataNode = exifAmd.Descendants("ExifMetadata").SingleOrDefault();
               
                    if (exifMetadataNode != null)
                    {
                        var timestamp = DateTime.UtcNow;
                        var exifMetadataList = new List<ExifTag>();
                        foreach (var element in exifMetadataNode.Descendants())
                        {
                            exifMetadataList.Add(new ExifTag{TagName = element.Name.LocalName , TagValue = element.Value });
                        }

                        exifMetadata = new ExifMetadata
                        {
                            Source = "METS",
                            Timestamp = timestamp,
                            Tags = exifMetadataList
                        };

                    }
                }

                var parts = flocat.Split('/');

                var file = new WorkingFile
                {
                    ContentType = mimeType,
                    LocalPath = flocat,
                    Digest = digest,
                    DigestOriginator = digestOriginator,
                    Size = size,
                    Name = label ?? parts[^1],
                    Metadata =
                    [
                        new StorageMetadata
                        {
                            Source = Constants.Mets,
                            OriginalName = originalName,
                            StorageLocation = storageLocation
                        }
                    ],
                    MetsExtensions = new MetsExtensions
                    {
                        AdmId = admId,
                        DivId = div.Attribute("ID")?.Value
                    }
                };
                if (premisMetadata != null)
                {
                    file.Metadata.Add(premisMetadata);
                }

                if (virusScanMetadata != null)
                {
                    file.Metadata.Add(virusScanMetadata);
                }

                if (exifMetadata != null)
                {
                    file.Metadata.Add(exifMetadata);
                }
                if (extentMetadata != null)
                {
                    file.Metadata.Add(extentMetadata);
                }
                file.AccessRestrictions = accessRestrictions;
                file.RightsStatement = rightsStatement;
                // An explicit-but-empty rights element (present, no valid URI) suppresses inheritance.
                file.RightsStatementSuppressed = rightsExplicitlySet && rightsStatement == null;
                file.OtherAccessConditions = otherAccessConditions;
                file.RecordInfo = recordInfo;
                file.EnteredExtent = enteredExtent;

                mets.Files.Add(file);

                // We only know the "on disk" paths of folders from file paths in flocat
                // so if we have /folder1/folder2/folder3/file1 where folder2 has no immediate children, we never see it directly.
                // But we might see it in mets:div in the structmap
                if (parts.Length > 0)
                {
                    int walkBack = parts.Length;
                    while (walkBack > 1)
                    {
                        var parentDirectory = string.Join('/', parts[..(walkBack - 1)]);
                        var workingDirectory = mets.PhysicalStructure!.FindDirectory(parentDirectory, true);
                        if (workingDirectory!.Name.IsNullOrWhiteSpace())
                        {
                            var nameFromPath = parts[walkBack - 2];
                            var nameFromLabel = directoryLabels.Any() ? directoryLabels.Pop() : null;
                            workingDirectory.Name = nameFromLabel ?? nameFromPath;
                            workingDirectory.LocalPath = parentDirectory;
                            // This directory _may_ have physId and admId, if it is actually there in the
                            // METS structure. And if it had premis:originalName we will have already matched it.
                            // But for third party sources, how do we match it up?
                        }

                        walkBack--;
                    }
                }

            }

            ProcessChildStructDivs(mets, div, directoryLabels, lookupMaps);
        }
    }

    private static ExtentMetadata? ParseExtentMetadata(XElement techMd)
    {
        ExtentMetadata? extentMetadata = null;
        // Parse premis:significantProperties for extent (duration / pixel dimensions)
        double? duration = null;
        int? pixelWidth = null;
        int? pixelHeight = null;
        foreach (var sp in techMd.Descendants(XNames.PremisSignificantProperties))
        {
            var spType = sp.Element(XNames.PremisSignificantPropertiesType)?.Value;
            var spValue = sp.Element(XNames.PremisSignificantPropertiesValue)?.Value;
            if (spType == "Duration")
            {
                // Plain seconds as the platform writes it, or ExifTool's printed forms as the
                // pipeline copies them in (12.34 s, 0:09:56, 1 days 2:03:04, ... (approx)).
                duration = DurationValue.ToSeconds(spValue);
            }
            else if (spType == "ImageWidth" && int.TryParse(spValue, out var w))
                pixelWidth = w;
            else if (spType == "ImageHeight" && int.TryParse(spValue, out var h))
                pixelHeight = h;
        }
        if (duration != null || pixelWidth != null || pixelHeight != null)
        {
            extentMetadata = new ExtentMetadata
            {
                Source = Constants.Mets,
                Duration = duration,
                PixelWidth = pixelWidth,
                PixelHeight = pixelHeight
            };
        }

        return extentMetadata;
    }


    /// <summary>
    /// What a div's MODS says about access and identity, gathered sparsely from optional elements.
    /// </summary>
    /// <param name="OtherAccessConditions">
    /// Every <c>mods:accessCondition</c> of a type other than the restriction, Goobi status and
    /// rights types, keyed by type (first value wins). This is where the platform's configured
    /// derived conditions - the Leeds access tier (issue #433) - are found; the parser does not
    /// know which types a configuration derives, so it reports them all.
    /// </param>
    private readonly record struct DmdInfo(
        List<string>? AccessRestrictions,
        Uri? RightsStatement,
        RecordInfo? RecordInfo,
        bool RightsExplicitlySet,
        Dictionary<string, string>? OtherAccessConditions,
        EnteredExtent? EnteredExtent = null)
    {
        public static readonly DmdInfo Empty = new(null, null, null, false, null);
    }

    /// <summary>
    /// A file's extent as entered by a person (issue #508): <c>mods:physicalDescription/mods:extent</c>
    /// elements marked <c>supplied="yes"</c>, in seconds or pixels. Null when there are none.
    /// </summary>
    private static EnteredExtent? ReadEnteredExtent(XElement dmd)
    {
        double? duration = null;
        int? width = null;
        int? height = null;
        foreach (var extent in dmd.Descendants(XNames.ModsPhysicalDescription).Elements(XNames.ModsExtent))
        {
            if (extent.Attribute("supplied")?.Value != "yes")
            {
                continue;
            }
            var value = extent.Value.Trim();
            switch (extent.Attribute("unit")?.Value)
            {
                case EnteredExtent.SecondsUnit when DurationValue.ToSeconds(value) is > 0:
                    duration ??= DurationValue.ToSeconds(value);
                    break;
                case EnteredExtent.WidthUnit when int.TryParse(value, out var w) && w > 0:
                    width ??= w;
                    break;
                case EnteredExtent.HeightUnit when int.TryParse(value, out var h) && h > 0:
                    height ??= h;
                    break;
            }
        }
        var entered = new EnteredExtent { Duration = duration, PixelWidth = width, PixelHeight = height };
        return entered.IsEmpty ? null : entered;
    }

    /// <summary>
    /// The access conditions in one dmdSec: the restriction values (the platform's own type and
    /// Goobi's <c>status</c>), the rights statement with whether it was explicitly addressed at all,
    /// and every other typed condition (see <see cref="DmdInfo.OtherAccessConditions"/>).
    /// </summary>
    private static (List<string>? Restrictions, Uri? Rights, bool RightsExplicitlySet, Dictionary<string, string>? Other)
        ReadAccessConditions(XElement dmd)
    {
        List<string>? accessRestrictions = null;
        Uri? rightsStatement = null;
        bool rightsExplicitlySet = false;
        Dictionary<string, string>? otherAccessConditions = null;

        foreach (var accessConditionEl in dmd.Descendants(XNames.ModsAccessCondition))
        {
            var condType = accessConditionEl.Attribute("type")?.Value;
            if (condType is Constants.RestrictionOnAccess or Constants.GoobiStatus)
            {
                // An empty element is no restriction: read it as absent, so the div inherits. This is
                // the writer's reading too (ModsManager.GetAccessConditions skips it; issue #433).
                if (!accessConditionEl.Value.HasText()) continue;
                accessRestrictions ??= [];
                accessRestrictions.Add(accessConditionEl.Value);
            }
            else if (condType == Constants.UseAndReproduction)
            {
                // The element is present — rights was explicitly addressed in this DMDID.
                // If the value isn't a valid URI (e.g. "null(?)"), rightsStatement stays null,
                // but we still record that rights was explicitly set so inheritance is suppressed.
                rightsExplicitlySet = true;
                Uri.TryCreate(accessConditionEl.Value, UriKind.Absolute, out rightsStatement);
            }
            else if (condType.HasText() && accessConditionEl.Value.HasText())
            {
                // An empty element is no value, as for the restriction: the writer reads it the same.
                otherAccessConditions ??= new Dictionary<string, string>(StringComparer.Ordinal);
                otherAccessConditions.TryAdd(condType, accessConditionEl.Value);
            }
        }
        return (accessRestrictions, rightsStatement, rightsExplicitlySet, otherAccessConditions);
    }

    private static DmdInfo GetDmdForDiv(XElement div, MetsLookupMaps lookupMaps)
    {
        // data gathered sparsely from optional MODS
        // We assume that the DMD is always linked from the mets:Div, never from a file
        RecordInfo? recordInfo = null;

        var dmdId = div.Attribute("DMDID")?.Value;
        if (!dmdId.HasText()) return DmdInfo.Empty;
        var dmd = IdRefs.ResolveSingle(dmdId, id => lookupMaps.DmdSecMap.GetValueOrDefault(id));
        if (dmd == null) return DmdInfo.Empty;

        var (accessRestrictions, rightsStatement, rightsExplicitlySet, otherAccessConditions) = ReadAccessConditions(dmd);

        foreach (var recordIdentifierEl in dmd.Descendants(XNames.ModsRecordIdentifier))
        {
            recordInfo ??= new RecordInfo();
            recordInfo.RecordIdentifiers.Add(new RecordIdentifier()
            {
                Source = recordIdentifierEl.Attribute("source")!.Value,
                Value = recordIdentifierEl.Value
            });
        }

        // EPrints writes its own record identifiers - including the id.library.leeds.ac.uk PID -
        // as mets:recordIdentifier rather than mods:recordIdentifier, even though mdWrap/@MDTYPE
        // claims the content is MODS (issue #237). Read them too, but only when that MODS claim is
        // actually made - this is tolerance for one third party's mistake, not a general scavenge
        // of METS-namespace elements - and only for sources the mods: form above didn't already
        // supply: once #223 makes a document editable, a write adds genuine mods:recordIdentifier
        // elements alongside the untouched EPrints originals, and the mods: form must win so the
        // document is not reported as carrying the same identifier twice.
        if (dmd.Element(XNames.MetsMdWrap)?.Attribute("MDTYPE")?.Value == Constants.ModsMdWrapType)
        {
            foreach (var recordIdentifierEl in dmd.Descendants(XNames.MetsRecordIdentifier))
            {
                var source = recordIdentifierEl.Attribute("source")?.Value;
                if (!source.HasText() || recordInfo?.RecordIdentifiers.Any(ri => ri.Source == source) == true)
                {
                    continue;
                }
                recordInfo ??= new RecordInfo();
                recordInfo.RecordIdentifiers.Add(new RecordIdentifier()
                {
                    Source = source,
                    Value = recordIdentifierEl.Value
                });
            }
        }

        return new DmdInfo(accessRestrictions, rightsStatement, recordInfo, rightsExplicitlySet, otherAccessConditions,
            ReadEnteredExtent(dmd));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Logical range map helpers
    // ─────────────────────────────────────────────────────────────────────────

    private static (Dictionary<string, LogicalRange> rangeMap, Dictionary<string, int> depthMap)
        BuildLogicalRangeMapAndDepth(List<LogicalRange> ranges)
    {
        var rangeMap = new Dictionary<string, LogicalRange>();
        var depthMap = new Dictionary<string, int>();
        foreach (var range in ranges)
            CollectLogicalRangeInfo(range, 0, rangeMap, depthMap);
        return (rangeMap, depthMap);
    }

    private static void CollectLogicalRangeInfo(
        LogicalRange range, int depth,
        Dictionary<string, LogicalRange> rangeMap,
        Dictionary<string, int> depthMap)
    {
        rangeMap[range.Id] = range;
        depthMap[range.Id] = depth;
        foreach (var child in range.Ranges)
            CollectLogicalRangeInfo(child, depth + 1, rangeMap, depthMap);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // smLink logical→physical resolution (Goobi-style)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Handles mets:smLink elements that connect logical div IDs to physical div IDs (Goobi-style),
    /// as opposed to the arcrole-based file-to-file links handled by <see cref="ParseStructLinks"/>.
    ///
    /// Uses a "deepest-only" rule: when multiple logical ranges claim the same physical div,
    /// files are assigned only to the deepest (most specific) range, preserving a clean
    /// non-overlapping hierarchy suitable for IIIF manifest building.
    ///
    /// Primary (non-ALTO) files are added to <see cref="LogicalRange.Files"/> for IIIF canvas painting.
    /// All files in referenced physical divs (including ALTO) are tracked in the returned
    /// fileToAssociatedRange map so they can inherit effective metadata from their logical range.
    /// </summary>
    private static Dictionary<string, LogicalRange> ApplySmLinkLogicalFileRefs(
        XDocument xMets,
        Dictionary<string, LogicalRange> logicalRangeMap,
        Dictionary<string, int> logicalDivDepth,
        MetsLookupMaps lookupMaps)
    {
        var fileToAssociatedRange = new Dictionary<string, LogicalRange>();
        var structLink = xMets.Descendants(XNames.MetsStructLink).FirstOrDefault();
        if (structLink == null) return fileToAssociatedRange;

        var physDivToDeepest = BuildPhysDivToDeepestMap(structLink, logicalRangeMap, logicalDivDepth, lookupMaps);

        foreach (var (physDivId, (deepestRange, _)) in physDivToDeepest)
        {
            if (!lookupMaps.PhysDivMap.TryGetValue(physDivId, out var physDiv)) continue;
            MapFilePathsToRange(physDiv, lookupMaps, deepestRange, fileToAssociatedRange);
        }

        PopulateLogicalRangeFilesFromSmLinks(structLink, logicalRangeMap, physDivToDeepest, lookupMaps);
        return fileToAssociatedRange;
    }

    private static Dictionary<string, (LogicalRange range, int depth)> BuildPhysDivToDeepestMap(
        XElement structLink,
        Dictionary<string, LogicalRange> logicalRangeMap,
        Dictionary<string, int> logicalDivDepth,
        MetsLookupMaps lookupMaps)
    {
        var physDivToDeepest = new Dictionary<string, (LogicalRange range, int depth)>();
        foreach (var smLink in structLink.Elements(XNames.MetsSmLink))
        {
            var fromId = smLink.Attribute(XNames.XLinkFrom)?.Value;
            var toId = smLink.Attribute(XNames.XLinkTo)?.Value;
            if (fromId == null || toId == null) continue;
            if (!logicalRangeMap.TryGetValue(fromId, out var logicalRange)) continue;
            if (!lookupMaps.PhysDivMap.ContainsKey(toId)) continue;

            var depth = logicalDivDepth.GetValueOrDefault(fromId, 0);
            if (!physDivToDeepest.TryGetValue(toId, out var current) || depth > current.depth)
                physDivToDeepest[toId] = (logicalRange, depth);
        }
        return physDivToDeepest;
    }

    private static void PopulateLogicalRangeFilesFromSmLinks(
        XElement structLink,
        Dictionary<string, LogicalRange> logicalRangeMap,
        Dictionary<string, (LogicalRange range, int depth)> physDivToDeepest,
        MetsLookupMaps lookupMaps)
    {
        foreach (var smLink in structLink.Elements(XNames.MetsSmLink))
        {
            var fromId = smLink.Attribute(XNames.XLinkFrom)?.Value;
            var toId = smLink.Attribute(XNames.XLinkTo)?.Value;
            if (fromId == null || toId == null) continue;
            if (!logicalRangeMap.TryGetValue(fromId, out var logicalRange)) continue;
            if (!physDivToDeepest.TryGetValue(toId, out var deepest)) continue;
            if (!ReferenceEquals(deepest.range, logicalRange)) continue;
            if (!lookupMaps.PhysDivMap.TryGetValue(toId, out var physDiv)) continue;
            AddNonAltoFilesToRange(physDiv, lookupMaps, logicalRange);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Physical div file link inference (OBJECTS+ALTO → transcript)
    // ─────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Infers FileLink relationships from physical div structure: when a physical div contains
    /// fptrs to both a USE=OBJECTS file and a USE=ALTO file, the ALTO file is a transcript
    /// of the OBJECTS file.
    /// </summary>
    private static void InferFileLinksFromPhysicalDivs(
        XElement physicalStructMap,
        MetsLookupMaps lookupMaps,
        List<WorkingFile> files)
    {
        if (lookupMaps.FileGrpUseMap.Count == 0) return;

        var fileByPath = files.ToDictionary(f => f.LocalPath, f => f);
        var transcript = FileLinkRoles.FromIiifProvides("transcript");

        foreach (var div in physicalStructMap.Descendants(XNames.MetsDiv))
        {
            var fptrs = div.Elements(XNames.MetsFptr).ToList();
            if (fptrs.Count < 2) continue;

            var (objectsPath, altoPath) = ClassifyDivFptrs(fptrs, lookupMaps);

            if (objectsPath != null && altoPath != null
                && fileByPath.TryGetValue(objectsPath, out var objectsFile)
                && !objectsFile.Links.Any(l => l.To == altoPath))
            {
                // The fileGrp is the only thing that says this is ALTO: its media type is just XML.
                objectsFile.Links.Add(new FileLink { To = altoPath, Role = transcript, Profile = FileLinkProfiles.Alto });
            }
        }
    }

    private static (string? objectsPath, string? altoPath) ClassifyDivFptrs(
        IEnumerable<XElement> fptrs, MetsLookupMaps lookupMaps)
    {
        string? objectsPath = null;
        string? altoPath = null;
        foreach (var fptr in fptrs)
        {
            var fileId = fptr.GetFileId();
            var localPath = GetLocalPathForFileId(fileId, lookupMaps);
            if (localPath == null) continue;
            var use = lookupMaps.FileGrpUseMap.GetValueOrDefault(fileId!, "");
            if (string.Equals(use, "OBJECTS", StringComparison.OrdinalIgnoreCase))
                objectsPath = localPath;
            else if (string.Equals(use, "ALTO", StringComparison.OrdinalIgnoreCase))
                altoPath = localPath;
        }
        return (objectsPath, altoPath);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // structLink parsing
    // ─────────────────────────────────────────────────────────────────────────

    private static void ParseStructLinks(XDocument xMets, MetsLookupMaps lookupMaps, List<WorkingFile> files)
    {
        var structLink = xMets.Descendants(XNames.MetsStructLink).FirstOrDefault();
        if (structLink == null) return;

        var fileByPath = files.ToDictionary(f => f.LocalPath, f => f);

        foreach (var smLink in structLink.Elements(XNames.MetsSmLink))
        {
            var fromId = smLink.Attribute(XNames.XLinkFrom)?.Value;
            var toId = smLink.Attribute(XNames.XLinkTo)?.Value;
            // xlink:arcrole — find by local name to avoid namespace ambiguity
            var arcrole = smLink.Attributes().FirstOrDefault(a => a.Name.LocalName == "arcrole")?.Value;

            if (fromId == null || toId == null) continue;

            var fromPath = GetLocalPathForFileId(fromId, lookupMaps);
            var toPath = GetLocalPathForFileId(toId, lookupMaps);

            if (fromPath == null || toPath == null) continue;
            if (!fileByPath.TryGetValue(fromPath, out var sourceFile)) continue;

            Uri? roleUri = arcrole != null && Uri.TryCreate(arcrole, UriKind.Absolute, out var u) ? u : null;
            sourceFile.Links.Add(new FileLink { To = toPath, Role = roleUri });
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Logical structMap parsing
    // ─────────────────────────────────────────────────────────────────────────

    private List<LogicalRange> ParseLogicalStructMaps(XDocument xMets, MetsLookupMaps lookupMaps)
    {
        var result = new List<LogicalRange>();
        foreach (var sm in xMets.Descendants(XNames.MetsStructMap))
        {
            var typeAttr = sm.Attribute("TYPE")?.Value;
            if (!string.Equals(typeAttr, "logical", StringComparison.OrdinalIgnoreCase)) continue;

            foreach (var div in sm.Elements(XNames.MetsDiv))
            {
                result.Add(ParseLogicalDiv(div, lookupMaps));
            }
        }
        return result;
    }

    private LogicalRange ParseLogicalDiv(XElement div, MetsLookupMaps lookupMaps)
    {
        var id = div.Attribute("ID")?.Value ?? "";
        var type = div.Attribute("TYPE")?.Value ?? "Range";
        var label = div.Attribute("LABEL")?.Value;
        var name = GetNameFromDmd(div, lookupMaps) ?? label;

        var (accessRestrictions, rightsStatement, recordInfo, _, otherAccessConditions, _) = GetDmdForDiv(div, lookupMaps);

        var range = new LogicalRange
        {
            Id = id,
            Type = type,
            Name = name,
            AccessRestrictions = accessRestrictions,
            RightsStatement = rightsStatement,
            RecordInfo = recordInfo,
            OtherAccessConditions = otherAccessConditions
        };

        foreach (var fptr in div.Elements(XNames.MetsFptr))
        {
            var fp = ParseLogicalFptr(fptr, lookupMaps);
            if (fp != null) range.Files.Add(fp);
        }

        foreach (var childDiv in div.Elements(XNames.MetsDiv))
        {
            range.Ranges.Add(ParseLogicalDiv(childDiv, lookupMaps));
        }

        return range;
    }

    private FilePointer? ParseLogicalFptr(XElement fptr, MetsLookupMaps lookupMaps)
    {
        var areaEl = fptr.Element(XNames.MetsArea);

        if (areaEl != null)
        {
            // Area reference: time segment or image region
            var fileId = areaEl.GetFileId() ?? fptr.GetFileId();
            if (fileId == null) return null;
            var localPath = GetLocalPathForFileId(fileId, lookupMaps);
            if (localPath == null) return null;

            var fp = new FilePointer { LocalPath = localPath };
            ApplyAreaProperties(areaEl, fp);
            return fp;
        }

        // Whole-file reference
        var wholeFileId = fptr.GetFileId();
        if (wholeFileId == null) return null;
        var wholePath = GetLocalPathForFileId(wholeFileId, lookupMaps);
        if (wholePath == null) return null;
        return new FilePointer { LocalPath = wholePath };
    }

    private void ApplyAreaProperties(XElement areaEl, FilePointer fp)
    {
        var betype = areaEl.Attribute("BETYPE")?.Value;
        var shape = areaEl.Attribute("SHAPE")?.Value;

        if (string.Equals(betype, "TIME", StringComparison.OrdinalIgnoreCase))
        {
            // Temporal reference: BEGIN/END are time codes (HH:MM:SS or HH:MM:SS.sss)
            var begin = areaEl.Attribute("BEGIN")?.Value;
            var end = areaEl.Attribute("END")?.Value;
            try
            {
                if (begin != null) fp.BeginTime = MetsTimeCode.ToSeconds(begin);
                if (end != null) fp.EndTime = MetsTimeCode.ToSeconds(end);
            }
            catch (FormatException e)
            {
                logger.LogWarning(e, "Unable to parse time code in mets:area element");
            }
            // A single area element may also carry spatial attributes alongside time attributes.
            if (string.Equals(shape, "RECT", StringComparison.OrdinalIgnoreCase))
            {
                fp.Region = MetsAreaCoords.TryParseRect(shape, areaEl.Attribute("COORDS")?.Value);
            }
        }
        else if (string.Equals(shape, "RECT", StringComparison.OrdinalIgnoreCase))
        {
            // Spatial reference: axis-aligned rectangle via SHAPE="RECT" and COORDS="x1,y1,x2,y2".
            // CIRCLE and POLY are not currently supported.
            var coords = areaEl.Attribute("COORDS")?.Value;
            fp.Region = MetsAreaCoords.TryParseRect(shape, coords);
        }
        else
        {
            // Unrecognised BETYPE/SHAPE — preserve all area attributes for round-trip, excluding FILEID
            // which is handled separately as LocalPath.
            fp.ExtraAreaAttributes = areaEl.Attributes()
                .Where(a => !string.Equals(a.Name.LocalName, "FILEID", StringComparison.OrdinalIgnoreCase))
                .ToDictionary(a => a.Name.LocalName, a => a.Value);
            logger.LogDebug("Preserving unrecognised mets:area attributes: {Attrs}", string.Join(", ", fp.ExtraAreaAttributes.Keys));
        }
    }

    private static string? GetLocalPathForFileId(string? fileId, MetsLookupMaps lookupMaps)
    {
        if (fileId == null) return null;
        if (!lookupMaps.FileMap.TryGetValue(fileId, out var fileEl)) return null;
        return fileEl.Elements(XNames.MetsFLocat).FirstOrDefault()?.Attribute(XNames.XLinkHref)?.Value;
    }

    private static void MapFilePathsToRange(
        XElement physDiv, MetsLookupMaps lookupMaps,
        LogicalRange range, Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        foreach (var fptr in physDiv.Elements(XNames.MetsFptr))
        {
            var localPath = GetLocalPathForFileId(fptr.GetFileId(), lookupMaps);
            if (localPath != null)
                fileToAssociatedRange[localPath] = range;
        }
    }

    private static void AddNonAltoFilesToRange(XElement physDiv, MetsLookupMaps lookupMaps, LogicalRange range)
    {
        foreach (var fptr in physDiv.Elements(XNames.MetsFptr))
        {
            var fileId = fptr.GetFileId();
            var localPath = GetLocalPathForFileId(fileId, lookupMaps);
            if (localPath == null) continue;
            var use = lookupMaps.FileGrpUseMap.GetValueOrDefault(fileId!, "");
            if (!string.Equals(use, "ALTO", StringComparison.OrdinalIgnoreCase))
                range.Files.Add(new FilePointer { LocalPath = localPath });
        }
    }

    private static string? GetNameFromDmd(XElement div, MetsLookupMaps lookupMaps)
    {
        var dmdId = div.Attribute("DMDID")?.Value;
        if (!dmdId.HasText()) return null;
        var dmd = IdRefs.ResolveSingle(dmdId, id => lookupMaps.DmdSecMap.GetValueOrDefault(id));
        return dmd?.Descendants(XNames.ModsTitle).FirstOrDefault()?.Value;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Effective metadata computation
    // ─────────────────────────────────────────────────────────────────────────

    private static Dictionary<string, List<LogicalRange>> BuildFileToWholeFileRangesMap(
        List<LogicalRange> logicalStructures)
    {
        var result = new Dictionary<string, List<LogicalRange>>();
        foreach (var range in logicalStructures)
        {
            CollectWholeFileReferences(range, result);
        }
        return result;
    }

    private static void CollectWholeFileReferences(
        LogicalRange range,
        Dictionary<string, List<LogicalRange>> result)
    {
        foreach (var fp in range.Files)
        {
            // Only whole-file references (no time segment, no image region, no other extent)
            // contribute; a range listing the same file twice is still one range.
            if (fp.BeginTime == null && fp.EndTime == null && fp.Region == null && !AreaExtent.AnyIn(fp.ExtraAreaAttributes?.Keys))
            {
                if (!result.TryGetValue(fp.LocalPath, out var ranges))
                {
                    ranges = [];
                    result[fp.LocalPath] = ranges;
                }
                if (!ranges.Contains(range)) ranges.Add(range);
            }
        }
        foreach (var child in range.Ranges)
        {
            CollectWholeFileReferences(child, result);
        }
    }

    private static void ComputeEffectiveMetadata(
        MetsFileWrapper mets,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        var physRoot = mets.PhysicalStructure!;
        var rootAccess = physRoot.AccessRestrictions ?? [];
        var rootRights = physRoot.RightsStatement;
        var rootRecordInfo = physRoot.RecordInfo;

        // Logical ranges are computed first so their EffectiveAccessRestrictions and
        // EffectiveRecordInfo are available when physical files inherit from them below.
        foreach (var range in mets.LogicalStructures)
        {
            ComputeEffectiveForLogicalRange(range, rootAccess, rootRights);
        }

        physRoot.EffectiveAccessRestrictions = rootAccess;
        physRoot.EffectiveRightsStatement = rootRights;
        physRoot.EffectiveRecordInfo = rootRecordInfo;

        foreach (var file in physRoot.Files)
        {
            SetFileEffective(file, rootAccess, rootRights, rootRecordInfo,
                fileToWholeFileRanges, fileToAssociatedRange);
        }

        foreach (var dir in physRoot.Directories)
        {
            ComputeEffectiveForDirectory(dir, rootAccess, rootRights, rootRecordInfo,
                fileToWholeFileRanges, fileToAssociatedRange);
        }

        ComputeEffectiveDerived(mets, fileToWholeFileRanges, fileToAssociatedRange);
    }

    /// <summary>
    /// Inheritance for the other typed access conditions (<see cref="ResourceBase.OtherAccessConditions"/>,
    /// issue #433), as a separate pass over the same trees. Per TYPE: a value set on a node
    /// overrides the ancestor's value for that type and the rest are inherited; a file whose
    /// physical chain is silent falls back to its logical range the same way access does.
    /// </summary>
    private static void ComputeEffectiveDerived(
        MetsFileWrapper mets,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        var physRoot = mets.PhysicalStructure!;
        var rootDerived = MergeDerived(new Dictionary<string, string>(StringComparer.Ordinal), physRoot.OtherAccessConditions);
        physRoot.EffectiveOtherAccessConditions = rootDerived;

        foreach (var range in mets.LogicalStructures)
        {
            ComputeEffectiveDerivedForLogicalRange(range, rootDerived);
        }
        foreach (var file in physRoot.Files)
        {
            SetFileEffectiveDerived(file, rootDerived, fileToWholeFileRanges, fileToAssociatedRange);
        }
        foreach (var dir in physRoot.Directories)
        {
            ComputeEffectiveDerivedForDirectory(dir, rootDerived, fileToWholeFileRanges, fileToAssociatedRange);
        }
    }

    private static void ComputeEffectiveDerivedForDirectory(
        WorkingDirectory dir,
        Dictionary<string, string> parentDerived,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        var effective = MergeDerived(parentDerived, dir.OtherAccessConditions);
        dir.InheritedOtherAccessConditions = MergeDerived(parentDerived, null);
        dir.EffectiveOtherAccessConditions = effective;
        foreach (var file in dir.Files)
        {
            SetFileEffectiveDerived(file, effective, fileToWholeFileRanges, fileToAssociatedRange);
        }
        foreach (var subDir in dir.Directories)
        {
            ComputeEffectiveDerivedForDirectory(subDir, effective, fileToWholeFileRanges, fileToAssociatedRange);
        }
    }

    private static void SetFileEffectiveDerived(
        WorkingFile file,
        Dictionary<string, string> parentDerived,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        // Per TYPE: own → physical parent → exactly-one whole-file fptr range → smLink-associated
        // range. A type the physical chain lacks (the chosen statement when only the range sets it,
        // review of #434) comes from the range even when the chain supplies other types.
        var inherited = MergeDerived(parentDerived, null);
        if (fileToWholeFileRanges.TryGetValue(file.LocalPath, out var wholeRanges) && wholeRanges.Count == 1)
        {
            foreach (var (type, value) in wholeRanges[0].EffectiveOtherAccessConditions) inherited.TryAdd(type, value);
        }
        if (fileToAssociatedRange.TryGetValue(file.LocalPath, out var assoc))
        {
            foreach (var (type, value) in assoc.EffectiveOtherAccessConditions) inherited.TryAdd(type, value);
        }
        file.InheritedOtherAccessConditions = inherited;
        file.EffectiveOtherAccessConditions = MergeDerived(inherited, file.OtherAccessConditions);
    }

    private static void ComputeEffectiveDerivedForLogicalRange(LogicalRange range, Dictionary<string, string> parentDerived)
    {
        range.InheritedOtherAccessConditions = MergeDerived(parentDerived, null);
        range.EffectiveOtherAccessConditions = MergeDerived(parentDerived, range.OtherAccessConditions);
        foreach (var child in range.Ranges)
        {
            ComputeEffectiveDerivedForLogicalRange(child, range.EffectiveOtherAccessConditions);
        }
    }

    private static Dictionary<string, string> MergeDerived(Dictionary<string, string> parent, Dictionary<string, string>? own)
    {
        var merged = new Dictionary<string, string>(parent, StringComparer.Ordinal);
        if (own != null)
        {
            foreach (var (type, value) in own)
            {
                merged[type] = value;
            }
        }
        return merged;
    }

    private static void ComputeEffectiveForDirectory(
        WorkingDirectory dir,
        List<string> parentAccess,
        Uri? parentRights,
        RecordInfo? parentRecordInfo,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        var effectiveAccess = dir.AccessRestrictions is { Count: > 0 } ? dir.AccessRestrictions : parentAccess;
        // An explicit-but-empty rights statement suppresses inheritance: effective rights is null
        // rather than the parent's value.
        var effectiveRights = dir.RightsStatement ?? (dir.RightsStatementSuppressed ? null : parentRights);
        var effectiveRecordInfo = dir.RecordInfo ?? parentRecordInfo;

        dir.InheritedAccessRestrictions = parentAccess;
        dir.EffectiveAccessRestrictions = effectiveAccess;
        dir.EffectiveRightsStatement = effectiveRights;
        dir.EffectiveRecordInfo = effectiveRecordInfo;

        foreach (var file in dir.Files)
        {
            SetFileEffective(file, effectiveAccess, effectiveRights, effectiveRecordInfo,
                fileToWholeFileRanges, fileToAssociatedRange);
        }

        foreach (var subDir in dir.Directories)
        {
            ComputeEffectiveForDirectory(subDir, effectiveAccess, effectiveRights, effectiveRecordInfo,
                fileToWholeFileRanges, fileToAssociatedRange);
        }
    }

    private static void SetFileEffective(
        WorkingFile file,
        List<string> parentAccess,
        Uri? parentRights,
        RecordInfo? parentRecordInfo,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        // Access: own → what it inherits
        file.InheritedAccessRestrictions = InheritedFileAccess(file, parentAccess, fileToWholeFileRanges, fileToAssociatedRange);
        file.EffectiveAccessRestrictions = file.AccessRestrictions is { Count: > 0 }
            ? file.AccessRestrictions
            : file.InheritedAccessRestrictions;

        // Rights: own/explicit → physical parent → exactly-one whole-file fptr range → null
        // If the div had an explicit use-and-reproduction element (even with an invalid value like "null(?)"),
        // use the file's own rights (which may be null) rather than inheriting.
        if (file.RightsStatement != null || file.RightsStatementSuppressed)
            file.EffectiveRightsStatement = file.RightsStatement;
        else if (parentRights != null)
            file.EffectiveRightsStatement = parentRights;
        else if (fileToWholeFileRanges.TryGetValue(file.LocalPath, out var wholeRangesForRights)
                 && wholeRangesForRights.Count == 1)
            file.EffectiveRightsStatement = wholeRangesForRights[0].EffectiveRightsStatement;
        else
            file.EffectiveRightsStatement = null;

        // RecordInfo: own → exactly-one whole-file logical range (effective) → smLink-associated range → physical parent
        // Logical inheritance only applies when the range actually has a non-null effective RecordInfo -
        // a null from the logical range must not override a real RecordInfo asserted by a physical ancestor.
        if (file.RecordInfo != null)
        {
            file.EffectiveRecordInfo = file.RecordInfo;
        }
        else if (fileToWholeFileRanges.TryGetValue(file.LocalPath, out var ranges) && ranges.Count == 1
                 && ranges[0].EffectiveRecordInfo != null)
        {
            // Use EffectiveRecordInfo so ranges that inherit from a parent (e.g. Goobi child sections)
            // propagate the ancestor's record info correctly.
            file.EffectiveRecordInfo = ranges[0].EffectiveRecordInfo;
        }
        else if (fileToAssociatedRange.TryGetValue(file.LocalPath, out var assocForRecord)
                 && assocForRecord.EffectiveRecordInfo != null)
        {
            // For files not in LogicalRange.Files directly (e.g. ALTO files in Goobi-style METS),
            // inherit from the logical range associated with their physical div.
            file.EffectiveRecordInfo = assocForRecord.EffectiveRecordInfo;
        }
        else
        {
            file.EffectiveRecordInfo = parentRecordInfo;
        }
    }

    /// <summary>
    /// The access a file inherits: physical parent → exactly-one whole-file fptr range →
    /// smLink-associated range → []. The physical parent always takes precedence; logical is the
    /// fallback only when the physical tree is silent.
    /// </summary>
    private static List<string> InheritedFileAccess(
        WorkingFile file,
        List<string> parentAccess,
        Dictionary<string, List<LogicalRange>> fileToWholeFileRanges,
        Dictionary<string, LogicalRange> fileToAssociatedRange)
    {
        if (parentAccess.Count > 0)
            return parentAccess;
        if (fileToWholeFileRanges.TryGetValue(file.LocalPath, out var wholeRanges)
            && wholeRanges.Count == 1
            && wholeRanges[0].EffectiveAccessRestrictions.Count > 0)
            return wholeRanges[0].EffectiveAccessRestrictions;
        if (fileToAssociatedRange.TryGetValue(file.LocalPath, out var associated)
            && associated.EffectiveAccessRestrictions.Count > 0)
            return associated.EffectiveAccessRestrictions;
        return [];
    }

    private static void ComputeEffectiveForLogicalRange(
        LogicalRange range,
        List<string> parentEffectiveAccess,
        Uri? parentEffectiveRights,
        RecordInfo? parentEffectiveRecordInfo = null)
    {
        range.InheritedAccessRestrictions = parentEffectiveAccess;
        range.EffectiveAccessRestrictions = range.AccessRestrictions is { Count: > 0 }
            ? range.AccessRestrictions
            : parentEffectiveAccess;
        range.EffectiveRightsStatement = range.RightsStatement ?? parentEffectiveRights;
        range.EffectiveRecordInfo = range.RecordInfo ?? parentEffectiveRecordInfo;

        foreach (var child in range.Ranges)
        {
            ComputeEffectiveForLogicalRange(child, range.EffectiveAccessRestrictions, range.EffectiveRightsStatement, range.EffectiveRecordInfo);
        }
    }

}

internal static class ParserX
{
    private const string FileId = "FILEID";
    
    public static string GetRequiredFileId(this XElement fptr)
    {
        return fptr.Attribute(FileId)!.Value;
    }
    
    public static string? GetFileId(this XElement fptr)
    {
        return fptr.Attribute(FileId)?.Value;
    }
}
