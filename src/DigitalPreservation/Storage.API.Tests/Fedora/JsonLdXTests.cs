using System.Text.Json;
using Storage.API.Fedora.Http;
using Storage.API.Fedora.Model;

namespace Storage.API.Tests.Fedora;

/// <summary>
/// #452: Fedora 7.0.0's compacted JSON-LD uses prefixes only, where 6.5.1 defined a term for each
/// property. ParseFedoraJsonLd reads both as 6.5.1's. The samples are trimmed from what each version
/// returned for the same resources (ldp+json, compacted profile).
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
                { "@id": "http://fedora.test/fcrepo/rest/c1/f.txt", "@type": ["fedora:Binary"] },
                {
                  "@id": "http://fedora.test/fcrepo/rest/c1",
                  "@type": ["fedora:Container"],
                  "ldp:contains": [ { "@id": "http://fedora.test/fcrepo/rest/c1/f.txt" }, { "@id": "http://fedora.test/fcrepo/rest/c1/child" } ]
                }
              ],
              "@context": { "ldp": "http://www.w3.org/ns/ldp#", "fedora": "http://fedora.info/definitions/v4/repository#" }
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
        // 6.5.1's context has prefixes as well as terms, but none of its keys is a prefixed one we
        // read, so nothing is unwrapped, even a value object that a rebuild would have unwrapped.
        const string json = """
            {
              "@id": "http://fedora.test/fcrepo/rest/c1",
              "created": { "@value": "2026-12-08T16:35:18Z", "@type": "http://www.w3.org/2001/XMLSchema#dateTime" },
              "fedora:hasParent": { "@id": "http://fedora.test/fcrepo/rest/" },
              "@context": { "created": { "@id": "http://fedora.info/definitions/v4/repository#created" }, "fedora": "http://fedora.info/definitions/v4/repository#" }
            }
            """;

        using var doc = JsonLdX.ParseFedoraJsonLd(json);

        doc.RootElement.GetProperty("created").ValueKind.Should().Be(JsonValueKind.Object);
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

    private static T Read<T>(string json)
    {
        using var doc = JsonLdX.ParseFedoraJsonLd(json);
        return doc.RootElement.Deserialize<T>()!;
    }
}
