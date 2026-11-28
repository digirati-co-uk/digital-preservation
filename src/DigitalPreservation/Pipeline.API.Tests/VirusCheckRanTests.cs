using FluentAssertions;
using Pipeline.API.Features.Pipeline.Requests;
using Xunit;

namespace Pipeline.API.Tests;

/// <summary>
/// Issue #507: a pipeline run whose virus check didn't happen ends CompletedWithErrors saying so,
/// rather than Completed with every file recorded as clean. VirusCheckProblem is the check it makes
/// on Brunnhilde's ClamAV log.
/// </summary>
public sealed class VirusCheckRanTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "virus-check-ran-" + Guid.NewGuid().ToString("N"));
    private string LogPath => Path.Combine(folder, "viruscheck-log.txt");

    public VirusCheckRanTests() => Directory.CreateDirectory(folder);

    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void A_Scan_That_Ran_Is_No_Problem()
    {
        File.WriteAllText(LogPath, """
            ----------- SCAN SUMMARY -----------
            Known viruses: 8706502
            Engine version: 1.5.4
            Scanned files: 4
            Infected files: 0
            """);

        ProcessPipelineJobHandler.VirusCheckProblem(LogPath).Should().BeNull();
    }

    [Fact]
    public void No_Log_Means_No_Virus_Check()
    {
        ProcessPipelineJobHandler.VirusCheckProblem(LogPath).Should().Contain("didn't run").And.Contain("no log");
    }

    [Fact]
    public void A_Folder_ClamAV_Could_Not_Read_Is_A_Problem_That_Names_It()
    {
        File.WriteAllText(LogPath, """
            /deposit/objects/private: File path check failure: Permission denied. ERROR
            ----------- SCAN SUMMARY -----------
            Infected files: 0
            Total errors: 1
            """);

        ProcessPipelineJobHandler.VirusCheckProblem(LogPath).Should()
            .Contain("couldn't scan 1 path").And.Contain("/deposit/objects/private").And.Contain("Permission denied");
    }

    [Fact]
    public void A_Problem_Speaks_For_This_Run_Only()
    {
        // An earlier run's virus check is left in the METS, so "no file has a virus check" would be untrue.
        ProcessPipelineJobHandler.VirusCheckProblem(LogPath).Should().Contain("this run recorded no virus check");
    }

    [Theory]
    [InlineData("Date scanned: 2026-11-27 08:58:15.671696")]
    [InlineData("----------- SCAN SUMMARY -----------\nInfected files: 0\nTotal errors: 1")]   // clamd unreachable
    [InlineData("----------- SCAN SUMMARY -----------\nKnown viruses: 0\nEngine version: 1.5.5\nInfected files: 0")]
    [InlineData("")]
    public void A_Log_With_No_Scan_In_It_Means_No_Virus_Check(string log)
    {
        File.WriteAllText(LogPath, log);

        ProcessPipelineJobHandler.VirusCheckProblem(LogPath).Should().Contain("didn't run").And.Contain("no completed scan");
    }
}
