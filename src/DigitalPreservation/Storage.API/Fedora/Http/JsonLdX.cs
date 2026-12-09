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

    // S5332 ("http is insecure"): these are RDF namespace IRIs, compared as strings and never fetched.
#pragma warning disable S5332
    private const string FedoraNs = "http://fedora.info/definitions/v4/repository#";
    private const string LdpNs = "http://www.w3.org/ns/ldp#";

    /// <summary>
    /// The properties FedoraClient reads, by full IRI, and the term Fedora 6.5.1's compacted JSON-LD
    /// uses for each. The response models and the code that reads containment are written against
    /// those terms.
    /// </summary>
    private static readonly Dictionary<string, string> TermsByIri = new()
    {
        ["http://purl.org/dc/elements/1.1/title"] = "title",
        [FedoraNs + "created"] = "created",
        [FedoraNs + "createdBy"] = "createdBy",
        [FedoraNs + "lastModified"] = "lastModified",
        [FedoraNs + "lastModifiedBy"] = "lastModifiedBy",
        ["http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#filename"] = "filename",
        ["http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#hasMimeType"] = "hasMimeType",
        ["http://www.loc.gov/premis/rdf/v1#hasSize"] = "hasSize",
        ["http://www.loc.gov/premis/rdf/v1#hasMessageDigest"] = "hasMessageDigest",
        [LdpNs + "contains"] = "contains",
    };
#pragma warning restore S5332

    private static readonly HashSet<string> Terms = [..TermsByIri.Values];

    /// <summary>
    /// The @type values the code compares are written with these prefixes (<c>fedora:Binary</c>,
    /// <c>fedora:Container</c>, <c>fedora:RepositoryRoot</c>), whatever the response calls them.
    /// </summary>
    private static readonly (string Prefix, string Ns)[] TypePrefixes = [("fedora", FedoraNs), ("ldp", LdpNs)];

    /// <summary>
    /// Parses a compacted JSON-LD response from Fedora into the shape Fedora 6.5.1 gives, from any
    /// compaction of the same RDF (#452, #545).
    /// <para>
    /// The same RDF can be compacted in many ways, and the @context decides which. 6.5.1 defines a
    /// term for each property (<c>"title": "x"</c>, <c>"contains": ["uri"]</c>). 7.0.0 has prefixes
    /// only (<c>"dc:title": "x"</c>, <c>"ldp:contains": [{"@id": "uri"}]</c>,
    /// <c>"fedora:created": {"@value": "…", "@type": "…"}</c>). A later release could define other
    /// terms again, which wouldn't count as a breaking change.
    /// </para>
    /// <para>
    /// So every key is resolved to its full IRI through the response's own @context, whether it is a
    /// term the context defines (<c>"size": {"@id": "premis:hasSize"}</c>, or the string form), a
    /// prefixed name, or a full IRI. A key whose IRI is one of <see cref="TermsByIri"/> becomes its
    /// 6.5.1 term, and value objects are unwrapped: <c>{"@value": v}</c> becomes v, and a reference
    /// <c>{"@id": "uri"}</c> becomes "uri". @type values in Fedora's and LDP's namespaces are written
    /// as <c>fedora:…</c> and <c>ldp:…</c>.
    /// </para>
    /// <para>
    /// A response that is already in that shape, which includes all of 6.5.1's, is parsed as it is
    /// and not rebuilt.
    /// </para>
    /// <para>
    /// A shape that can't be read fails here, with <see cref="FedoraJsonLdShapeException"/>, rather
    /// than as an empty field later:
    /// <list type="bullet">
    /// <item>an @context that would need fetching (a URL, or an array containing one);</item>
    /// <item>an @context with <c>@vocab</c>, or with keyword aliases (<c>"id": "@id"</c>,
    /// <c>"type": "@type"</c>), since bare keys then mean something this doesn't work out;</item>
    /// <item>a node (the document, or each node in its @graph) with no @id or no @type;</item>
    /// <item>a Fedora resource with no <c>created</c>, or a binary with no digest or size.</item>
    /// </list>
    /// A single @type string is made an array, and a single node in @graph a one-node array.
    /// </para>
    /// <para>
    /// Not handled, because neither 6.5.1 nor 7.0.0 sends them: <c>{"@list": […]}</c> values are left
    /// as objects, and a language-tagged value is reduced to its string, losing the language.
    /// </para>
    /// <para>
    /// This is permanent, not only for the move from 6.5.1 to 7.0.0 (#547).
    /// </para>
    /// </summary>
    public static JsonDocument ParseFedoraJsonLd(string json)
    {
        var root = JsonNode.Parse(json);
        if (root is not JsonObject rootObject)
        {
            return JsonDocument.Parse(json);
        }
        var context = ReadContext(rootObject);
        var doc = NeedsRebuild(rootObject, context)
            ? JsonDocument.Parse(Normalise(rootObject, context, isNode: true)!.ToJsonString())
            : JsonDocument.Parse(json);
        try
        {
            EnsureRecognised(doc.RootElement);
        }
        catch
        {
            doc.Dispose();
            throw;
        }
        return doc;
    }

    public static async Task<JsonDocument> ParseFedoraJsonLdAsync(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return ParseFedoraJsonLd(await reader.ReadToEndAsync());
    }

    /// <summary>Whether <see cref="ParseFedoraJsonLd"/> would rebuild this response, or parse it as it is.</summary>
    internal static bool WouldRebuild(string json)
    {
        return JsonNode.Parse(json) is JsonObject rootObject && NeedsRebuild(rootObject, ReadContext(rootObject));
    }

    /// <summary>
    /// Every name the @context maps to an IRI: prefixes and terms alike, since a key is expanded by
    /// looking it up whole, then by its part before the colon. Compact IRIs in term definitions
    /// (<c>"premis:hasSize"</c>) are expanded.
    /// </summary>
    private static Dictionary<string, string> ReadContext(JsonObject rootObject)
    {
        var raw = new Dictionary<string, string>();
        switch (rootObject["@context"])
        {
            case null:
                break;
            case JsonObject obj:
                AddDefinitions(obj, raw, rootObject);
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    if (item is not JsonObject itemObject)
                    {
                        throw new FedoraJsonLdShapeException(
                            $"The JSON-LD @context is an array containing a {Describe(item)}, which can't be read without fetching it.",
                            rootObject);
                    }
                    AddDefinitions(itemObject, raw, rootObject);
                }
                break;
            default:
                throw new FedoraJsonLdShapeException(
                    $"The JSON-LD @context is a {Describe(rootObject["@context"])}, not an object, so it can't be read without fetching it.",
                    rootObject);
        }
        var context = new Dictionary<string, string>();
        foreach (var (name, iri) in raw)
        {
            context[name] = ExpandCompactIri(iri, raw);
        }
        return context;
    }

    private static void AddDefinitions(JsonObject obj, Dictionary<string, string> into, JsonObject rootObject)
    {
        foreach (var (name, value) in obj)
        {
            if (name == "@vocab")
            {
                throw new FedoraJsonLdShapeException(
                    "The JSON-LD @context sets @vocab, so bare keys can mean properties this code doesn't work out.",
                    rootObject);
            }
            if (name.StartsWith('@'))
            {
                continue;
            }
            var iri = value switch
            {
                JsonValue v when v.TryGetValue(out string? s) => s,
                JsonObject def when def["@id"] is JsonValue id && id.TryGetValue(out string? s) => s,
                _ => null
            };
            if (iri != null && iri.StartsWith('@'))
            {
                throw new FedoraJsonLdShapeException(
                    $"The JSON-LD @context makes \"{name}\" an alias for {iri}, which this code doesn't resolve.",
                    rootObject);
            }
            if (iri != null)
            {
                into[name] = iri;
            }
        }
    }

    private static string Describe(JsonNode? node) => node switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        _ => $"string or number ({node.ToJsonString()})"
    };

    private static bool IsAbsolute(string s, int colon) => s.AsSpan(colon + 1).StartsWith("//");

    private static string ExpandCompactIri(string iri, Dictionary<string, string> definitions)
    {
        var colon = iri.IndexOf(':');
        if (colon > 0 && !IsAbsolute(iri, colon) && definitions.TryGetValue(iri[..colon], out var ns))
        {
            return ns + iri[(colon + 1)..];
        }
        return iri;
    }

    /// <summary>The full IRI a key or a type stands for, or null if the context doesn't say.</summary>
    private static string? Expand(string name, Dictionary<string, string> context)
    {
        if (name.StartsWith('@'))
        {
            return null;
        }
        if (context.TryGetValue(name, out var defined))
        {
            return defined;
        }
        var colon = name.IndexOf(':');
        if (colon <= 0)
        {
            return null;
        }
        if (IsAbsolute(name, colon))
        {
            return name;
        }
        return context.TryGetValue(name[..colon], out var ns) ? ns + name[(colon + 1)..] : null;
    }

    /// <summary>
    /// The key a property is written under: its 6.5.1 term if it's one we read. A key that looks like
    /// one of those terms but means something else is moved out of the way, to its full IRI.
    /// </summary>
    private static string KeyFor(string key, Dictionary<string, string> context)
    {
        var iri = Expand(key, context);
        if (iri != null && TermsByIri.TryGetValue(iri, out var term))
        {
            return term;
        }
        if (iri != null && Terms.Contains(key))
        {
            return iri;
        }
        return key;
    }

    private static string TypeFor(string type, Dictionary<string, string> context)
    {
        var iri = Expand(type, context) ?? type;
        foreach (var (prefix, ns) in TypePrefixes)
        {
            if (iri.StartsWith(ns, StringComparison.Ordinal))
            {
                return prefix + ":" + iri[ns.Length..];
            }
        }
        return type;
    }

    private static bool NeedsRebuild(JsonObject node, Dictionary<string, string> context)
    {
        foreach (var (key, value) in node)
        {
            switch (key)
            {
                case "@context":
                    continue;
                case "@graph":
                    if (value is JsonObject)
                    {
                        // One node, not in an array: made an array.
                        return true;
                    }
                    if (value is JsonArray graph && graph.OfType<JsonObject>().Any(n => NeedsRebuild(n, context)))
                    {
                        return true;
                    }
                    continue;
                case "@type":
                    if (value is JsonValue || TypeValues(value).Any(t => TypeFor(t, context) != t))
                    {
                        return true;
                    }
                    continue;
            }
            var newKey = KeyFor(key, context);
            if (newKey != key)
            {
                return true;
            }
            // One of ours, under its term, but as a value object rather than a plain value.
            if (Terms.Contains(newKey) && (value is JsonObject || value is JsonArray a && a.Any(i => i is JsonObject)))
            {
                return true;
            }
        }
        return false;
    }

    private static IEnumerable<string> TypeValues(JsonNode? value) => value switch
    {
        JsonArray array => array.OfType<JsonValue>().Select(v => v.TryGetValue(out string? s) ? s : null).OfType<string>(),
        JsonValue v when v.TryGetValue(out string? s) => [s],
        _ => []
    };

    private static JsonNode? Normalise(JsonNode? node, Dictionary<string, string> context, bool isNode)
    {
        switch (node)
        {
            case JsonArray array:
                return new JsonArray(array.Select(item => Normalise(item, context, isNode)).ToArray());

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
                    if (key == "@type" && isNode)
                    {
                        // Always an array: HasType enumerates it.
                        result[key] = value is JsonArray types
                            ? new JsonArray(types.Select(t => (JsonNode?)(t is JsonValue v && v.TryGetValue(out string? s) ? JsonValue.Create(TypeFor(s, context)) : t?.DeepClone())).ToArray())
                            : value is JsonValue one && one.TryGetValue(out string? single) ? new JsonArray(JsonValue.Create(TypeFor(single, context))) : value?.DeepClone();
                        continue;
                    }
                    if (key == "@graph" && value is JsonObject graphNode)
                    {
                        result[key] = new JsonArray(Normalise(graphNode, context, isNode: true));
                        continue;
                    }
                    var newKey = KeyFor(key, context);
                    // Never overwrite a property that is there under the term itself, or one an earlier
                    // key with the same IRI has already been renamed to: the first one wins.
                    if (newKey != key && (obj.ContainsKey(newKey) && KeyFor(newKey, context) == newKey || result.ContainsKey(newKey)))
                    {
                        newKey = key;
                    }
                    // @graph holds nodes; every other property holds values.
                    result[newKey] = Normalise(value, context, isNode: key == "@graph");
                }
                return result;

            default:
                return node?.DeepClone();
        }
    }

    /// <summary>
    /// Fails on a response that parsed but doesn't give what the models need, so it surfaces here and
    /// not later as an empty field (for example "Fedora computed an empty digest").
    /// </summary>
    private static void EnsureRecognised(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }
        IEnumerable<JsonElement> nodes = root.TryGetProperty("@graph", out var graph) && graph.ValueKind == JsonValueKind.Array
            ? graph.EnumerateArray()
            : [root];
        foreach (var node in nodes)
        {
            if (node.ValueKind != JsonValueKind.Object)
            {
                throw new FedoraJsonLdShapeException(
                    $"Fedora's JSON-LD has a {node.ValueKind} in its @graph, where a node was expected.");
            }
            // Every node the models read has an @id and an @type array, in both versions' responses.
            if (!node.TryGetProperty("@id", out var nodeId) || nodeId.ValueKind != JsonValueKind.String ||
                !node.TryGetProperty("@type", out var types) || types.ValueKind != JsonValueKind.Array)
            {
                var keys = string.Join(", ", node.EnumerateObject().Select(p => p.Name));
                throw new FedoraJsonLdShapeException(
                    $"Fedora's JSON-LD has a node with no @id or no @type, so it wasn't in a shape we recognise. Keys seen: {keys}.");
            }
            var missing = new List<string>();
            if (node.HasType("fedora:Resource") && !node.TryGetProperty("created", out _))
            {
                missing.Add("created");
            }
            if (node.HasType("fedora:Binary"))
            {
                missing.AddRange(new[] { "hasMessageDigest", "hasSize" }.Where(t => !node.TryGetProperty(t, out _)));
            }
            if (missing.Count > 0)
            {
                var keys = string.Join(", ", node.EnumerateObject().Select(p => p.Name));
                throw new FedoraJsonLdShapeException(
                    $"Fedora's JSON-LD for {nodeId.GetString()} wasn't in a shape we recognise: no {string.Join(" or ", missing)} found. Keys seen: {keys}.");
            }
        }
    }
}

