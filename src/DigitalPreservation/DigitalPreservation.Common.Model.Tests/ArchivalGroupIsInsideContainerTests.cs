using DigitalPreservation.Common.Model.Results;
using FluentAssertions;

namespace DigitalPreservation.Common.Model.Tests;

/// <summary>
/// Issue #525: an Archival Group belongs inside a container, never directly under the repository root.
/// </summary>
public class ArchivalGroupIsInsideContainerTests
{
    [Theory]
    [InlineData("container/group")]
    [InlineData("container/group/")]
    [InlineData("/container/group")]
    [InlineData("a/b/c/group")]
    public void A_Path_Inside_A_Container_Is_Allowed(string path)
    {
        PreservedResource.ArchivalGroupIsInsideContainer(path).Success.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("group")]
    [InlineData("group/")]
    [InlineData("/group")]
    [InlineData("//group")]
    public void A_Path_At_The_Root_Is_Refused(string? path)
    {
        var result = PreservedResource.ArchivalGroupIsInsideContainer(path);

        result.Failure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        result.ErrorMessage.Should().Contain("can't be at the repository root").And.Contain("inside a container");
    }
}
