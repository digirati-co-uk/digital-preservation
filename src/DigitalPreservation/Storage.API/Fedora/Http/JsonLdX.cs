using System.Text.Json;
using System.Text.Json.Nodes;

namespace Storage.API.Fedora.Http;

public static class JsonLdX
{
    public static bool HasType(this JsonElement element, string type)
    {
        if (element.TryGetProperty("@type", out JsonElement typeList) &&
            typeList.EnumerateArray().Any(t => t.GetString() == type))
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// The properties FedoraClient reads, by full IRI, and the term Fedora 6.5.1's compacted JSON-LD
    /// uses for each. The response models and the code that reads containment are written against
    /// those terms.
    /// </summary>
    private static readonly Dictionary<string, string> TermsByIri = new()
    {
        ["http://purl.org/dc/elements/1.1/title"] = "title",
        ["http://fedora.info/definitions/v4/repository#created"] = "created",
        ["http://fedora.info/definitions/v4/repository#createdBy"] = "createdBy",
        ["http://fedora.info/definitions/v4/repository#lastModified"] = "lastModified",
        ["http://fedora.info/definitions/v4/repository#lastModifiedBy"] = "lastModifiedBy",
        ["http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#filename"] = "filename",
        ["http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#hasMimeType"] = "hasMimeType",
        ["http://www.loc.gov/premis/rdf/v1#hasSize"] = "hasSize",
        ["http://www.loc.gov/premis/rdf/v1#hasMessageDigest"] = "hasMessageDigest",
        ["http://www.w3.org/ns/ldp#contains"] = "contains",
    };

    /// <summary>
    /// Parses a compacted JSON-LD response from Fedora into the shape Fedora 6.5.1 gives, whichever
    /// version sent it (#452).
    /// <para>
    /// 6.5.1's @context defines a term for each property, so values are plain: <c>"title": "x"</c>,
    /// <c>"contains": ["uri"]</c>. Fedora 7.0.0's @context has prefixes only, even when the compacted
    /// profile is asked for, so the same values arrive as <c>"dc:title": "x"</c>,
    /// <c>"ldp:contains": [{"@id": "uri"}]</c> and <c>"fedora:created": {"@value": "…", "@type": "…"}</c>.
    /// </para>
    /// <para>
    /// Here a prefixed key whose IRI, resolved through the document's own @context, is one of
    /// <see cref="TermsByIri"/> is renamed to its term, and value objects are unwrapped:
    /// <c>{"@value": v}</c> becomes v, and a reference <c>{"@id": "uri"}</c> becomes "uri". Anything
    /// else, including 6.5.1's own output, passes through unchanged.
    /// </para>
    /// </summary>
    public static JsonDocument ParseFedoraJsonLd(string json)
    {
        var root = JsonNode.Parse(json);
        if (root is not JsonObject rootObject)
        {
            return JsonDocument.Parse(json);
        }
        var prefixes = new Dictionary<string, string>();
        if (rootObject["@context"] is JsonObject context)
        {
            foreach (var (prefix, value) in context)
            {
                if (value is JsonValue v && v.TryGetValue(out string? iri))
                {
                    prefixes[prefix] = iri;
                }
            }
        }
        if (prefixes.Count == 0)
        {
            // 6.5.1, or no context at all: nothing to rename.
            return JsonDocument.Parse(json);
        }
        var normalised = Normalise(rootObject, prefixes, isNode: true);
        return JsonDocument.Parse(normalised!.ToJsonString());
    }

    public static async Task<JsonDocument> ParseFedoraJsonLdAsync(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return ParseFedoraJsonLd(await reader.ReadToEndAsync());
    }

    private static JsonNode? Normalise(JsonNode? node, Dictionary<string, string> prefixes, bool isNode)
    {
        switch (node)
        {
            case JsonArray array:
                return new JsonArray(array.Select(item => Normalise(item, prefixes, isNode)).ToArray());

            case JsonObject obj:
                if (!isNode)
                {
                    // A value object or a reference, as the value of a property.
                    if (obj.TryGetPropertyValue("@value", out var value))
                    {
                        return value?.DeepClone();
                    }
                    if (obj.Count == 1 && obj.TryGetPropertyValue("@id", out var id))
                    {
                        return id?.DeepClone();
                    }
                }
                var result = new JsonObject();
                foreach (var (key, value) in obj)
                {
                    if (key == "@context")
                    {
                        result[key] = value?.DeepClone();
                        continue;
                    }
                    var newKey = TermFor(key, prefixes, obj) ?? key;
                    // @graph holds nodes; every other property holds values.
                    result[newKey] = Normalise(value, prefixes, isNode: key == "@graph");
                }
                return result;

            default:
                return node?.DeepClone();
        }
    }

    private static string? TermFor(string key, Dictionary<string, string> prefixes, JsonObject obj)
    {
        if (key.StartsWith('@'))
        {
            return null;
        }
        var colon = key.IndexOf(':');
        if (colon <= 0 || !prefixes.TryGetValue(key[..colon], out var ns))
        {
            return null;
        }
        if (!TermsByIri.TryGetValue(ns + key[(colon + 1)..], out var term))
        {
            return null;
        }
        // Never overwrite a property that is already there under the term itself.
        return obj.ContainsKey(term) ? null : term;
    }
}
