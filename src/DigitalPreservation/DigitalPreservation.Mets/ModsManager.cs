using System.Xml;
using System.Xml.Serialization;
using DigitalPreservation.Common.Model.Transit.Extensions;
using DigitalPreservation.Utils;
using DigitalPreservation.XmlGen.Mets;
using DigitalPreservation.XmlGen.Mods.V3;

namespace DigitalPreservation.Mets;


public static class ModsManager
{
    private static readonly XmlSerializerNamespaces Namespaces;
    
    static ModsManager()
    {
        Namespaces = new XmlSerializerNamespaces();
        Namespaces.Add("mods", "http://www.loc.gov/mods/v3");
        Namespaces.Add("xlink", "http://www.w3.org/1999/xlink");
    }
    
    public static ModsDefinition CreateRootMods(string name, string? language = null)
    {
        var modsDefinition = new ModsDefinition();
        var titleInfoDefinition = new TitleInfoDefinition();
        titleInfoDefinition.Title.Add(new StringPlusLanguage{ Value = name, Lang = language });
        modsDefinition.TitleInfo.Add(titleInfoDefinition);
        return modsDefinition;
    }

    
    public static List<string> GetAccessConditions(this ModsDefinition modsDefinition, string? type = null)
    {
        var result = new List<string>();
        foreach (var accessCondition in modsDefinition.AccessCondition)
        {
            // An empty <mods:accessCondition/> deserialises with null Text.
            if ((type == null || accessCondition.Type == type) && accessCondition.Text is { Length: > 0 })
            {
                result.Add(accessCondition.Text[0]);
            }
        }
        return result;
    }
    
    public static void RemoveAccessConditions(this ModsDefinition modsDefinition, string? type = null)
    {
        foreach (var accessCondition in modsDefinition.AccessCondition.ToList())
        {
            if (type == null || accessCondition.Type == type)
            {
                modsDefinition.AccessCondition.Remove(accessCondition);
            }
        }
    }
    
    
    public static void AddAccessCondition(this ModsDefinition modsDefinition, string accessCondition, string type)
    {
        var accessConditionDefinition = new AccessConditionDefinition
        {
            Text = [accessCondition],
            Type = type
        };
        modsDefinition.AccessCondition.Add(accessConditionDefinition);
    }


    public static RecordInfo? GetRecordInfo(this ModsDefinition modsDefinition)
    {
        RecordInfo? recordInfo = null;
        // This will handle multiple RecordInfo elements, if we ever find any
        foreach (var recordInfoDefinition in modsDefinition.RecordInfo)
        {
            foreach (var recordIdentifierDefinition in recordInfoDefinition.RecordIdentifier)
            {
                recordInfo ??= new RecordInfo();
                recordInfo.RecordIdentifiers.Add(new RecordIdentifier
                {
                    Source =  recordIdentifierDefinition.Source,
                    Value = recordIdentifierDefinition.Value
                });
            }
        }
        return recordInfo;
    }
    
    
    public static void SetTitle(this ModsDefinition modsDefinition, string name, string? language = null)
    {
        modsDefinition.TitleInfo.Clear();
        var titleInfo = new TitleInfoDefinition();
        titleInfo.Title.Add(new StringPlusLanguage { Value = name, Lang = language });
        modsDefinition.TitleInfo.Add(titleInfo);
    }

    /// <summary>
    /// Replaces the extents a person entered (issue #508): the <c>supplied="yes"</c> extents in
    /// seconds and pixels, which this platform writes, and nothing else in physicalDescription. A
    /// physicalDescription left empty is removed.
    /// </summary>
    public static void SetEnteredExtent(this ModsDefinition modsDefinition, DigitalPreservation.Common.Model.Transit.EnteredExtent? entered)
    {
        string[] ours =
        [
            DigitalPreservation.Common.Model.Transit.EnteredExtent.SecondsUnit,
            DigitalPreservation.Common.Model.Transit.EnteredExtent.WidthUnit,
            DigitalPreservation.Common.Model.Transit.EnteredExtent.HeightUnit
        ];
        foreach (var description in modsDefinition.PhysicalDescription.ToList())
        {
            var mine = description.Extent.Where(e => e.Supplied == Yes.Yes && ours.Contains(e.Unit)).ToList();
            if (mine.Count == 0)
            {
                continue;   // someone else's physicalDescription: left exactly as it is
            }
            foreach (var extent in mine)
            {
                description.Extent.Remove(extent);
            }
            if (description.Extent.Count == 0 && description.Form.Count == 0 && description.ReformattingQuality.Count == 0
                && description.InternetMediaType.Count == 0 && description.DigitalOrigin.Count == 0 && description.Note.Count == 0
                && description.DisplayLabel is null)
            {
                modsDefinition.PhysicalDescription.Remove(description);
            }
        }
        if (entered is null || entered.IsEmpty)
        {
            return;
        }

        // A physicalDescription of our own, never someone else's: otherwise clearing ours later
        // would empty theirs.
        var target = new PhysicalDescriptionDefinition();
        modsDefinition.PhysicalDescription.Add(target);
        void Add(string unit, string value) =>
            target.Extent.Add(new Extent { Unit = unit, Supplied = Yes.Yes, Value = value });
        if (entered.Duration is { } duration)
            Add(ours[0], duration.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        if (entered.PixelWidth is { } width)
            Add(ours[1], width.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (entered.PixelHeight is { } height)
            Add(ours[2], height.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    public static void SetRecordInfo(this ModsDefinition modsDefinition, RecordInfo recordInfo)
    {
        modsDefinition.RecordInfo.Clear();
        foreach (var recordIdentifier in recordInfo.RecordIdentifiers)
        {
            if (modsDefinition.RecordInfo.Count == 0)
            {
                modsDefinition.RecordInfo.Add(new RecordInfoDefinition());
            }
            modsDefinition.RecordInfo[0].RecordIdentifier.Add(new RecordIdentifierDefinition()
            {
                Source =  recordIdentifier.Source,
                Value = recordIdentifier.Value
            });
        }
    }
    
    public static XmlElement? GetXmlElement(ModsDefinition modsDefinition)
    {
        var serializer = new XmlSerializer(typeof(ModsDefinition));
        var doc = new XmlDocument();
        using (var xw = doc.CreateNavigator()!.AppendChild()) {
            serializer.Serialize(xw, modsDefinition, Namespaces);
        }
        return doc.DocumentElement;
    }

    public static ModsDefinition? GetModsForDmdId(DigitalPreservation.XmlGen.Mets.Mets mets, string dmdId, bool createDmd = false)
    {
        var dmd = mets.DmdSec.FirstOrDefault(x => x.Id == dmdId);
        if (dmd == null && createDmd)
        {
            dmd = new MdSecType
            {
                Id = dmdId,
                MdWrap = MakeDmdMdWrapForMods(new ModsDefinition())
            };
            mets.DmdSec.Add(dmd);
        }

        if (dmd == null)
        {
            return null;
        }
        
        if (dmd.MdWrap is { Mdtype: MdSecTypeMdWrapMdtype.Mods })
        {
            var modsXml = dmd.MdWrap.XmlData.Any?.FirstOrDefault();
            if (modsXml != null)
            {
                var serializer = new XmlSerializer(typeof(ModsDefinition));
                using var xmlNodeReader = new XmlNodeReader(modsXml);
                var des = serializer.Deserialize(xmlNodeReader);
                return des as ModsDefinition;
            }
        }

        return null;
    }

    /// <summary>
    /// The MODS for a div. When the div's DMDID is a genuine multi-token reference, the FIRST
    /// dmdSec a token resolves is treated as the div's editable MODS record; the platform only
    /// ever writes one descriptive record per div, so any further referenced dmdSecs are
    /// third-party content that read/write operations deliberately leave untouched.
    /// </summary>
    /// <param name="localPath">
    /// The div's deposit-relative path, where it has one. A dmdSec created for a physical div is
    /// identified from this path rather than from the div's ID, so a legacy raw-ID div gets a
    /// valid encoded DMD_ id instead of a second invalid one (issue #188). Null for logical divs,
    /// whose own client-supplied (NCName-validated) ID is used as the stem, and for a physical div
    /// whose path could not be resolved, which gets a minted ID rather than one derived from an
    /// identifier it would have to be read out of.
    /// </param>
    public static ModsDefinition? GetModsForDiv(DigitalPreservation.XmlGen.Mets.Mets mets, DivType div,
        bool createDmd = false, string? localPath = null)
    {
        if (div.Dmdid.Count == 0 && createDmd)
        {
            // There is no DMDID on this div
            div.Dmdid.Add(MintDmdId(mets, div, localPath));
        }
        // Resolve the DMDID tokens to the actual dmdSec where one exists; the id used for
        // lazy creation is the joined legacy form only when no dmdSec resolves (see IdRefs).
        var dmd = IdRefs.ResolveSingle(div.Dmdid, id => mets.DmdSec.FirstOrDefault(x => x.Id == id));
        return GetModsForDmdId(mets, dmd?.Id ?? IdRefs.Joined(div.Dmdid), createDmd);
    }

    
    /// <summary>
    /// A dmdSec ID for a div that has no DMDID yet.
    /// </summary>
    /// <remarks>
    /// A path gives a stable, meaningful ID. Failing that the div's own ID is used as a stem,
    /// which is not the same as reading meaning out of it: the whole ID is carried through and
    /// nothing is parsed from it. It is encoded on the way, so a legacy div whose ID contains a
    /// slash or a space yields a VALID new dmdSec ID rather than a second invalid one - encoding
    /// is a no-op for the NCName-validated IDs a client supplies for logical ranges.
    /// </remarks>
    private static string MintDmdId(
        DigitalPreservation.XmlGen.Mets.Mets mets, DivType div, string? localPath)
    {
        if (localPath != null)
        {
            return MetsIds.Dmd(localPath);
        }
        return div.Id.HasText() ? MetsIds.DmdFromDivId(div.Id) : UnusedDmdId(mets);
    }

    /// <summary>
    /// A dmdSec ID for a div that offers nothing to derive one from: a logical div with no ID
    /// of its own, which third-party structMaps use freely and which the parser reports as an
    /// empty ID. Deriving from the absent ID yields the bare prefix <c>DMD_</c> for EVERY such
    /// div, so they would all share one section and each save would overwrite the previous
    /// div's metadata. A dmdSec ID is ours to choose - unlike a div ID, which belongs to the
    /// client and is never rewritten - so an unused one is minted instead.
    /// </summary>
    private static string UnusedDmdId(DigitalPreservation.XmlGen.Mets.Mets mets)
    {
        // Each caller creates its dmdSec before the next one asks, so the count is enough to
        // make progress; the loop covers a document that already contains these IDs.
        var suffix = 1;
        string candidate;
        do
        {
            candidate = $"{Constants.DmdIdPrefix}ANON_{suffix++}";
        }
        while (mets.DmdSec.Any(dmdSec => dmdSec.Id == candidate));
        return candidate;
    }

    /// <summary>
    /// Write the div's MODS record - the same single dmdSec <see cref="GetModsForDiv"/>
    /// resolves; other dmdSecs a genuine multi-token DMDID references are never mutated.
    /// </summary>
    public static void SetModsForDiv(DigitalPreservation.XmlGen.Mets.Mets mets, DivType div, ModsDefinition mods)
    {
        var dmd = IdRefs.ResolveSingle(div.Dmdid, id => mets.DmdSec.FirstOrDefault(x => x.Id == id));
        var normalised = dmd?.Id ?? IdRefs.Joined(div.Dmdid);

        // If clearing the last piece of metadata has left the MODS carrying nothing,
        // don't write an empty <mods/> shell wrapped in a redundant dmdSec — prune it.
        // Only do so when it is safe: the dmdSec must wrap MODS and nothing else.
        if (mods.IsEmpty() && TryRemoveRedundantDmd(mets, div, dmd))
        {
            return;
        }

        SetModsForDmdId(mets, normalised, mods);
    }

    /// <summary>
    /// Removes the resolved dmdSec together with the div's DMDID reference to it, but ONLY
    /// when it is safe: the dmdSec must carry nothing beyond the MODS we are clearing — no
    /// external mdRef, no admin links and no other identifying attributes. Only the reference
    /// to THIS dmdSec is dropped: a div with a genuine multi-token DMDID keeps its other
    /// references (and their dmdSecs) intact. Returns <c>true</c> if the dmdSec was removed
    /// (or there was nothing to remove), <c>false</c> if it had to be kept because it
    /// still carries other information.
    /// </summary>
    private static bool TryRemoveRedundantDmd(DigitalPreservation.XmlGen.Mets.Mets mets, DivType div, MdSecType? dmd)
    {
        if (dmd != null)
        {
            if (!DmdSecWrapsOnlyMods(dmd))
            {
                // The dmdSec carries information beyond the MODS we are clearing; leave it intact.
                return false;
            }

            // Parity with the deletion sites' shared-section guard: a dmdSec that another
            // div or file still references is genuinely shared, so clearing THIS div's MODS
            // drops only this div's reference and leaves the section (and its other
            // referrers) untouched.
            if (!MetsManager.CollectSectionReferences(mets, [div], null).Contains(dmd.Id))
            {
                mets.DmdSec.Remove(dmd);
            }
            IdRefs.RemoveReference(div.Dmdid, dmd.Id);

            SweepDanglingDmdTokens(mets, div);
        }
        else
        {
            // Nothing resolved at all: every token dangles, so clearing them is cleanup
            // (and a no-op if DMDID was never set).
            div.Dmdid.Clear();
        }
        return true;
    }

    /// <summary>
    /// Drop the DMDID tokens left over after a reference was removed that no longer name
    /// anything, leaving any that still do.
    /// </summary>
    /// <remarks>
    /// The tokens have to be judged the way <see cref="IdRefs"/> resolves them, not one at a
    /// time against <c>dmdSec.Id</c>. A legacy space-containing dmdSec ID arrives from the
    /// XmlSerializer as SEVERAL tokens, none of which equals any dmdSec ID on its own, so a
    /// verbatim per-token test reads one live reference as several dangling ones and strips
    /// it — silently costing the div its descriptive record while orphaning the section
    /// (issue #217). So: if the joined form names a real dmdSec, the tokens are one reference
    /// and all of them stay; only a genuine multi-token list is pruned token by token.
    /// </remarks>
    private static void SweepDanglingDmdTokens(DigitalPreservation.XmlGen.Mets.Mets mets, DivType div)
    {
        var live = LiveTokenIndexes(mets, div.Dmdid);
        for (var i = div.Dmdid.Count - 1; i >= 0; i--)
        {
            if (!live.Contains(i))
            {
                div.Dmdid.RemoveAt(i);
            }
        }
    }

    /// <summary>
    /// The positions in a DMDID token collection that take part in a reference to a dmdSec that
    /// exists — either a token naming one on its own, or a RUN of consecutive tokens whose
    /// joined form does, which is how a legacy space-containing ID arrives.
    /// </summary>
    /// <remarks>
    /// Testing the collection as a whole is not enough. A div can mix one genuine single-token
    /// reference with one legacy multi-token reference — <c>["DMD_valid", "DMD_legacy/my",
    /// "file.pdf"]</c> — where joining ALL of them matches nothing, so an all-or-nothing check
    /// falls through to per-token pruning and strips the legacy pair, orphaning its dmdSec. Runs
    /// are therefore matched longest-first, so the legacy ID wins over its own fragments.
    /// </remarks>
    private static HashSet<int> LiveTokenIndexes(
        DigitalPreservation.XmlGen.Mets.Mets mets, System.Collections.ObjectModel.Collection<string> tokens)
    {
        var live = new HashSet<int>();
        var ids = mets.DmdSec.Select(dmdSec => dmdSec.Id).Where(id => id != null).ToHashSet(StringComparer.Ordinal);

        for (var length = tokens.Count; length >= 1; length--)
        {
            for (var start = 0; start + length <= tokens.Count; start++)
            {
                if (Enumerable.Range(start, length).Any(live.Contains))
                {
                    continue;
                }
                if (ids.Contains(IdRefs.Joined(tokens.Skip(start).Take(length))))
                {
                    live.UnionWith(Enumerable.Range(start, length));
                }
            }
        }

        return live;
    }

    /// <summary>
    /// True when the dmdSec is just a wrapper around MODS, with no external reference,
    /// administrative links, group/status markers or extension attributes that would be
    /// lost if the section were removed.
    /// </summary>
    private static bool DmdSecWrapsOnlyMods(MdSecType dmd)
    {
        return dmd.MdRef == null
               && string.IsNullOrEmpty(dmd.Groupid)
               && string.IsNullOrEmpty(dmd.Status)
               && dmd.Admid.Count == 0
               && dmd.AnyAttribute.Count == 0;
    }

    /// <summary>
    /// True when a MODS record carries no information at all: every repeatable element
    /// collection is empty and none of the identifying/version attributes are set.
    /// Used to decide whether a dmdSec has become redundant after metadata is cleared.
    /// </summary>
    public static bool IsEmpty(this ModsDefinition mods)
    {
        return mods.Abstract.Count == 0
               && mods.AccessCondition.Count == 0
               && mods.Classification.Count == 0
               && mods.Extension.Count == 0
               && mods.Genre.Count == 0
               && mods.Identifier.Count == 0
               && mods.Language.Count == 0
               && mods.Location.Count == 0
               && mods.Name.Count == 0
               && mods.Note.Count == 0
               && mods.OriginInfo.Count == 0
               && mods.Part.Count == 0
               && mods.PhysicalDescription.Count == 0
               && mods.RecordInfo.Count == 0
               && mods.RelatedItem.Count == 0
               && mods.Subject.Count == 0
               && mods.TableOfContents.Count == 0
               && mods.TargetAudience.Count == 0
               && mods.TitleInfo.Count == 0
               && mods.TypeOfResource.Count == 0
               && string.IsNullOrEmpty(mods.Id)
               && string.IsNullOrEmpty(mods.Idref)
               && mods.Version == null;
    }

    private static void SetModsForDmdId(DigitalPreservation.XmlGen.Mets.Mets mets, string dmdId, ModsDefinition mods)
    {
        var dmd = mets.DmdSec.Single(x => x.Id == dmdId)!;
        dmd.MdWrap = MakeDmdMdWrapForMods(mods);
    }

    private static MdSecTypeMdWrap MakeDmdMdWrapForMods(ModsDefinition mods)
    {
        return new MdSecTypeMdWrap
        {
            Mdtype = MdSecTypeMdWrapMdtype.Mods,
            XmlData = new MdSecTypeMdWrapXmlData
            {
                Any = { GetXmlElement(mods) }
            }
        };
    }
}