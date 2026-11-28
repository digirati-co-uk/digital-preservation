using FluentAssertions;
using DigitalPreservation.Common.Model.Transit;
using DigitalPreservation.UI.Pages.Deposits;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// Issue #508: what the metadata dialogue's extent fields become. A bad value refuses the whole save,
/// saying so, rather than being dropped.
/// </summary>
public class EnteredExtentFormTests
{
    private static SetRightsAndAccessFormModel Form(string? duration = null, string? width = null, string? height = null, bool inForm = true) =>
        new() { ExtentInForm = inForm, EnteredDuration = duration, EnteredWidth = width, EnteredHeight = height };

    [Fact]
    public void A_Duration_Is_Read_In_Any_Of_Its_Forms()
    {
        DepositModel.ReadEnteredExtent(Form("45:08")).Extent.Should().Be(new EnteredExtent { Duration = 2708 });
        DepositModel.ReadEnteredExtent(Form("1:02:03.5")).Extent!.Duration.Should().Be(3723.5);
        DepositModel.ReadEnteredExtent(Form("90")).Extent!.Duration.Should().Be(90);
    }

    [Fact]
    public void Width_And_Height_Are_Whole_Pixels()
    {
        DepositModel.ReadEnteredExtent(Form(width: "1920", height: "1080")).Extent
            .Should().Be(new EnteredExtent { PixelWidth = 1920, PixelHeight = 1080 });
    }

    [Theory]
    [InlineData("1920.5", null)]
    [InlineData("0", null)]
    [InlineData(null, "-3")]
    [InlineData("wide", null)]
    public void A_Width_Or_Height_That_Is_Not_A_Whole_Number_Refuses_The_Save(string? width, string? height)
    {
        var (extent, error) = DepositModel.ReadEnteredExtent(Form(width: width, height: height));

        extent.Should().BeNull();
        error.Should().StartWith("Nothing was saved").And.Contain("whole number of pixels");
    }

    [Theory]
    [InlineData("0:00")]
    [InlineData("0")]
    [InlineData("a minute")]
    public void A_Duration_That_Is_Not_One_Refuses_The_Save(string duration)
    {
        var (extent, error) = DepositModel.ReadEnteredExtent(Form(duration));

        extent.Should().BeNull();
        error.Should().StartWith("Nothing was saved").And.Contain($"'{duration}' is not a duration");
    }

    [Fact]
    public void Blank_Fields_Clear_What_Was_Entered_And_A_Form_Without_Them_Changes_Nothing()
    {
        DepositModel.ReadEnteredExtent(Form()).Should().Be(((EnteredExtent?)null, (string?)null));
        DepositModel.ReadEnteredExtent(Form("45:08", inForm: false)).Extent.Should().BeNull();
    }
}
