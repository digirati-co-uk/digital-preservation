using FluentAssertions;
using DigitalPreservation.UI.Pages.Deposits.ImportJobs;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// RFC 009 decision C (#492): files that weren't fully virus-scanned are preserved only once a
/// person has ticked the box. The page checks it on the server as well as in the browser.
/// </summary>
public class NotScannedConfirmationTests
{
    [Fact]
    public void Not_Scanned_Files_Without_The_Box_Ticked_Are_Refused()
    {
        ImportJobModel.NotScannedRefusal(2, confirmNotScanned: false)
            .Should().Be("2 file(s) were not fully virus-scanned. Tick the box to preserve them anyway.");
    }

    [Fact]
    public void Not_Scanned_Files_With_The_Box_Ticked_Go_Ahead()
    {
        ImportJobModel.NotScannedRefusal(2, confirmNotScanned: true).Should().BeNull();
    }

    [Fact]
    public void Nothing_Not_Scanned_Needs_No_Box()
    {
        ImportJobModel.NotScannedRefusal(0, confirmNotScanned: false).Should().BeNull();
    }
}
