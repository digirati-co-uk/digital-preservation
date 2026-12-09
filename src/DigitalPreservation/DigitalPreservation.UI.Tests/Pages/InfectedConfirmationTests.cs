using FluentAssertions;
using DigitalPreservation.UI.Pages.Deposits.ImportJobs;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// #551: files in which a virus was found are preserved only once a person has ticked the box. The
/// page checks it on the server as well as in the browser, and the API checks it again.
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
}
