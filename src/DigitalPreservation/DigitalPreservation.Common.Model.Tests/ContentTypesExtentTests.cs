using DigitalPreservation.Common.Model;
using FluentAssertions;

namespace DigitalPreservation.Common.Model.Tests;

/// <summary>Issue #508: which files have a duration, and which a width and height.</summary>
public class ContentTypesExtentTests
{
    [Theory]
    [InlineData("audio/mpeg", true, false)]
    [InlineData("video/mp4", true, true)]
    [InlineData("image/tiff", false, true)]
    [InlineData("application/ogg", true, false)]
    [InlineData("application/mxf", true, true)]
    [InlineData("audio/wav; codecs=1", true, false)]
    [InlineData("application/pdf", false, false)]
    [InlineData("application/octet-stream", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void Time_Based_And_Spatial(string? contentType, bool timeBased, bool spatial)
    {
        ContentTypes.IsTimeBased(contentType).Should().Be(timeBased);
        ContentTypes.IsSpatial(contentType).Should().Be(spatial);
    }
}
