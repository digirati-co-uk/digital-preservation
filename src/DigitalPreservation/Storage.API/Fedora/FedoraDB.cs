using Dapper;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Search;
using DigitalPreservation.Utils;
using Npgsql;
using Storage.API.Fedora.Model;

namespace Storage.API.Fedora;

public class FedoraDB
{
    private readonly string? connectionString;
    private readonly Converters? converters;

    private int basicContainer;
    private int leedsArchivalGroup;
    private int binary;

    private readonly string? containmentQuery;

    static FedoraDB()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public FedoraDB(
        Converters converters,
        string? connectionString,
        ILogger<FedoraDB> logger)
    {
        this.connectionString = connectionString;
        if (connectionString.IsNullOrWhiteSpace())
        {
            logger.LogInformation("Fedora connection string is empty, marking DB not available.");
            return;
        }

        this.converters = converters;
        try
        {
            var searchTypeIds = GetTypesInClause();
            if (searchTypeIds.HasText())
            {
                Available = true;
                // end_time: Fedora keeps a deleted child's containment row, ended, for its history. Its
                // own listing (ldp:contains) skips those, and so must this one; the search-index join
                // alone isn't enough when that index is stale, as after a rollback (#574).
                containmentQuery =
                    " select containment.fedora_id, created, modified, content_size, mime_type, rdf_type_id " +
                    " from containment inner join simple_search on containment.fedora_id=simple_search.fedora_id " +
                    " left join search_resource_rdf_type on simple_search.id=search_resource_rdf_type.resource_id " +
                    " where containment.parent=@parent and containment.end_time is null " +
                    " and rdf_type_id in " + searchTypeIds + " " +
                    " order by containment.fedora_id ";
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Fedora connection string is provided, but not able to read Fedora DB, marking DB not available.");
        }
    }

    private string GetTypesInClause()
    {
        var knownTypes = GetConnection().Query<RdfType>("SELECT id, rdf_type_uri FROM search_rdf_type").ToList();

        // These are RDF type identifiers, matched as strings against Fedora's search_rdf_type table.
        // Nothing connects to them, and Fedora spells them with http.
        basicContainer = knownTypes.Single(t => t.RdfTypeUri == "http://www.w3.org/ns/ldp#BasicContainer").Id;
        var fedoraArchivalGroup = knownTypes
            .Single(t => t.RdfTypeUri == "http://fedora.info/definitions/v4/repository#ArchivalGroup").Id; // NOSONAR: S5332 - an identifier, not a connection
        leedsArchivalGroup = knownTypes.Single(t => t.RdfTypeUri == "http://purl.org/dc/dcmitype/Collection").Id;
        binary = knownTypes.Single(t => t.RdfTypeUri == "http://fedora.info/definitions/v4/repository#Binary").Id; // NOSONAR: S5332 - an identifier, not a connection

        return $"({basicContainer},{fedoraArchivalGroup},{leedsArchivalGroup},{binary})";
    }

    public bool Available { get; private set; }

    private NpgsqlConnection GetConnection()
    {
        return new NpgsqlConnection(connectionString);
    }

    public async Task<Container?> GetPopulatedContainer(Uri fedoraUri)
    {
        var parent = converters!.GetFedoraDbId(fedoraUri);
        var containedResources = await GetConnection()
            .QueryAsync<SearchRowWithType>(containmentQuery!, new { parent });
        string fedoraId = "";
        List<SearchRowWithType> collapsed = [];
        SearchRowWithType? current = null;
        foreach (var rowWithType in containedResources)
        {
            if (rowWithType.FedoraId != fedoraId)
            {
                current = rowWithType;
                collapsed.Add(current);
                fedoraId = rowWithType.FedoraId;
            }

            current!.RdfTypeIds.Add(rowWithType.RdfTypeId);
        }

        var container = new Container();
        foreach (var rowWithType in collapsed)
        {
            if (rowWithType.RdfTypeIds.Contains(leedsArchivalGroup))
            {
                container.Containers.Add(new ArchivalGroup
                {
                    Id = converters.RepositoryUriFromDbId(rowWithType.FedoraId),
                    Created = rowWithType.Created,
                    LastModified = rowWithType.Modified
                });
            }
            else if (rowWithType.RdfTypeIds.Contains(basicContainer))
            {
                container.Containers.Add(new Container
                {
                    Id = converters.RepositoryUriFromDbId(rowWithType.FedoraId),
                    Created = rowWithType.Created,
                    LastModified = rowWithType.Modified
                });
            }
            else if (rowWithType.RdfTypeIds.Contains(binary))
            {
                container.Binaries.Add(new Binary
                {
                    Id = converters.RepositoryUriFromDbId(rowWithType.FedoraId),
                    Created = rowWithType.Created,
                    LastModified = rowWithType.Modified,
                    ContentType = rowWithType.MimeType,
                    Size = rowWithType.ContentSize
                });
            }
            else
            {
                throw new NotSupportedException($"Fedora type {rowWithType.FedoraId} is not supported");
            }
        }

        return container;
    }

    public async Task<SearchResultFedora[]> GetSimpleSearch(string text, int page = 0, int pageSize = 20)
    {
        if (page < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(page), "page must be greater than 0 " );
        }

        if ( pageSize is < 1 or > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), "pageSize must be between 1 and 500");
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Text must be provided");
        }

        var likeText = "%" + text.Trim() + "%";

        var sql = """
                  SELECT S.fedora_id, created, modified, content_size, mime_type
                  FROM containment AS C
                  INNER JOIN simple_search AS S on C.fedora_id = S.fedora_id
                  WHERE S.fedora_id ILIKE @text
                  AND C.end_time is null
                  AND mime_type is not null
                  ORDER BY created DESC
                  LIMIT  @pageSize
                  OFFSET @offset
                  """;
        var query = await GetConnection()
            .QueryAsync<SearchRowWithType>(sql, new { text = likeText, pageSize, offset = pageSize * page });

        var results = query.Select(s => new SearchResultFedora()
        {
            ContentSize = s.ContentSize,
            Created = s.Created,
            FedoraId = s.FedoraId,
            LastModified = s.Modified,
            MimeType = s.MimeType ?? ""
        }).ToArray();

        return results;
    }



    public async Task<int?> GetSearchCount(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new ArgumentException("Text must be provided");
        }

        var likeText = "%" + text.Trim() + "%";

        var sql = """
                  SELECT Count(*)
                  FROM containment AS C
                  INNER JOIN simple_search AS S on C.fedora_id = S.fedora_id
                  WHERE S.fedora_id ILIKE @text
                  AND C.end_time is null
                  AND mime_type is not null
                  """;
        var count = await GetConnection()
            .QuerySingleAsync<int>(sql, new { text = likeText });

        return count;

    }
}

class RdfType
{
    public int Id { get; init; }
    public string? RdfTypeUri { get; init; }
}

class SearchRowWithType
{
    public required string FedoraId { get; set; }
    public DateTime Created { get; set; }
    public DateTime Modified { get; set; }
    // Fedora's content_size is a bigint. As an int, any row for a file over 2 GB failed to map, and
    // took the whole search page or container listing down with it (#492).
    public long ContentSize { get; set; }
    public string? MimeType { get; set; }
    public int RdfTypeId { get; set; }
    public List<int> RdfTypeIds { get; set; } = [];
}