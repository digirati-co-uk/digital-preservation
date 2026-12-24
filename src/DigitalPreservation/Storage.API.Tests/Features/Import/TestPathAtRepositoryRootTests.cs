using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.Results;
using FakeItEasy;
using Storage.API.Fedora;
using Storage.API.Fedora.Model;
using Storage.API.Features.Import.Requests;

namespace Storage.API.Tests.Features.Import;

/// <summary>
/// Issue #525: test-path is what the deposit page and the diff ask "can an Archival Group go here?",
/// so it must refuse a path directly under the repository root, as the import does.
/// </summary>
public class TestPathAtRepositoryRootTests
{
    private readonly IFedoraClient fedoraClient = A.Fake<IFedoraClient>();

    [Theory]
    [InlineData("thing")]
    [InlineData("thing/")]
    public async Task A_Path_At_The_Repository_Root_Is_Refused_Without_Asking_Fedora(string path)
    {
        var result = await Handle(path);

        result.Failure.Should().BeTrue();
        result.ErrorCode.Should().Be(ErrorCodes.BadRequest);
        result.ErrorMessage.Should().Contain("can't be at the repository root");
        A.CallTo(fedoraClient).MustNotHaveHappened();
    }

    [Fact]
    public async Task A_Path_Inside_A_Container_Is_Still_Put_To_Fedora()
    {
        A.CallTo(() => fedoraClient.GetValidatedArchivalGroupForImportJob("cc/thing", A<Transaction?>._))
            .Returns(Result.Ok<ArchivalGroup>(null));

        var result = await Handle("cc/thing");

        result.Success.Should().BeTrue();
        A.CallTo(() => fedoraClient.GetValidatedArchivalGroupForImportJob("cc/thing", A<Transaction?>._))
            .MustHaveHappenedOnceExactly();
    }

    private Task<Result<ArchivalGroup?>> Handle(string path) =>
        new GetValidatedArchivalGroupForImportJobHandler(fedoraClient)
            .Handle(new GetValidatedArchivalGroupForImportJob(path), TestContext.Current.CancellationToken);
}
