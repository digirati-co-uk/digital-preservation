using DigitalPreservation.Common.Model;
using DigitalPreservation.Common.Model.PreservationApi;
using DigitalPreservation.Common.Model.Results;
using DigitalPreservation.UI.Features.Preservation;
using DigitalPreservation.UI.Features.Preservation.Requests;
using DigitalPreservation.UI.Features.Repository.Requests;
using DigitalPreservation.UI.Infrastructure;
using DigitalPreservation.Utils;
using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace DigitalPreservation.UI.Pages;


public class DepositNewModel(IMediator mediator, ILogger<DepositNewModel> logger) : PageModel
{
    public NewDepositModel? NewDeposit { get; set; }
    public void OnGet()
    {
        // list deposits
    }

    public async Task<IActionResult> OnPostCreateForArchivalGroup(string archivalGroupPath, bool export, string? submissionText, string? archivalGroupVersion, CancellationToken cancellationToken)
    {
        var resourcePath = $"{PreservedResource.BasePathElement}/{archivalGroupPath}";
        var result = await mediator.Send(new GetResource(resourcePath), cancellationToken);
        if (result.Success)
        {
            if (archivalGroupVersion.HasText())
            {
                export = true;
            }
            var model = new NewDepositModel
            {
                ArchivalGroupPathUnderRoot = archivalGroupPath,
                ArchivalGroupProposedName = result.Value!.Name!,
                SubmissionText = submissionText,
                Export = export,
                Version = archivalGroupVersion,
                UseObjectTemplate = true
            };
            return await OnPostCreate(model, cancellationToken);
        }
        TempData[TempDataKeys.CreateDepositFail] = result.CodeAndMessage();
        return Page();
    }

    public async Task<IActionResult> OnPostCreate(NewDepositModel newDepositModel, CancellationToken cancellationToken)
    {
        logger.LogDebug("OnPostNewDeposit(NewDepositModel newDepositModel)");
        NewDeposit = newDepositModel;
        Result<Deposit?>? result = null;
        var templateType = TemplateType.None;
        if (newDepositModel.UseBagItTemplate)
        {
            templateType = TemplateType.BagIt;
        }
        else if (newDepositModel.UseObjectTemplate)
        {
            templateType = TemplateType.RootLevel;
        }
        if (newDepositModel.ObjectIdentifier.HasText())
        {
            result = await mediator.Send(new CreateDepositFromIdentifier(newDepositModel.ObjectIdentifier, templateType), cancellationToken);
        }
        else
        {
            if (await ValidateAndNormaliseNewDeposit(newDepositModel, cancellationToken))
            {
                result = await mediator.Send(new CreateDeposit(
                    newDepositModel.ArchivalGroupPathUnderRoot,
                    newDepositModel.ArchivalGroupProposedName,
                    newDepositModel.SubmissionText,
                    templateType,
                    newDepositModel.Export,
                    exportVersion: newDepositModel.Version
                ), cancellationToken);
            }
        }

        if (result == null)
        {
            if (!TempData.ContainsKey(TempDataKeys.CreateDepositFail))
            {
                TempData[TempDataKeys.CreateDepositFail] = "Invalid deposit information";
            }
        }
        else
        {
            if (result is { Success: true })
            {
                return Redirect("/deposits/" + result.Value!.Id!.GetSlug());
            }
            TempData[TempDataKeys.CreateDepositFail] = $"{result.CodeAndMessage()}";
        }
        return Redirect(Request.Path);
    }


    private async Task<bool> ValidateAndNormaliseNewDeposit(NewDepositModel newDepositModel, CancellationToken cancellationToken)
    {
        if (newDepositModel.FromBrowseContext && newDepositModel.ArchivalGroupSlug.HasText())
        {
            newDepositModel.ArchivalGroupPathUnderRoot ??= StringUtils.BuildPath(false,
                newDepositModel.ParentPathUnderRoot, newDepositModel.ArchivalGroupSlug);
        }
        var pathUnderRoot = newDepositModel.ArchivalGroupPathUnderRoot;
        if (pathUnderRoot.IsNullOrWhiteSpace())
        {
            // nothing to validate, as an intended AG has not been specified
            return true;
        }

        var agSlug = pathUnderRoot.GetSlug();
        if(!PreservedResource.ValidSlug(agSlug, out var reason))
        {
            TempData[TempDataKeys.CreateDepositFail] = $"Not a valid path name: {agSlug}; {reason}";
            return false;
        }
        var parentPath = pathUnderRoot.GetParent();
        var insideContainer = PreservedResource.ArchivalGroupIsInsideContainer(pathUnderRoot);
        if (insideContainer.Failure)
        {
            TempData[TempDataKeys.CreateDepositFail] = insideContainer.ErrorMessage;
            return false;
        }
        var validPathResult = PreservedResource.ValidPath(pathUnderRoot);
        if (validPathResult.Failure)
        {
            TempData[TempDataKeys.CreateDepositFail] = $"Path {pathUnderRoot} is invalid: {validPathResult.ErrorMessage}";
            return false;
        }
        
        var archivalGroupRepositoryPath = pathUnderRoot.GetRepositoryPath()!;
        var browsePath = "/browse/" + pathUnderRoot;
        var depositsForArchivalGroupResult = await mediator.Send(new GetDeposits(new DepositQuery{ArchivalGroupPath = archivalGroupRepositoryPath}), cancellationToken);
        if (depositsForArchivalGroupResult.Success)
        {
            if (depositsForArchivalGroupResult.Value == null) // empty list is OK though, and expected a lot of the time
            {
                TempData[TempDataKeys.CreateDepositFail] = "Can't obtain details of existing deposits for the archival group.";
                return false;
            }

            var deposits = depositsForArchivalGroupResult.Value.Deposits;
            if (deposits is { Count: > 0 })
            {
                var activeDeposit = deposits.FirstOrDefault(d => d.Active); // should be SingleOrDefault
                if (activeDeposit is { Active: true })
                {
                    var depositPath = "/deposits/" + activeDeposit.Id!.GetSlug();
                    TempData[TempDataKeys.CreateDepositFail] = "There is already an ACTIVE deposit for the archival group.<br/>" +
                                                    $"<a href=\"{depositPath}\">{depositPath}</a>";
                    return false;
                }
            }
        }
        else
        {
            TempData[TempDataKeys.CreateDepositFail] = "Unable to query for existing deposits: " + depositsForArchivalGroupResult.CodeAndMessage();
            return false;
        }
        
        var existingResourceResult = await mediator.Send(new GetResource(archivalGroupRepositoryPath), cancellationToken);

        if (newDepositModel.FromBrowseContext)
        {
            // User intends to make a NEW deposit
            if (existingResourceResult.ErrorCode != ErrorCodes.NotFound || existingResourceResult.Value != null) // this is belt and braces really
            {
                TempData[TempDataKeys.CreateDepositFail] = "There is already an archival group at " + pathUnderRoot + ".<br/>" +
                                                "<a href=\"" + browsePath + "\">" + pathUnderRoot + "</a></br>" +
                                                "You can visit it to create a new Deposit (and optionally Export).";
                return false;
            }

            var parentRepositoryPath = parentPath.GetRepositoryPath();
            var parentResult = await mediator.Send(new GetResource(parentRepositoryPath!), cancellationToken);
            if(parentResult.ErrorCode == ErrorCodes.NotFound || parentResult.Value == null)
            {
                TempData[TempDataKeys.CreateDepositFail] = "There is no parent resource at " + parentRepositoryPath + ".";
                return false;
            }
            var parent = parentResult.Value;
            if (parent is not Container)
            {
                TempData[TempDataKeys.CreateDepositFail] = "The parent resource at " + parentRepositoryPath + " is not a Container.";
                return false;
            }

            if (parent.PartOf != null)
            {
                TempData[TempDataKeys.CreateDepositFail] = "The parent resource is already inside an Archival Group:<br/>" +
                                                "See <a href=\"/browse/" + parent.PartOf.GetPathUnderRoot() + "\">parent.PartOf.GetPathUnderRoot()</a>";
                return false;
            }

            return true;
        }

        if (existingResourceResult.Value is ArchivalGroup && existingResourceResult.ErrorCode.IsNullOrWhiteSpace())
        {
            return true;
        }
        if (existingResourceResult is { Value: ArchivalGroup, ErrorCode: not null })
        {
            return true;
        }
        TempData[TempDataKeys.CreateDepositFail] = "We expected to create a deposit for an existing Archival Group," +
                                        "but " + archivalGroupRepositoryPath + " could not be found.<br/>";
        return false;
    }
}
