using Microsoft.Extensions.Logging;
using System.Text;
using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.Common.Model.Transit.Extensions.Metadata;
using DigitalPreservation.Utils;
using DigitalPreservation.Workspace;
using FakeItEasy;
using Storage.Repository.Common;

namespace Preservation.API.Tests.Workspace;

/// <summary>
/// Issue #556: what ClamAV reports has to be recorded on the file it reported, whatever the file is
/// called, and on no other.
/// </summary>
public class MetadataReaderVirusPathTests
{
    private static readonly Uri Root = new("https://example.org/deposits/dep-1");
    private static readonly DateTime ScannedAt = new(2026, 10, 13, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("objects/evil:1.exe", "objects/evil", "objects/clean.txt")]          // colon in the file name
    [InlineData("objects/a:b/evil.exe", "objects/a:b/clean.txt", "objects/a")]       // colon in a folder name
    [InlineData("objects/evil: 1.exe", "objects/evil", "objects/clean.txt")]         // colon and space
    [InlineData("objects/a.exe", "objects/a.exe.bak", "objects/sub/objects/a.exe")]  // its path is part of others
    [InlineData("images/evil.exe", "text/clean.txt", "text/evil.exe")]               // no objects folder
    public async Task A_Detection_Is_Recorded_On_That_File_And_The_Rest_Are_Clean(string infected, params string[] clean)
    {
        var reader = await Read($"/packing/bc-1/{infected}: Eicar-Signature FOUND", "/packing/bc-1", [infected, .. clean]);

        var scan = ScanFor(reader, infected);
        scan.HasVirus.Should().BeTrue();
        scan.VirusFound.Should().Be(" Eicar-Signature FOUND");
        foreach (var path in clean)
        {
            ShouldBeClean(ScanFor(reader, path));
        }
    }

    [Theory]
    [InlineData("objects/evil.exe", "objects/clean.txt")]
    [InlineData("images/evil.exe", "text/evil.exe")]
    public async Task A_Detection_Is_Recorded_On_That_File_When_The_Tools_Report_Different_Roots(string infected, string clean)
    {
        var reader = await Read($"/elsewhere/{infected}: Eicar-Signature FOUND", "bc-1", infected, clean);

        ScanFor(reader, infected).HasVirus.Should().BeTrue();
        ShouldBeClean(ScanFor(reader, clean));
    }

    [Theory]
    [InlineData("objects/a: b.txt", "objects/a: b.txt", "Access denied.")]
    [InlineData("objects/a: b", "objects/a: b/c.txt", "File path check failure: Permission denied.")] // a folder
    [InlineData("objects/ab.txt", "objects/ab.txt", "File path check failure: Permission denied.")]
    public async Task A_File_ClamAV_Could_Not_Read_Is_Not_Scanned_Whatever_Its_Name(string reported, string unread, string reason)
    {
        var reader = await Read($"/packing/bc-1/{reported}: {reason} ERROR", "/packing/bc-1", unread, "objects/a", "objects/clean.txt");

        var scan = ScanFor(reader, unread);
        scan.NotScanned.Should().BeTrue();
        scan.HasVirus.Should().BeFalse();
        scan.VirusFound.Should().Be($" {reason} ERROR");
        ShouldBeClean(ScanFor(reader, "objects/a"));
        ShouldBeClean(ScanFor(reader, "objects/clean.txt"));
    }

    [Fact]
    public async Task A_Detection_That_Matches_No_Scanned_File_Is_Logged()
    {
        var logger = A.Fake<ILogger>();

        await MetadataReader.Create(
            FakeDepositStorage(Log("/packing/bc-1/objects/gone.exe: Eicar-Signature FOUND"), Csv("/packing/bc-1", "objects/a.txt")),
            Root, logger);

        A.CallTo(logger).Where(call => call.Method.Name == "Log"
                && call.GetArgument<LogLevel>(0) == LogLevel.Warning
                && call.GetArgument<object>(2)!.ToString()!.Contains("objects/gone.exe"))
            .MustHaveHappenedOnceExactly();
    }

    private static void ShouldBeClean(VirusScanMetadata scan)
    {
        scan.HasVirus.Should().BeFalse();
        scan.NotScanned.Should().BeFalse();
    }

    private static Task<MetadataReader> Read(string logLine, string siegfriedRoot, params string[] files) =>
        MetadataReader.Create(FakeDepositStorage(Log(logLine), Csv(siegfriedRoot, files)), Root);

    private static string Log(string line) =>
        $"{line}\n----------- SCAN SUMMARY -----------\nKnown viruses: 8695693\nEngine version: 1.4.3\nInfected files: 1\n";

    private static string Csv(string root, params string[] files) =>
        "filename,filesize,modified,errors,sha256,namespace,id,format,version,mime,class,basis,warning\n"
        + string.Join("\n", files.Select(file =>
            $"{root}/{file},12,2026-10-13T08:00:00Z,,abc123,pronom,x-fmt/111,Plain Text File,,text/plain,Text,extension match txt,"));

    private static VirusScanMetadata ScanFor(MetadataReader reader, string localPath)
    {
        var file = new WorkingFile { LocalPath = localPath, Name = localPath.GetSlug() };
        reader.Decorate(file);
        return file.Metadata.OfType<VirusScanMetadata>().Should().ContainSingle(localPath + " has one virus check").Subject;
    }

    private static IStorage FakeDepositStorage(string virusLog, string siegfriedCsv)
    {
        var storage = A.Fake<IStorage>();

        A.CallTo(() => storage.Exists(A<Uri>._)).Returns(false);
        A.CallTo(() => storage.GetListing(A<Uri>._, A<string>._)).Returns(new List<Uri>());
        A.CallTo(() => storage.GetStream(A<Uri>._)).ReturnsLazily(() =>
            Result.FailNotNull<(Stream? ResponseStream, DateTime LastModified)>(ErrorCodes.NotFound, "no such file"));

        var brunnhilde = Root.AppendEscapedSlug("metadata").AppendEscapedSlug("brunnhilde");
        var virusLogUri = brunnhilde.AppendEscapedSlug("logs").AppendEscapedSlug("viruscheck-log.txt");
        var report = brunnhilde.AppendEscapedSlug("report.html");
        var siegfried = brunnhilde.AppendEscapedSlug("siegfried.csv");

        A.CallTo(() => storage.Exists(report)).Returns(true);

        A.CallTo(() => storage.GetStream(virusLogUri))
            .ReturnsLazily(() => Found(virusLog, ScannedAt));
        A.CallTo(() => storage.GetStream(siegfried))
            .ReturnsLazily(() => Found(siegfriedCsv, ScannedAt.AddMinutes(-1)));

        return storage;
    }

    private static Result<(Stream? ResponseStream, DateTime LastModified)> Found(string content, DateTime lastModified)
        => Result.OkNotNull<(Stream? ResponseStream, DateTime LastModified)>(
            (new MemoryStream(Encoding.UTF8.GetBytes(content)), lastModified));
}
