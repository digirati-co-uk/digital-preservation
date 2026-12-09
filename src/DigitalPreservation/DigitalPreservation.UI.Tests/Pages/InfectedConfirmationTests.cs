using FluentAssertions;
using DigitalPreservation.UI.Pages.Deposits.ImportJobs;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// #551: files in which a virus was found are preserved only once a person has ticked the box. The
/// page checks it on the server as well as in the browser, records the tick against the deposit for
/// the files it showed, and the API checks for that record when the job is sent.
/// </summary>
public class InfectedConfirmationTests
{
    [Fact]
    public void Infected_Files_Without_The_Box_Ticked_Are_Refused()
    {
        ImportJobModel.InfectedRefusal(2, confirmInfected: false)
            .Should().Be("A virus was found in 2 file(s). Tick the box to preserve them anyway, or remove them from the deposit.");
    }

    [Fact]
    public void Infected_Files_With_The_Box_Ticked_Go_Ahead()
    {
        ImportJobModel.InfectedRefusal(2, confirmInfected: true).Should().BeNull();
    }

    [Fact]
    public void Nothing_Infected_Needs_No_Box()
    {
        ImportJobModel.InfectedRefusal(0, confirmInfected: false).Should().BeNull();
    }

    [Fact]
    public void The_Tick_Covers_The_Files_The_Page_Showed_By_Name()
    {
        // "-" is what the page sends when the scan named nothing.
        var files = ImportJobModel.InfectedFilesShown(
            ["objects/eicar.com", "objects/unnamed.bin", ""],
            ["Eicar-Test-Signature FOUND", "-", "x"],
            ["e1ca", "-", "y"]);

        files.Select(f => (f.Path, f.VirusFound, f.Digest)).Should().Equal(
            ("objects/eicar.com", "Eicar-Test-Signature FOUND", "e1ca"),
            ("objects/unnamed.bin", null, null));
    }

    [Fact]
    public void No_Files_Shown_Is_Nothing_To_Acknowledge()
    {
        ImportJobModel.InfectedFilesShown(null, null).Should().BeEmpty();
        ImportJobModel.InfectedFilesShown(["objects/a.bin"], null).Should().ContainSingle().Which.VirusFound.Should().BeNull();
    }
}
