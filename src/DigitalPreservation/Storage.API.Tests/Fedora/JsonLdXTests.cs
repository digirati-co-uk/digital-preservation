using System.Text.Json;
using Storage.API.Fedora.Http;
using Storage.API.Fedora.Model;

namespace Storage.API.Tests.Fedora;

/// <summary>
/// #452: Fedora 7.0.0's compacted JSON-LD uses prefixes only, where 6.5.1 defined a term for each
/// property. ParseFedoraJsonLd reads both, and any other compaction of the same RDF, as 6.5.1's. The
/// 6.5.1 and 7.0.0 samples are trimmed from what each version returned for the same resources
/// (ldp+json, compacted profile). They stay after 6.5.1 is retired (#547).
/// </summary>
public class JsonLdXTests
{
    private const string Binary651 = """
        {
          "@id": "http://fedora.test/fcrepo/rest/ag/page.txt",
          "@type": ["fedora:Binary", "ldp:NonRDFSource", "fedora:Resource", "ldp:Resource"],
          "created": "2026-12-08T16:35:18.531593Z",
          "createdBy": "fedoraAdmin",
          "lastModified": "2026-12-08T16:35:18.531593Z",
          "lastModifiedBy": "fedoraAdmin",
          "title": "Page one",
          "filename": "",
          "hasMimeType": "text/plain",
          "hasMessageDigest": "urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7",
          "hasSize": "8",
          "@context": {
            "title": { "@id": "http://purl.org/dc/elements/1.1/title" },
            "hasMessageDigest": { "@id": "http://www.loc.gov/premis/rdf/v1#hasMessageDigest", "@type": "@id" },
            "fedora": "http://fedora.info/definitions/v4/repository#",
            "ldp": "http://www.w3.org/ns/ldp#"
          }
        }
        """;

    private const string Binary700 = """
        {
          "@id": "http://fedora.test/fcrepo/rest/ag/page.txt",
          "ebucore:hasMimeType": "text/plain",
          "fedora:created": { "@value": "2026-12-08T16:35:19.563372963Z", "@type": "http://www.w3.org/2001/XMLSchema#dateTime" },
          "@type": ["ldp:Resource", "ldp:NonRDFSource", "premis3:File", "fedora:Resource", "fedora:Binary"],
          "premis:hasSize": { "@value": "8", "@type": "http://www.w3.org/2001/XMLSchema#long" },
          "ebucore:filename": "",
          "premis3:size": { "@value": "8", "@type": "http://www.w3.org/2001/XMLSchema#nonNegativeInteger" },
          "fedora:createdBy": "fedoraAdmin",
          "fedora:hasParent": { "@id": "http://fedora.test/fcrepo/rest/ag" },
          "premis:hasMessageDigest": { "@id": "urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7" },
          "fedora:lastModifiedBy": "fedoraAdmin",
          "fedora:lastModified": { "@value": "2026-12-08T16:35:19.563372963Z", "@type": "http://www.w3.org/2001/XMLSchema#dateTime" },
          "dc:title": "Page one",
          "@context": {
            "premis": "http://www.loc.gov/premis/rdf/v1#",
            "fedora": "http://fedora.info/definitions/v4/repository#",
            "ebucore": "http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#",
            "ldp": "http://www.w3.org/ns/ldp#",
            "premis3": "http://www.loc.gov/premis/rdf/v3/",
            "dc": "http://purl.org/dc/elements/1.1/"
          }
        }
        """;

    [Fact]
    public void A_Fedora_7_Binary_Reads_As_It_Does_From_6_5_1()
    {
        var from651 = Read<BinaryMetadataResponse>(Binary651);
        var from700 = Read<BinaryMetadataResponse>(Binary700);

        from700.Digest.Should().Be("urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7")
            .And.Be(from651.Digest);
        from700.ContentType.Should().Be("text/plain");
        from700.Size.Should().Be("8");
        from700.FileName.Should().Be("");
        from700.CreatedBy.Should().Be("fedoraAdmin");
        from700.LastModifiedBy.Should().Be("fedoraAdmin");
        from700.Created.Should().NotBeNull();
        from700.LastModified.Should().NotBeNull();
        from700.Type.Should().Contain("fedora:Binary");
    }

    [Fact]
    public void A_Fedora_7_Title_Is_Read_Under_The_6_5_1_Term()
    {
        using var doc = JsonLdX.ParseFedoraJsonLd(Binary700);

        doc.RootElement.GetProperty("title").GetString().Should().Be("Page one");
        doc.RootElement.TryGetProperty("dc:title", out _).Should().BeFalse();
    }

    [Fact]
    public void Fedora_6_5_1_Json_Ld_Passes_Through_Unchanged()
    {
        using var doc = JsonLdX.ParseFedoraJsonLd(Binary651);
        using var original = JsonDocument.Parse(Binary651);

        JsonSerializer.Serialize(doc.RootElement).Should().Be(JsonSerializer.Serialize(original.RootElement));
    }

    [Fact]
    public void Containment_In_A_Graph_Is_Read_As_A_List_Of_Ids()
    {
        const string container700 = """
            {
              "@graph": [
                { "@id": "http://fedora.test/fcrepo/rest/c1/f.txt", "@type": ["fedora:Binary"], "premis:hasSize": "8", "premis:hasMessageDigest": { "@id": "urn:sha-256:00" } },
                {
                  "@id": "http://fedora.test/fcrepo/rest/c1",
                  "@type": ["fedora:Container"],
                  "ldp:contains": [ { "@id": "http://fedora.test/fcrepo/rest/c1/f.txt" }, { "@id": "http://fedora.test/fcrepo/rest/c1/child" } ]
                }
              ],
              "@context": { "ldp": "http://www.w3.org/ns/ldp#", "fedora": "http://fedora.info/definitions/v4/repository#", "premis": "http://www.loc.gov/premis/rdf/v1#" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(container700);
        var graph = doc.RootElement.GetProperty("@graph").EnumerateArray().ToArray();

        // Nodes in @graph keep their @id and @type: only property values are unwrapped.
        graph[0].GetProperty("@id").GetString().Should().Be("http://fedora.test/fcrepo/rest/c1/f.txt");
        graph[1].GetProperty("contains").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("http://fedora.test/fcrepo/rest/c1/f.txt", "http://fedora.test/fcrepo/rest/c1/child");
    }

    [Fact]
    public void A_Single_Contained_Child_Is_Read_As_One_Id()
    {
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "ldp:contains": { "@id": "http://fedora.test/fcrepo/rest/c1/only" },
              "@context": { "ldp": "http://www.w3.org/ns/ldp#" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("contains").GetString().Should().Be("http://fedora.test/fcrepo/rest/c1/only");
    }

    [Fact]
    public void Only_Known_Properties_Are_Renamed_And_By_Iri_Not_By_Prefix()
    {
        // "x:title" is dc:title under another prefix, so it is renamed; "ex:title" is someone else's
        // title and keeps its key.
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "x:title": "Ours",
              "ex:title": "Not ours",
              "fedora:hasParent": { "@id": "http://fedora.test/fcrepo/rest/" },
              "@context": { "x": "http://purl.org/dc/elements/1.1/", "ex": "http://example.org/", "fedora": "http://fedora.info/definitions/v4/repository#" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("title").GetString().Should().Be("Ours");
        doc.RootElement.GetProperty("ex:title").GetString().Should().Be("Not ours");
        doc.RootElement.GetProperty("fedora:hasParent").GetString().Should().Be("http://fedora.test/fcrepo/rest/");
    }

    [Fact]
    public void A_Property_Already_Present_Under_Its_Term_Is_Not_Overwritten()
    {
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "title": "The term",
              "dc:title": "The prefixed one",
              "@context": { "dc": "http://purl.org/dc/elements/1.1/" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("title").GetString().Should().Be("The term");
        doc.RootElement.GetProperty("dc:title").GetString().Should().Be("The prefixed one");
    }

    [Fact]
    public void Fedora_6_5_1_Json_Ld_Is_Not_Rebuilt()
    {
        // 6.5.1's shape: the properties we read are under their terms, with plain values, and the
        // types are fedora: and ldp:. Nothing needs changing, so nothing is touched, not even a
        // value object on a property we don't read, which a rebuild would have unwrapped.
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "@type": ["fedora:Container", "ldp:Container"],
              "created": "2026-12-08T16:35:18Z",
              "fedora:hasParent": { "@id": "http://fedora.test/fcrepo/rest/" },
              "@context": { "created": { "@id": "http://fedora.info/definitions/v4/repository#created" }, "fedora": "http://fedora.info/definitions/v4/repository#", "ldp": "http://www.w3.org/ns/ldp#" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("fedora:hasParent").ValueKind.Should().Be(JsonValueKind.Object);
    }

    [Fact]
    public void A_Known_Key_Inside_A_Graph_Is_Found()
    {
        const string json = """
            {
              "@graph": [ { "@id": "http://fedora.test/fcrepo/rest/c1", "dc:title": "In the graph" } ],
              "@context": { "dc": "http://purl.org/dc/elements/1.1/" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("@graph")[0].GetProperty("title").GetString().Should().Be("In the graph");
    }

    [Fact]
    public void Of_Two_Prefixed_Keys_With_The_Same_Iri_The_First_Is_Renamed()
    {
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "dc:title": "First",
              "dce:title": "Second",
              "@context": { "dc": "http://purl.org/dc/elements/1.1/", "dce": "http://purl.org/dc/elements/1.1/" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("title").GetString().Should().Be("First");
        doc.RootElement.GetProperty("dce:title").GetString().Should().Be("Second");
    }

    /// <summary>
    /// A shape neither version sends: other short names for the same IRIs, one of them a compact IRI,
    /// one in the string form, and the types as full IRIs. It must read the same as 6.5.1's.
    /// </summary>
    private const string BinaryMadeUp = """
        {
          "@id": "http://fedora.test/fcrepo/rest/ag/page.txt",
          "@type": [
            "http://fedora.info/definitions/v4/repository#Binary",
            "http://www.w3.org/ns/ldp#NonRDFSource",
            "http://fedora.info/definitions/v4/repository#Resource"
          ],
          "made": { "@value": "2026-12-08T16:35:18.531593Z", "@type": "http://www.w3.org/2001/XMLSchema#dateTime" },
          "madeBy": "fedoraAdmin",
          "changed": "2026-12-08T16:35:18.531593Z",
          "changedBy": "fedoraAdmin",
          "name": "Page one",
          "file": "",
          "mime": "text/plain",
          "digest": "urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7",
          "size": { "@value": "8", "@type": "http://www.w3.org/2001/XMLSchema#long" },
          "@context": {
            "p": "http://www.loc.gov/premis/rdf/v1#",
            "made": { "@id": "http://fedora.info/definitions/v4/repository#created", "@type": "http://www.w3.org/2001/XMLSchema#dateTime" },
            "madeBy": "http://fedora.info/definitions/v4/repository#createdBy",
            "changed": "http://fedora.info/definitions/v4/repository#lastModified",
            "changedBy": "http://fedora.info/definitions/v4/repository#lastModifiedBy",
            "name": "http://purl.org/dc/elements/1.1/title",
            "file": { "@id": "http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#filename" },
            "mime": { "@id": "http://www.ebu.ch/metadata/ontologies/ebucore/ebucore#hasMimeType" },
            "digest": { "@id": "p:hasMessageDigest", "@type": "@id" },
            "size": { "@id": "p:hasSize" }
          }
        }
        """;

    [Fact]
    public void A_Made_Up_Compaction_Reads_As_6_5_1_Does()
    {
        var from651 = Read<BinaryMetadataResponse>(Binary651);
        var fromMadeUp = Read<BinaryMetadataResponse>(BinaryMadeUp);

        fromMadeUp.Digest.Should().Be(from651.Digest);
        fromMadeUp.Size.Should().Be(from651.Size);
        fromMadeUp.ContentType.Should().Be(from651.ContentType);
        fromMadeUp.FileName.Should().Be(from651.FileName);
        fromMadeUp.CreatedBy.Should().Be(from651.CreatedBy);
        fromMadeUp.LastModifiedBy.Should().Be(from651.LastModifiedBy);
        fromMadeUp.Created.Should().Be(from651.Created);
        fromMadeUp.LastModified.Should().Be(from651.LastModified);
        fromMadeUp.Type.Should().Contain(["fedora:Binary", "ldp:NonRDFSource", "fedora:Resource"]);

        using var doc = JsonLdX.ParseFedoraJsonLd(BinaryMadeUp);
        doc.RootElement.GetProperty("title").GetString().Should().Be("Page one");
        doc.RootElement.HasType("fedora:Binary").Should().BeTrue();
    }

    [Fact]
    public void A_Mix_Of_Terms_And_Prefixed_Names_Is_Read()
    {
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/ag/page.txt",
              "@type": ["fedora:Binary", "fedora:Resource"],
              "created": "2026-12-08T16:35:18.531593Z",
              "premis:hasSize": { "@value": "8" },
              "hasMessageDigest": "urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7",
              "dc:title": "Page one",
              "@context": {
                "created": { "@id": "http://fedora.info/definitions/v4/repository#created" },
                "hasMessageDigest": { "@id": "http://www.loc.gov/premis/rdf/v1#hasMessageDigest", "@type": "@id" },
                "premis": "http://www.loc.gov/premis/rdf/v1#",
                "dc": "http://purl.org/dc/elements/1.1/",
                "fedora": "http://fedora.info/definitions/v4/repository#"
              }
            }
            """;

        var binary = Read<BinaryMetadataResponse>(json);

        binary.Size.Should().Be("8");
        binary.Digest.Should().Be("urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7");
        binary.Created.Should().NotBeNull();
    }

    [Fact]
    public void A_Term_That_Means_Something_Else_Is_Moved_Out_Of_The_Way()
    {
        // "title" here is someone else's property, and Dublin Core's title is "dc:title".
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "title": "Not ours",
              "dc:title": "Ours",
              "@context": { "title": "http://example.org/title", "dc": "http://purl.org/dc/elements/1.1/" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("title").GetString().Should().Be("Ours");
        doc.RootElement.GetProperty("http://example.org/title").GetString().Should().Be("Not ours");
    }

    [Fact]
    public void A_Context_Array_Of_Objects_Is_Read()
    {
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "dc:title": "Ours",
              "@context": [ { "dc": "http://purl.org/dc/elements/1.1/" }, { "ldp": "http://www.w3.org/ns/ldp#" } ]
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("title").GetString().Should().Be("Ours");
    }

    [Theory]
    [InlineData("\"https://example.org/context.jsonld\"")]
    [InlineData("[ { \"dc\": \"http://purl.org/dc/elements/1.1/\" }, \"https://example.org/context.jsonld\" ]")]
    public void A_Context_That_Needs_Fetching_Fails_Loudly(string context)
    {
        var json = $$"""{ "@id": "http://fedora.test/fcrepo/rest/c1", "dc:title": "Ours", "@context": {{context}} }""";

        var parse = () => JsonLdX.ParseFedoraJsonLd(json);

        parse.Should().Throw<FedoraJsonLdShapeException>()
            .WithMessage("*@context*can't be read*Keys seen: @id, dc:title, @context*");
    }

    [Fact]
    public void A_Binary_With_No_Digest_Fails_Loudly_Naming_The_Keys()
    {
        // The digest is under a name the context doesn't define, so it can't be found.
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/ag/page.txt",
              "@type": ["fedora:Binary", "fedora:Resource"],
              "fedora:created": "2026-12-08T16:35:18Z",
              "premis:hasSize": "8",
              "checksum": "urn:sha-256:08e548c038b1608847f6285d147959da2c6632aca2cda9fd1166ec8f32b460e7",
              "@context": { "fedora": "http://fedora.info/definitions/v4/repository#", "premis": "http://www.loc.gov/premis/rdf/v1#" }
            }
            """;

        var parse = () => JsonLdX.ParseFedoraJsonLd(json);

        parse.Should().Throw<FedoraJsonLdShapeException>()
            .WithMessage("*ag/page.txt*no hasMessageDigest found*checksum*");
    }

    [Fact]
    public void A_Resource_With_No_Created_Fails_Loudly()
    {
        const string json = """
            {
              "@graph": [
                { "@id": "http://fedora.test/fcrepo/rest/c1", "@type": ["fedora:Container", "fedora:Resource"], "when": "2026-12-08T16:35:18Z" }
              ],
              "@context": { "fedora": "http://fedora.info/definitions/v4/repository#" }
            }
            """;

        var parse = () => JsonLdX.ParseFedoraJsonLd(json);

        parse.Should().Throw<FedoraJsonLdShapeException>().WithMessage("*c1*no created found*when*");
    }

    private static T Read<T>(string json)
    {
        using var doc = JsonLdX.ParseFedoraJsonLd(json);
        return doc.RootElement.Deserialize<T>()!;
    }
}
