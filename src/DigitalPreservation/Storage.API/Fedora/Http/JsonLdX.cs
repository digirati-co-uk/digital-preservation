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
        // Parsed once. Most responses (all of 6.5.1's) need no change and are returned as they are;
        // only a response that needs changing is parsed again as a JsonNode and rebuilt (#553, G2).
        var doc = JsonDocument.Parse(json);
        try
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return doc;
            }
            var resolver = new Resolver(ReadContext(doc.RootElement));
            if (NeedsRebuild(doc.RootElement, resolver))
            {
                var rebuilt = Normalise(JsonNode.Parse(json), resolver, isNode: true)!.ToJsonString();
                doc.Dispose();
                doc = JsonDocument.Parse(rebuilt);
            }
            EnsureRecognised(doc.RootElement);
            return doc;
        }
        catch
        {
            doc.Dispose();
            throw;
        }
    }

    public static async Task<JsonDocument> ParseFedoraJsonLdAsync(Stream stream)
    {
        using var reader = new StreamReader(stream);
        return ParseFedoraJsonLd(await reader.ReadToEndAsync());
    }

    /// <summary>Whether <see cref="ParseFedoraJsonLd"/> would rebuild this response, or parse it as it is.</summary>
    internal static bool WouldRebuild(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object &&
               NeedsRebuild(doc.RootElement, new Resolver(ReadContext(doc.RootElement)));
    }

    /// <summary>
    /// Every name the @context maps to an IRI: prefixes and terms alike, since a key is expanded by
    /// looking it up whole, then by its part before the colon. Compact IRIs in term definitions
    /// (<c>"premis:hasSize"</c>) are expanded.
    /// </summary>
    private static Dictionary<string, string> ReadContext(JsonElement root)
    {
        var raw = new Dictionary<string, string>();
        if (root.TryGetProperty("@context", out var contextElement))
        {
            switch (contextElement.ValueKind)
            {
                case JsonValueKind.Object:
                    AddDefinitions(contextElement, raw, root);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in contextElement.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                        {
                            throw new FedoraJsonLdShapeException(
                                $"The JSON-LD @context is an array containing a {Describe(item)}, which can't be read without fetching it.",
                                root);
                        }
                        AddDefinitions(item, raw, root);
                    }
                    break;
                case JsonValueKind.Null:
                    break;
                default:
                    throw new FedoraJsonLdShapeException(
                        $"The JSON-LD @context is a {Describe(contextElement)}, not an object, so it can't be read without fetching it.",
                        root);
            }
        }
        var context = new Dictionary<string, string>();
        foreach (var (name, iri) in raw)
        {
            context[name] = ExpandCompactIri(iri, raw);
        }
        return context;
    }

    private static void AddDefinitions(JsonElement obj, Dictionary<string, string> into, JsonElement root)
    {
        foreach (var property in obj.EnumerateObject())
        {
            var name = property.Name;
            if (name == "@vocab")
            {
                throw new FedoraJsonLdShapeException(
                    "The JSON-LD @context sets @vocab, so bare keys can mean properties this code doesn't work out.",
                    root);
            }
            if (name.StartsWith('@'))
            {
                continue;
            }
            var value = property.Value;
            var iri = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Object when value.TryGetProperty("@id", out var id) && id.ValueKind == JsonValueKind.String => id.GetString(),
                _ => null
            };
            if (iri != null && iri.StartsWith('@'))
            {
                throw new FedoraJsonLdShapeException(
                    $"The JSON-LD @context makes \"{name}\" an alias for {iri}, which this code doesn't resolve.",
                    root);
            }
            if (iri != null)
            {
                into[name] = iri;
            }
        }
    }

    private static string Describe(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Array => "array",
        JsonValueKind.Object => "object",
        JsonValueKind.Null => "null",
        _ => $"string or number ({element.GetRawText()})"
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

    /// <summary>
    /// Resolves keys and types through one response's @context. The same few keys and types repeat
    /// on every node, so each is worked out once (a wide container has thousands of nodes).
    /// </summary>
    private sealed class Resolver(Dictionary<string, string> context)
    {
        private readonly Dictionary<string, string> keys = new();
        private readonly Dictionary<string, string> types = new();

        /// <summary>
        /// The key a property is written under: its 6.5.1 term if it's one we read. A key that looks
        /// like one of those terms but means something else is moved out of the way, to its full IRI.
        /// </summary>
        public string KeyFor(string key)
        {
            if (!keys.TryGetValue(key, out var result))
            {
                var iri = Expand(key);
                result = iri != null && TermsByIri.TryGetValue(iri, out var term) ? term
                    : iri != null && Terms.Contains(key) ? iri
                    : key;
                keys[key] = result;
            }
            return result;
        }

        public string TypeFor(string type)
        {
            if (!types.TryGetValue(type, out var result))
            {
                var iri = Expand(type) ?? type;
                result = type;
                foreach (var (prefix, ns) in TypePrefixes)
                {
                    if (iri.StartsWith(ns, StringComparison.Ordinal))
                    {
                        result = prefix + ":" + iri[ns.Length..];
                        break;
                    }
                }
                types[type] = result;
            }
            return result;
        }

        /// <summary>The full IRI a key or a type stands for, or null if the context doesn't say.</summary>
        private string? Expand(string name)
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
    }

    private static bool NeedsRebuild(JsonElement node, Resolver resolver)
    {
        foreach (var property in node.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case "@context":
                    continue;
                case "@graph":
                    if (value.ValueKind == JsonValueKind.Object)
                    {
                        // One node, not in an array: made an array.
                        return true;
                    }
                    if (value.ValueKind == JsonValueKind.Array && value.EnumerateArray()
                            .Any(n => n.ValueKind == JsonValueKind.Object && NeedsRebuild(n, resolver)))
                    {
                        return true;
                    }
                    continue;
                case "@type":
                    if (value.ValueKind == JsonValueKind.String ||
                        value.ValueKind == JsonValueKind.Array && value.EnumerateArray()
                            .Any(t => t.ValueKind == JsonValueKind.String && resolver.TypeFor(t.GetString()!) != t.GetString()))
                    {
                        return true;
                    }
                    continue;
            }
            var newKey = resolver.KeyFor(property.Name);
            if (newKey != property.Name)
            {
                return true;
            }
            // One of ours, under its term, but as a value object rather than a plain value.
            if (Terms.Contains(newKey) && (value.ValueKind == JsonValueKind.Object ||
                value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.Object)))
            {
                return true;
            }
        }
        return false;
    }

    private static JsonNode? Normalise(JsonNode? node, Resolver resolver, bool isNode)
    {
        switch (node)
        {
            case JsonArray array:
                return new JsonArray(array.Select(item => Normalise(item, resolver, isNode)).ToArray());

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
                            ? new JsonArray(types.Select(t => (JsonNode?)(t is JsonValue v && v.TryGetValue(out string? s) ? JsonValue.Create(resolver.TypeFor(s)) : t?.DeepClone())).ToArray())
                            : value is JsonValue one && one.TryGetValue(out string? single) ? new JsonArray(JsonValue.Create(resolver.TypeFor(single))) : value?.DeepClone();
                        continue;
                    }
                    if (key == "@graph" && value is JsonObject graphNode)
                    {
                        result[key] = new JsonArray(Normalise(graphNode, resolver, isNode: true));
                        continue;
                    }
                    var newKey = resolver.KeyFor(key);
                    // Never overwrite a property that is there under the term itself, or one an earlier
                    // key with the same IRI has already been renamed to: the first one wins.
                    if (newKey != key && (obj.ContainsKey(newKey) && resolver.KeyFor(newKey) == newKey || result.ContainsKey(newKey)))
                    {
                        newKey = key;
                    }
                    // @graph holds nodes; every other property holds values.
                    result[newKey] = Normalise(value, resolver, isNode: key == "@graph");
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

