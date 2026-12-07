using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Utils;
using DigitalPreservation.XmlGen.Premis.V3;
using System.Xml;
using System.Xml.Serialization;
using File = DigitalPreservation.XmlGen.Premis.V3.File;

namespace DigitalPreservation.Mets;

public class PremisManager
{
    private const string Pronom = "PRONOM";
    private const string Sha256 = "SHA256";

    public FileFormatMetadata? Read(PremisComplexType premis)
    {
        var file = premis.Object.FirstOrDefault(po => po is File);
        return file == null ? null : Read((File)file);
    }

    public FileFormatMetadata Read(File file)
    {
        var premisFile = new FileFormatMetadata { Source = "METS" };
        var objectCharacteristics = file.ObjectCharacteristics.FirstOrDefault();

        var fixity = objectCharacteristics?.Fixity?.FirstOrDefault(f => f.MessageDigestAlgorithm.Value?.ToUpperInvariant() == Sha256);
        if (fixity != null)
        {
            premisFile.Digest = fixity.MessageDigest;
            premisFile.DigestOriginator = fixity.MessageDigestOriginator?.Value;
        }

        if (objectCharacteristics?.Size is > 0)
        {
            premisFile.Size = objectCharacteristics.Size;
        }
        var pronomFormat = objectCharacteristics?.Format.FirstOrDefault(
            f => f.FormatRegistry.FirstOrDefault(
                fr => fr.FormatRegistryName.Value == Pronom) != null);

        if (pronomFormat != null)
        {
            // A format patched with a PRONOM key only has a registry but no designation
            premisFile.FormatName = pronomFormat.FormatDesignation?.FormatName?.Value;
        }
        var registry = pronomFormat?.FormatRegistry.FirstOrDefault(fr => fr.FormatRegistryName.Value == Pronom);
        if (registry != null)
        {
            premisFile.PronomKey = registry.FormatRegistryKey.Value;
        }

        if (file.OriginalName?.Value != null)
        {
            premisFile.OriginalName = file.OriginalName.Value;
        }

        var storage = file.Storage?.SingleOrDefault(
            s => s.StorageMedium.FirstOrDefault(sm => sm.Value == Constants.MetsCreatorAgent) != null);
        if (storage != null)
        {
            premisFile.StorageLocation = new Uri(storage.ContentLocation.ContentLocationValue);
        }
        return premisFile;

    }

    public PremisComplexType Create(FileFormatMetadata premisFile)
    {
        var premis = new PremisComplexType();
        var file = new File();
        premis.Object.Add(file);
        var objectCharacteristics = new ObjectCharacteristicsComplexType();
        file.ObjectCharacteristics.Add(objectCharacteristics);

        if (premisFile.Digest.HasText())
        {
            var fixity = new FixityComplexType
            {
                MessageDigestAlgorithm = new MessageDigestAlgorithm { Value = Sha256 },
                MessageDigest = premisFile.Digest,
                MessageDigestOriginator = Originator(premisFile.DigestOriginator)
            };
            objectCharacteristics.Fixity.Add(fixity);
        }

        if (premisFile.Size is > 0)
        {
            objectCharacteristics.Size = premisFile.Size;
        }

        if (premisFile.PronomKey.HasText())
        {
            var format = new FormatComplexType
            {
                FormatDesignation = new FormatDesignationComplexType
                {
                    FormatName = new FormatName { Value = premisFile.FormatName }
                }
            };
            var registry = new FormatRegistryComplexType
            {
                FormatRegistryName = new FormatRegistryName { Value = Pronom },
                FormatRegistryKey = new FormatRegistryKey { Value = premisFile.PronomKey }
            };
            format.FormatRegistry.Add(registry);
            objectCharacteristics.Format.Add(format);
        }

        if (premisFile.OriginalName.HasText())
        {
            file.OriginalName = new OriginalNameComplexType
            {
                Value = premisFile.OriginalName
            };
        }

        if (premisFile.StorageLocation != null)
        {
            var storageComplexType = new StorageComplexType();
            storageComplexType.StorageMedium.Add(new StorageMedium { Value = Constants.MetsCreatorAgent });
            storageComplexType.ContentLocation = new ContentLocationComplexType
            {
                ContentLocationType = new ContentLocationType { Value = "uri" },
                ContentLocationValue = premisFile.StorageLocation.OriginalString
            };
            file.Storage.Add(storageComplexType);
        }

        return premis;
    }

    public void Patch(PremisComplexType premis, FileFormatMetadata premisFile) //, ExifMetadata? exifMetadata = null
    {
        // This is not just the same as Create because it shouldn't touch any fields existing
        // in the premis:file already, other than those supplied
        if (premis.Object.FirstOrDefault(po => po is File) is not File file)
        {
            file = new File();
            premis.Object.Add(file);
        }

        var objectCharacteristics = file.ObjectCharacteristics.FirstOrDefault();
        if (objectCharacteristics == null)
        {
            objectCharacteristics = new ObjectCharacteristicsComplexType();
            file.ObjectCharacteristics.Add(objectCharacteristics);
        }

        if (premisFile.Digest.HasText())
        {
            PatchFixity(objectCharacteristics, premisFile);
        }

        if (premisFile.Size is > 0)
        {
            objectCharacteristics.Size = premisFile.Size;
        }

        if (premisFile.PronomKey.HasText())
        {
            var pronomFormat = EnsurePronomFormat(objectCharacteristics);
            var registry = pronomFormat.FormatRegistry.FirstOrDefault(fr => fr.FormatRegistryName.Value == Pronom);
            if (registry == null)
            {
                registry = new FormatRegistryComplexType
                {
                    FormatRegistryName = new FormatRegistryName { Value = Pronom }
                };
                pronomFormat.FormatRegistry.Add(registry);
            }
            registry.FormatRegistryKey = new FormatRegistryKey { Value = premisFile.PronomKey };
        }

        if (premisFile.FormatName.HasText())
        {
            var pronomFormat = EnsurePronomFormat(objectCharacteristics);
            pronomFormat.FormatDesignation = new FormatDesignationComplexType
            {
                FormatName = new FormatName { Value = premisFile.FormatName }
            };
        }

        if (premisFile.OriginalName.HasText())
        {
            file.OriginalName = new OriginalNameComplexType
            {
                Value = premisFile.OriginalName
            };
        }

        if (premisFile.StorageLocation != null)
        {
            var contentLocation = EnsureContentLocation(file);
            contentLocation.ContentLocationType = new ContentLocationType { Value = "uri" };
            contentLocation.ContentLocationValue = premisFile.StorageLocation.OriginalString;
        }
    }

    private ContentLocationComplexType EnsureContentLocation(File file)
    {
        var thisStorage = file.Storage.FirstOrDefault(
            s => s.StorageMedium.FirstOrDefault(sm => sm.Value == Constants.MetsCreatorAgent) != null);
        if (thisStorage == null)
        {
            thisStorage = new StorageComplexType();
            thisStorage.StorageMedium.Add(new StorageMedium { Value = Constants.MetsCreatorAgent });
            file.Storage.Add(thisStorage);
        }

        var contentLocation = thisStorage.ContentLocation;
        if (contentLocation == null)
        {
            contentLocation = new ContentLocationComplexType();
            thisStorage.ContentLocation = contentLocation;
        }
        return contentLocation;
    }

    private static FormatComplexType EnsurePronomFormat(ObjectCharacteristicsComplexType objectCharacteristics)
    {
        var pronomFormat = objectCharacteristics.Format.FirstOrDefault(
            f => f.FormatRegistry.FirstOrDefault(
                fr => fr.FormatRegistryName.Value == Pronom) != null);
        if (pronomFormat == null)
        {
            pronomFormat = new FormatComplexType();
            objectCharacteristics.Format.Add(pronomFormat);
        }

        return pronomFormat;
    }

    public static string Serialise(PremisComplexType premis)
    {
        var serializer = new XmlSerializer(typeof(PremisComplexType));
        var sw = new StringWriter();
        serializer.Serialize(sw, premis, GetXmlSerializerNameSpaces());
        return sw.ToString();
    }

    public static XmlElement? GetXmlElement(PremisComplexType premis, bool fileElement)
    {
        var serializer = new XmlSerializer(typeof(PremisComplexType));
        var doc = new XmlDocument();
        using (var xw = doc.CreateNavigator()!.AppendChild())
        {
            serializer.Serialize(xw, premis, GetXmlSerializerNameSpaces());
        }
        if (fileElement)
        {
            return doc.DocumentElement?.FirstChild as XmlElement;
        }
        return doc.DocumentElement;
    }

    private static XmlSerializerNamespaces GetXmlSerializerNameSpaces()
    {
        var namespaces = new XmlSerializerNamespaces();
        namespaces.Add("premis", Constants.PremisNamespace);
        namespaces.Add("xsi", "http://www.w3.org/2001/XMLSchema-instance");

        return namespaces;
    }

    /// <summary>The SHA-256 fixity, created if there is none, set to <paramref name="premisFile"/>'s digest.</summary>
    private static void PatchFixity(ObjectCharacteristicsComplexType objectCharacteristics, FileFormatMetadata premisFile)
    {
        var fixity = objectCharacteristics.Fixity.FirstOrDefault(f =>
            f.MessageDigestAlgorithm.Value?.ToUpperInvariant() == Sha256);
        if (fixity == null)
        {
            fixity = new FixityComplexType
            {
                MessageDigestAlgorithm = new MessageDigestAlgorithm { Value = Sha256 }
            };
            objectCharacteristics.Fixity.Add(fixity);
        }

        // Which digests the file had (#492). A new digest drops an originator recorded for the old
        // one. An unchanged digest keeps the sources recorded before and adds any new ones (#528
        // review): a file re-added from an export must not lose its BagIt declaration.
        var digestChanged = fixity.MessageDigest != premisFile.Digest;
        fixity.MessageDigest = premisFile.Digest;
        if (premisFile.DigestOriginator.HasText())
        {
            var originator = digestChanged
                ? premisFile.DigestOriginator
                : DigestSources.Merge(fixity.MessageDigestOriginator?.Value, premisFile.DigestOriginator);
            fixity.MessageDigestOriginator = Originator(originator);
        }
        else if (digestChanged)
        {
            fixity.MessageDigestOriginator = null;
        }
    }

    private static MessageDigestOriginator? Originator(string? description) =>
        description.HasText() ? new MessageDigestOriginator { Value = description } : null;
}
