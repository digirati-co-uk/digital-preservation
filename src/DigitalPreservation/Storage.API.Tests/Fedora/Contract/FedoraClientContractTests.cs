using System.Net;
using Dapper;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using FakeItEasy;
using Storage.API.Fedora.Vocab;
using Storage.API.Tests.TestingInfrastructure;
using Storage.Repository.Common;
using Npgsql;

namespace Storage.API.Tests.Fedora.Contract;

/// <summary>
/// The Storage API's own FedoraClient and FedoraDB against a real Fedora: the calls an import job
/// makes, and the reads behind the repository, browse and search. What these exercise that the raw
/// contract tests don't is our side - the JSON-LD converters, and the SQL we run against Fedora's
/// tables - which RFC 010 section 9 lists as unverified for Fedora 7 (its extra triples, its
/// migrated schema).
/// </summary>
[Trait("Category", "Integration")]
public abstract class FedoraClientContractTests(FedoraFixture fedora) : FedoraContractTestBase(fedora)
{
    private const string Caller = "contract-tester";

    [Fact]
    public async Task An_Import_Creates_An_Archival_Group_With_A_Container_And_A_Binary()
    {
        var group = NewPath("import");
        var bytes = Bytes("page one");
        var client = Fedora.CreateClient(StorageServing(bytes));
        var transaction = await client.BeginTransaction();

        (await client.CreateArchivalGroup(group, Caller, "An archival group", transaction, Ct))
            .Success.Should().BeTrue();
        (await client.CreateContainerWithinArchivalGroup($"{group}/objects", Caller, "Objects", transaction, Ct))
            .Success.Should().BeTrue();
        var put = await client.PutBinary(NewBinary($"{group}/objects/page-1.txt", bytes, "Page one"), Caller, transaction, Ct);
        put.Success.Should().BeTrue(put.ErrorMessage);
        await client.CommitTransaction(transaction, Ct);

        transaction.CommitStatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetResourceType(group)).Value.Should().Be(nameof(ArchivalGroup));

        var archivalGroup = (await client.GetResourceLightweight(group, null)).Value;
        archivalGroup.Should().BeOfType<ArchivalGroup>().Which.Name.Should().Be("An archival group");

        var objects = (await client.GetResourceLightweight($"{group}/objects", null)).Value;
        objects.Should().BeOfType<Container>().Which.Name.Should().Be("Objects");

        var binary = (await client.GetResourceLightweight($"{group}/objects/page-1.txt", null)).Value
            .Should().BeOfType<Binary>().Subject;
        binary.Name.Should().Be("Page one");
        binary.Digest.Should().Be(Sha256Hex(bytes));
        binary.Size.Should().Be(bytes.Length);
        binary.ContentType.Should().Be("text/plain");
    }

    [Fact]
    public async Task A_Binary_Whose_Digest_Fedora_Disagrees_With_Is_Refused()
    {
        var group = NewPath("bad-digest");
        var bytes = Bytes("what was uploaded");
        var client = Fedora.CreateClient(StorageServing(bytes));
        var transaction = await client.BeginTransaction();
        (await client.CreateArchivalGroup(group, Caller, "Group", transaction, Ct)).Success.Should().BeTrue();

        var binary = NewBinary($"{group}/file.txt", bytes, "File");
        binary.Digest = Sha256Hex(Bytes("what the deposit said"));
        var put = await client.PutBinary(binary, Caller, transaction, Ct);

        put.Failure.Should().BeTrue();
        await client.CommitTransaction(transaction, Ct);
        transaction.CommitStatusCode.Should().NotBe(HttpStatusCode.NoContent);
        (await StatusOf(group)).Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// #462: a deposit file that changed after the import job's diff. Fedora refuses it against the
    /// job's digest, and the failure says what probably happened and what to do.
    /// </summary>
    [Fact]
    public async Task A_Source_That_Changed_After_The_Diff_Is_Refused_And_The_Failure_Says_So()
    {
        var group = NewPath("changed-source");
        var client = Fedora.CreateClient(StorageServing(Bytes("the file as it is now")));
        var transaction = await client.BeginTransaction();
        (await client.CreateArchivalGroup(group, Caller, "Group", transaction, Ct)).Success.Should().BeTrue();

        var binary = NewBinary($"{group}/file.txt", Bytes("the file as the diff saw it"), "File");
        var put = await client.PutBinary(binary, Caller, transaction, Ct);

        put.Failure.Should().BeTrue();
        put.ErrorCode.Should().Be(ErrorCodes.Conflict);
        put.ErrorMessage.Should().Contain($"PUT {group}/file.txt failed")
            .And.Contain("Checksum mismatch")
            .And.Contain("may have changed after this import job was made");
        await client.RollbackTransaction(transaction);
        (await StatusOf(group)).Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// #462: a deposit file that's gone when the import reaches it. The failure names the source and
    /// the reason, rather than "HttpRequestMessage for binary PUT is null", and nothing is written.
    /// </summary>
    [Fact]
    public async Task A_Source_That_Is_Gone_Fails_Naming_It()
    {
        var group = NewPath("missing-source");
        var storage = A.Fake<IStorage>();
        A.CallTo(() => storage.GetStream(A<Uri>._)).Returns(Task.FromResult(
            Result.Fail<(Stream?, DateTime)>(ErrorCodes.NotFound, $"Could not get stream for s3://deposit-bucket/{group}/file.txt")));
        var client = Fedora.CreateClient(storage);
        var transaction = await client.BeginTransaction();
        (await client.CreateArchivalGroup(group, Caller, "Group", transaction, Ct)).Success.Should().BeTrue();

        var put = await client.PutBinary(NewBinary($"{group}/file.txt", Bytes("never read"), "File"), Caller, transaction, Ct);

        put.Failure.Should().BeTrue();
        put.ErrorCode.Should().Be(ErrorCodes.NotFound);
        put.ErrorMessage.Should().Contain($"PUT {group}/file.txt failed: its source s3://deposit-bucket/{group}/file.txt could not be read ({ErrorCodes.NotFound}).")
            .And.Contain("moved or deleted after this import job was made")
            .And.NotContain("HttpRequestMessage")
            .And.NotContain("Could not get stream", "the source is named once, not again in storage's reason");
        await client.RollbackTransaction(transaction);
        (await StatusOf(group)).Should().Be(HttpStatusCode.NotFound);
    }

    /// <summary>
    /// #580: deleting an empty container without purge succeeds, and leaves a tombstone. It used to
    /// delete the container but report UnknownError.
    /// </summary>
    [Fact]
    public async Task Deleting_A_Container_Without_Purge_Succeeds_And_Leaves_A_Tombstone()
    {
        var path = NewPath("delete-no-purge");
        (await PutContainer(path)).Should().Be(HttpStatusCode.Created);
        var client = Fedora.CreateClient(StorageServing(Bytes("x")));

        var deleted = await client.DeleteContainerOutsideOfArchivalGroup(path, Caller, purge: false, Ct);

        deleted.Success.Should().BeTrue(deleted.ErrorMessage);
        (await StatusOf(path)).Should().Be(HttpStatusCode.Gone, "the URL is kept, as a tombstone");
    }

    [Fact]
    public async Task Deleting_A_Container_With_Purge_Succeeds_And_Frees_The_Url()
    {
        var path = NewPath("delete-purge");
        (await PutContainer(path)).Should().Be(HttpStatusCode.Created);
        var client = Fedora.CreateClient(StorageServing(Bytes("x")));

        var deleted = await client.DeleteContainerOutsideOfArchivalGroup(path, Caller, purge: true, Ct);

        deleted.Success.Should().BeTrue(deleted.ErrorMessage);
        (await StatusOf(path)).Should().Be(HttpStatusCode.NotFound, "the tombstone is purged");
    }

    [Fact]
    public async Task A_Deleted_Binary_Leaves_A_Tombstone()
    {
        var group = NewPath("tombstone");
        var bytes = Bytes("to be deleted");
        var client = Fedora.CreateClient(StorageServing(bytes));
        var create = await client.BeginTransaction();
        (await client.CreateArchivalGroup(group, Caller, "Group", create, Ct)).Success.Should().BeTrue();
        var binary = NewBinary($"{group}/file.txt", bytes, "File");
        (await client.PutBinary(binary, Caller, create, Ct)).Success.Should().BeTrue();
        await client.CommitTransaction(create, Ct);

        var delete = await client.BeginTransaction();
        (await client.Delete(binary, Caller, delete, Ct)).Success.Should().BeTrue();
        await client.CommitTransaction(delete, Ct);

        delete.CommitStatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.GetResourceType($"{group}/file.txt")).Value.Should().Be(RepositoryTypes.Tombstone);
        (await client.GetResource($"{group}/file.txt")).ErrorCode.Should().Be(ErrorCodes.Tombstone);
    }

    [Fact]
    public async Task A_Container_Is_Read_With_Its_Children()
    {
        // Through WithContainedDescriptions: one JSON-LD @graph, parsed by our converters.
        var parent = NewPath("children");
        var bytes = Bytes("a child file");
        var client = Fedora.CreateClient(StorageServing(bytes));
        (await client.CreateContainer(parent, Caller, "Parent", cancellationToken: Ct)).Success.Should().BeTrue();
        (await client.CreateContainer($"{parent}/child", Caller, "Child", cancellationToken: Ct)).Success.Should().BeTrue();
        var transaction = await client.BeginTransaction();
        (await client.PutBinary(NewBinary($"{parent}/file.txt", bytes, "File"), Caller, transaction, Ct))
            .Success.Should().BeTrue();
        await client.CommitTransaction(transaction, Ct);

        var container = (await client.GetResource(parent)).Value.Should().BeOfType<Container>().Subject;

        container.Name.Should().Be("Parent");
        container.Containers.Should().ContainSingle().Which.Name.Should().Be("Child");
        var file = container.Binaries.Should().ContainSingle().Subject;
        file.Name.Should().Be("File");
        file.Digest.Should().Be(Sha256Hex(bytes));
        file.Size.Should().Be(bytes.Length);
    }

    [Fact]
    public async Task A_Wide_Container_Is_Read_From_Fedoras_Database()
    {
        // FedoraClient reads a container with 20 or more children from Fedora's tables (FedoraDB),
        // which must find our Archival Group type there: make one first.
        var client = Fedora.CreateClient(StorageServing(Bytes("x")));
        var setup = await client.BeginTransaction();
        (await client.CreateArchivalGroup(NewPath("type-seed"), Caller, "Seed", setup, Ct)).Success.Should().BeTrue();
        await client.CommitTransaction(setup, Ct);

        var parent = NewPath("wide");
        (await PutContainer(parent)).Should().Be(HttpStatusCode.Created);
        for (var i = 0; i < 20; i++)
        {
            (await PutBinary($"{parent}/file-{i:D2}.txt", Bytes($"file {i:D2}"))).Should().Be(HttpStatusCode.Created);
        }

        var db = Fedora.CreateFedoraDb();
        db.Available.Should().BeTrue("FedoraDB reads Fedora's search_rdf_type table");
        var fromDb = await db.GetPopulatedContainer(At(parent));

        fromDb!.Binaries.Should().HaveCount(20);
        fromDb.Binaries.Should().OnlyContain(b => b.ContentType == "text/plain" && b.Size == "file 00".Length);

        var container = (await Fedora.CreateClient(withDatabase: true).GetResource(parent)).Value
            .Should().BeOfType<Container>().Subject;
        container.Binaries.Should().HaveCount(20);
    }

    /// <summary>
    /// Issue #574: the listing FedoraDB builds from Fedora's tables must skip a deleted child, as
    /// Fedora's own listing does, even when the search index still has the child. That's what a
    /// rollback to an older database copy leaves: we put the child's search-index rows back after
    /// the delete to reproduce it.
    /// </summary>
    [Fact]
    public async Task The_Database_Listing_Skips_A_Deleted_Child_Even_When_The_Search_Index_Still_Has_It()
    {
        // FedoraDB needs each type it lists in search_rdf_type - our Archival Group, a container and a
        // binary - so make an Archival Group first, and put a file in the parent below.
        var client = Fedora.CreateClient(StorageServing(Bytes("x")));
        var setup = await client.BeginTransaction();
        (await client.CreateArchivalGroup(NewPath("type-seed"), Caller, "Seed", setup, Ct)).Success.Should().BeTrue();
        await client.CommitTransaction(setup, Ct);

        var parent = NewPath("deleted-child");
        (await PutContainer(parent)).Should().Be(HttpStatusCode.Created);
        (await PutContainer($"{parent}/kept")).Should().Be(HttpStatusCode.Created);
        (await PutContainer($"{parent}/gone")).Should().Be(HttpStatusCode.Created);
        (await PutBinary($"{parent}/file.txt", Bytes("a file"))).Should().Be(HttpStatusCode.Created);

        await DeleteLeavingTheSearchIndex($"{parent}/gone");

        var db = Fedora.CreateFedoraDb();
        db.Available.Should().BeTrue("FedoraDB reads Fedora's search_rdf_type table");
        var fromDb = await db.GetPopulatedContainer(At(parent));

        fromDb!.Binaries.Should().ContainSingle("files are still listed");
        fromDb.Containers.Select(c => c.Id!.ToString()).Should()
            .ContainSingle().Which.Should().EndWith($"/{parent}/kept", "the deleted child is ended in containment");
    }

    /// <summary>
    /// #575 review: search joins containment to the search index too, so it must also skip a deleted
    /// file whose search-index rows a rollback left behind.
    /// </summary>
    [Fact]
    public async Task Search_Skips_A_Deleted_File_Even_When_The_Search_Index_Still_Has_It()
    {
        var token = Guid.NewGuid().ToString("N");
        var parent = NewPath("search-deleted");
        (await PutContainer(parent)).Should().Be(HttpStatusCode.Created);
        (await PutBinary($"{parent}/kept-{token}.txt", Bytes("kept"))).Should().Be(HttpStatusCode.Created);
        (await PutBinary($"{parent}/gone-{token}.txt", Bytes("gone"))).Should().Be(HttpStatusCode.Created);

        await DeleteLeavingTheSearchIndex($"{parent}/gone-{token}.txt");

        var db = Fedora.CreateFedoraDb();
        (await db.GetSearchCount(token)).Should().Be(1, "the deleted file is ended in containment");
        (await db.GetSimpleSearch(token)).Should().ContainSingle()
            .Which.FedoraId.Should().EndWith($"/{parent}/kept-{token}.txt");
    }

    /// <summary>
    /// Deletes a resource, then puts back the search-index rows the delete removed, as a restored older
    /// copy of the database would still have them. Fedora's containment row stays, ended.
    /// </summary>
    private async Task DeleteLeavingTheSearchIndex(string path)
    {
        await using var connection = new NpgsqlConnection(Fedora.DatabaseConnectionString);
        await connection.OpenAsync(Ct);
        var like = $"%/{path}";
        var searchRow = await connection.QuerySingleAsync<StaleSearchRow>(
            "select id, fedora_id as FedoraId, created, modified, content_size as ContentSize, mime_type as MimeType " +
            "from simple_search where fedora_id like @like", new { like });
        var typeIds = (await connection.QueryAsync<long>(
            "select rdf_type_id from search_resource_rdf_type where resource_id = @id", new { id = searchRow.Id })).ToList();

        using (var delete = await Fedora.Client.DeleteAsync(At(path), Ct))
        {
            delete.StatusCode.Should().Be(HttpStatusCode.NoContent);
        }

        if (await connection.ExecuteScalarAsync<int>("select count(*) from simple_search where fedora_id like @like", new { like }) == 0)
        {
            var newId = await connection.ExecuteScalarAsync<long>(
                "insert into simple_search (fedora_id, created, modified, content_size, mime_type) " +
                "values (@FedoraId, @Created, @Modified, @ContentSize, @MimeType) returning id", searchRow);
            foreach (var typeId in typeIds)
            {
                await connection.ExecuteAsync(
                    "insert into search_resource_rdf_type (resource_id, rdf_type_id) values (@newId, @typeId)", new { newId, typeId });
            }
        }
    }

    private sealed class StaleSearchRow
    {
        public long Id { get; set; }
        public string FedoraId { get; set; } = "";
        public DateTime? Created { get; set; }
        public DateTime? Modified { get; set; }
        public long? ContentSize { get; set; }
        public string? MimeType { get; set; }
    }

    [Fact]
    public async Task Search_Finds_A_Committed_Binary_By_Its_Path()
    {
        var token = Guid.NewGuid().ToString("N");
        var parent = NewPath("search");
        (await PutContainer(parent)).Should().Be(HttpStatusCode.Created);
        var bytes = Bytes("searchable");
        (await PutBinary($"{parent}/found-{token}.txt", bytes)).Should().Be(HttpStatusCode.Created);

        var db = Fedora.CreateFedoraDb();

        (await db.GetSearchCount(token)).Should().Be(1);
        var hit = (await db.GetSimpleSearch(token)).Should().ContainSingle().Subject;
        hit.FedoraId.Should().Contain(token);
        hit.MimeType.Should().Be("text/plain");
        hit.ContentSize.Should().Be(bytes.Length);
    }

    [Fact]
    public async Task The_Health_Check_Path_Answers()
    {
        // The Storage API's IsAlive, and the deployed health check, call fcr:systeminfo.
        using var response = await Fedora.Client.GetAsync(new Uri(Fedora.Root + "fcr:systeminfo"), Ct);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static Binary NewBinary(string path, byte[] bytes, string name) => new()
    {
        Id = new Uri(FedoraFixture.StorageRoot, $"repository/{path}"),
        Origin = new Uri($"s3://deposit-bucket/{path}"),
        Digest = Sha256Hex(bytes),
        ContentType = "text/plain",
        Name = name,
        Size = bytes.Length
    };

    /// <summary>A deposit bucket that serves <paramref name="bytes"/> for any file.</summary>
    private static IStorage StorageServing(byte[] bytes)
    {
        var storage = A.Fake<IStorage>();
        A.CallTo(() => storage.GetStream(A<Uri>._))
            .ReturnsLazily(() => Task.FromResult(
                Result.Ok<(Stream?, DateTime)>((new MemoryStream(bytes), DateTime.UtcNow))));
        return storage;
    }
}

[Collection(Fedora651Collection.Name)]
public class FedoraClientContract651Tests(Fedora651Fixture fedora) : FedoraClientContractTests(fedora);

[Collection(Fedora700Collection.Name)]
public class FedoraClientContract700Tests(Fedora700Fixture fedora) : FedoraClientContractTests(fedora);
