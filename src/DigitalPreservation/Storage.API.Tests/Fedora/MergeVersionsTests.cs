using DigitalPreservation.Common.Model.Storage;
using FluentAssertions;
using Storage.API.Fedora;

namespace Storage.API.Tests.Fedora;

/// <summary>
/// #560: a disagreement between Fedora's mementos and OCFL's versions is a failed read with a
/// message, not an exception. As an exception it reached callers as a 500 with an empty body.
/// </summary>
public class MergeVersionsTests
{
    private static ObjectVersion V(string memento, string? ocfl = null) =>
        new() { MementoTimestamp = memento, MementoDateTime = DateTime.UtcNow, OcflVersion = ocfl };

    [Fact]
    public void Matching_Versions_Are_Merged()
    {
        var fedora = new[] { V("20261210100000"), V("20261210110000") };
        var ocfl = new[] { V("20261210100000", "v1"), V("20261210110000", "v2") };

        FedoraClient.MergeVersions(fedora, ocfl).Should().BeNull();
        fedora.Select(v => v.OcflVersion).Should().Equal("v1", "v2");
    }

    [Fact]
    public void A_Different_Number_Of_Versions_Is_Reported_Not_Thrown()
    {
        // The rollback rehearsal's case: OCFL has a version that the restored Fedora index doesn't.
        var fedora = new[] { V("20261210100000") };
        var ocfl = new[] { V("20261210100000", "v1"), V("20261210110000", "v2") };

        var message = FedoraClient.MergeVersions(fedora, ocfl);

        message.Should().StartWith("Fedora reports a different number of versions from OCFL (1 in Fedora, 2 in OCFL)");
        fedora[0].OcflVersion.Should().BeNull("nothing is merged when they disagree");
    }

    [Fact]
    public void A_Different_Memento_Is_Reported_And_Nothing_Is_Merged()
    {
        var fedora = new[] { V("20261210100000"), V("20261210110000") };
        var ocfl = new[] { V("20261210100000", "v1"), V("20261210120000", "v2") };

        FedoraClient.MergeVersions(fedora, ocfl).Should().Contain("different MementoTimestamp 20261210110000");
        fedora.Should().OnlyContain(v => v.OcflVersion == null);
    }
}
