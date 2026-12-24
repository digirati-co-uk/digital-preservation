using DigitalPreservation.Common.Model;
using DigitalPreservation.UI.Features.Preservation;
using DigitalPreservation.UI.Infrastructure;
using DigitalPreservation.UI.Pages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.Extensions.Logging.Abstractions;

namespace DigitalPreservation.UI.Tests.Pages;

/// <summary>
/// Issue #525: the new-deposit form refuses a root-level Archival Group itself, with the same message
/// as the APIs, before it asks them anything.
/// </summary>
public class DepositNewAtRepositoryRootTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task The_Form_Refuses_It_With_The_Shared_Message(bool fromBrowseContext)
    {
        var httpContext = new DefaultHttpContext { Request = { Path = "/DepositNew" } };
        // No mediator: the form must refuse without sending a request, which would throw here.
        var model = new DepositNewModel(null!, NullLogger<DepositNewModel>.Instance)
        {
            PageContext = new PageContext { HttpContext = httpContext },
            TempData = new TempDataDictionary(httpContext, new NoTempData())
        };

        await model.OnPostCreate(
            new NewDepositModel { ArchivalGroupPathUnderRoot = "thing", FromBrowseContext = fromBrowseContext },
            TestContext.Current.CancellationToken);

        model.TempData[TempDataKeys.CreateDepositFail].Should()
            .Be(PreservedResource.ArchivalGroupIsInsideContainer("thing").ErrorMessage);
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
