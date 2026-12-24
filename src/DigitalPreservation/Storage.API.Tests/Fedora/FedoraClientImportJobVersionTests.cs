using System.Net;
using System.Text;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Storage;
using FakeItEasy;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;
using Storage.API.Fedora.Vocab;
using Storage.Repository.Common;

namespace Storage.API.Tests.Fedora;

/// <summary>
/// Issue #515: before an import, FedoraClient.GetArchivalGroupVersionForImportJob answers "does the
/// group exist, and at what version" without building the group, which loaded every child and took
/// 9 minutes for a 2,800-file group on dev. It keeps the full read's check that Fedora's versions
/// agree with OCFL's.
/// </summary>
public class FedoraClientImportJobVersionTests
{
    private static readonly Uri FedoraRoot = new("http://fedora.test/fcrepo/rest/");
    private const string GroupPath = "ag";
    private const string Memento1 = "20261210175134"; // the one version in the 7.1.0 sample
    private const string Memento2 = "20261211090000";

    [Fact]
    public async Task An_Existing_Group_Gives_Its_Current_Version_Without_Reading_The_Group_Itself()
    {
        var (client, handler) = BuildClient(ocflVersions: [("v1", Memento1)]);

        var result = await client.GetArchivalGroupVersionForImportJob(GroupPath);

        result.Success.Should().BeTrue(result.CodeAndMessage());
        result.Value!.OcflVersion.Should().Be("v1");
        result.Value.MementoTimestamp.Should().Be(Memento1);
        // Only the type (HEAD) and the version list: never a GET of the group, which is what
        // embeds every child's description.
        handler.Requests.Should().BeEquivalentTo(
            [$"HEAD {FedoraRoot}{GroupPath}", $"GET {FedoraRoot}{GroupPath}/fcr:versions"]);
    }

    [Fact]
    public async Task A_Group_Whose_Fedora_Versions_Lag_OCFL_Fails_Rather_Than_Giving_A_Version()
    {
        // OCFL has v2, but Fedora lists only v1's memento: Fedora died between OCFL committing and
        // its own database committing (#459). The full read failed here too.
        var (client, _) = BuildClient(ocflVersions: [("v1", Memento1), ("v2", Memento2)]);

        var result = await client.GetArchivalGroupVersionForImportJob(GroupPath);

        result.Failure.Should().BeTrue();
        result.ErrorMessage.Should().Contain("different number of versions");
    }

    private static (FedoraClient client, RoutingHandler handler) BuildClient((string ocfl, string memento)[] ocflVersions)
    {
        var handler = new RoutingHandler(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fedora", "Samples", "fedora-7.1.0-versions.json")));
        var fedoraOptions = Options.Create(new FedoraOptions
        {
            Root = FedoraRoot,
            AdminUser = "admin",
            AdminPassword = "test-password",
            Bucket = "fedora-bucket",
            OcflS3Prefix = string.Empty
        });
        var converters = new Converters(fedoraOptions, Options.Create(new ConverterOptions { StorageRoot = new Uri("https://storage.test/") }));

        var all = ocflVersions
            .Select(v => new ObjectVersion { OcflVersion = v.ocfl, MementoTimestamp = v.memento, MementoDateTime = DateTime.UtcNow })
            .ToArray();
        var storageMapper = A.Fake<IStorageMapper>();
        A.CallTo(() => storageMapper.GetStorageMap(A<Uri>._, A<string?>._)).Returns(new StorageMap
        {
            Version = all[^1], HeadVersion = all[^1], AllVersions = all,
            StorageType = "S3", Root = "fedora-bucket", ObjectPath = "ag",
            Files = [], Hashes = [], ArchivalGroup = new Uri("https://storage.test/repository/ag")
        });

        var client = new FedoraClient(
            new HttpClient(handler, disposeHandler: false) { BaseAddress = FedoraRoot },
            A.Fake<IStorage>(),
            NullLogger<FedoraClient>.Instance,
            fedoraOptions,
            converters,
            new MemoryCache(new MemoryCacheOptions()),
            storageMapper,
            new FedoraDB(converters, null, NullLogger<FedoraDB>.Instance));
        return (client, handler);
    }

    /// <summary>Fedora for one Archival Group: a HEAD of it, and its fcr:versions. Anything else is 500.</summary>
    private class RoutingHandler(string versionsJson) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!.ToString();
            Requests.Add($"{request.Method} {uri}");
            HttpResponseMessage response;
            if (request.Method == HttpMethod.Head && uri == $"{FedoraRoot}{GroupPath}")
            {
                response = new HttpResponseMessage(HttpStatusCode.OK);
                response.Headers.TryAddWithoutValidation("Link", $"<{RepositoryTypes.ArchivalGroup}>;rel=\"type\"");
            }
            else if (request.Method == HttpMethod.Get && uri == $"{FedoraRoot}{GroupPath}/fcr:versions")
            {
                response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(versionsJson, Encoding.UTF8, "application/ld+json")
                };
            }
            else
            {
                response = new HttpResponseMessage(HttpStatusCode.InternalServerError);
            }
            return Task.FromResult(response);
        }
    }
}
