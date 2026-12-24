using DigitalPreservation.Common.Model.Search;
using DigitalPreservation.UI.Pages;
using FluentAssertions;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// The search page's tabs show counts only when there's something to say. An identity service that
/// didn't answer is something to say, even when nothing else matched (issue #589).
/// </summary>
public class SearchCountsTests
{
    [Fact]
    public void An_Identity_Service_That_Did_Not_Answer_Shows_The_Counts_When_Nothing_Else_Matched()
    {
        SearchModel.ShowCounts(new SearchCollection { IdentifierError = "Identity Service didn't answer" })
            .Should().BeTrue();
    }

    [Fact]
    public void Nothing_Found_Shows_No_Counts()
    {
        SearchModel.ShowCounts(new SearchCollection()).Should().BeFalse();
        SearchModel.ShowCounts(null).Should().BeFalse();
    }

    [Fact]
    public void Any_Match_Shows_The_Counts()
    {
        SearchModel.ShowCounts(new SearchCollection { DepositSearch = new SearchCollectiveDeposit { Total = 1 } })
            .Should().BeTrue();
        SearchModel.ShowCounts(new SearchCollection { FedoraSearch = new SearchCollectiveFedora { Total = 1 } })
            .Should().BeTrue();
    }
}
