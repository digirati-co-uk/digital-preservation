using System.Data;
using Dapper;
using FluentAssertions;
using Storage.API.Fedora;

namespace Storage.API.Tests.Fedora;

/// <summary>
/// How rows from Fedora's own database map onto <see cref="SearchRowWithType"/>, without a database:
/// Dapper reads an in-memory reader with the columns and types the two FedoraDB queries return.
/// </summary>
public class FedoraDbRowMappingTests
{
    private const long TenGigabytes = 10_737_418_240;

    [Fact]
    public void A_Row_For_A_File_Over_2GB_Maps_With_Its_Full_Size()
    {
        // #492: content_size is a bigint. Read into an int, one 10 GB file made every search page and
        // container listing that included it fail.
        DefaultTypeMap.MatchNamesWithUnderscores = true; // as FedoraDB sets it
        var table = new DataTable();
        table.Columns.Add("fedora_id", typeof(string));
        table.Columns.Add("created", typeof(DateTime));
        table.Columns.Add("modified", typeof(DateTime));
        table.Columns.Add("content_size", typeof(long));
        table.Columns.Add("mime_type", typeof(string));
        table.Columns.Add("rdf_type_id", typeof(int));
        var when = new DateTime(2026, 12, 3, 10, 49, 46, DateTimeKind.Utc);
        table.Rows.Add("info:fedora/bm-492-10gb/objects/large-10gb.bin", when, when, TenGigabytes, "application/octet-stream", 4);
        table.Rows.Add("info:fedora/bm-492-10gb/objects/small.txt", when, when, 15L, "text/plain", 4);

        using var reader = table.CreateDataReader();
        var rows = reader.Parse<SearchRowWithType>().ToList();

        rows.Should().HaveCount(2);
        rows[0].FedoraId.Should().Be("info:fedora/bm-492-10gb/objects/large-10gb.bin");
        rows[0].ContentSize.Should().Be(TenGigabytes);
        rows[0].MimeType.Should().Be("application/octet-stream");
        rows[1].ContentSize.Should().Be(15);
    }
}
