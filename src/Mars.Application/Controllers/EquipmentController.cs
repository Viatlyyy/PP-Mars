using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[Authorize]
[Route("equipment")]
[RequestSizeLimit(54 * 1024 * 1024)]
[RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 128, ValueLengthLimit = 16384)]
public sealed class EquipmentController(EquipmentQueries queries, EquipmentCommands commands,
    EquipmentTransactions transactions, CurrentAccount current) : Controller
{
    private string BasePath => Url.Content("~/equipment");

    [HttpGet("")]
    [SessionActivity]
    public Task<IActionResult> Index([FromQuery] EquipmentQuery query, string? panel, CancellationToken cancellation) =>
        ListAsync(false, query, panel, cancellation);

    [HttpGet("references")]
    [SessionActivity]
    [Authorize(Policy = MarsPolicies.ManageAccounts)]
    public Task<IActionResult> References([FromQuery] EquipmentQuery query, string? panel, CancellationToken cancellation) =>
        ListAsync(true, query, panel, cancellation);

    [HttpGet("{id:long}")]
    [SessionActivity]
    public async Task<IActionResult> Detail(long id, [FromQuery] EquipmentDetailQuery query, string? back,
        string? panel, Guid? attachmentId, Guid? replaceId, CancellationToken cancellation)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (panel is "documents-upload" or "documents-hide")
            query.Tab ??= "documents";
        try
        {
            var page = await ReadDetailAsync(actor, id, query, back, cancellation);
            if (page is null)
                return NotFound();
            if (!string.IsNullOrEmpty(panel))
            {
                if (!EquipmentCommands.IsAction(panel) && panel is not ("documents-upload" or "documents-hide"))
                    return NotFound();
                if (!page.CanEdit || panel is "promote" or "demote" && !page.CanChangeMode ||
                    page.Machine.Mode == EquipmentMode.Reference && EquipmentCommands.IsAction(panel) &&
                        panel is not ("source" or "promote" or "restore") ||
                    page.Machine.IsArchived && panel != "restore")
                    return Forbid();
                page.Panel = panel;
                page.Input = EquipmentInput.From(page.Machine);
                if (panel is "documents-upload")
                {
                    if (replaceId is { } replace && !await queries.IsOwnedAttachmentAsync(id, replace, cancellation))
                        return NotFound();
                    page.UploadInput = new EquipmentDocumentUploadInput
                    {
                        Version = page.Machine.Version, CommandId = Guid.NewGuid(),
                        Documents = [new EquipmentDocumentInput { ReplaceId = replaceId }]
                    };
                }
                else if (panel is "documents-hide")
                {
                    if (attachmentId is not { } file || !await queries.IsOwnedAttachmentAsync(id, file, cancellation))
                        return NotFound();
                    page.HideInput = new EquipmentDocumentHideInput { Version = page.Machine.Version };
                    page.HideAttachmentId = attachmentId;
                }
                else
                    await queries.FillOptionsAsync(page, actor.Account, cancellation);
            }
            page.Feedback = TempData["EquipmentFeedback"] as string;
            return View("Detail", page);
        }
        catch (EquipmentProblem problem)
        {
            return AccessProblem(problem) ?? StatusCode(problem.Status);
        }
    }

    [HttpPost("create")]
    public Task<IActionResult> Create([FromQuery] EquipmentQuery query, [FromForm] EquipmentInput input,
        CancellationToken cancellation) => CreateAsync(false, query, input, cancellation);

    [HttpPost("references/create")]
    [Authorize(Policy = MarsPolicies.ManageAccounts)]
    public Task<IActionResult> CreateReference([FromQuery] EquipmentQuery query, [FromForm] EquipmentInput input,
        CancellationToken cancellation) => CreateAsync(true, query, input, cancellation);

    [HttpPost("{id:long}/{command}")]
    public async Task<IActionResult> Change(long id, string command, [FromQuery] EquipmentDetailQuery query, string? back,
        [FromForm] EquipmentInput input, CancellationToken cancellation)
    {
        if (!EquipmentCommands.IsAction(command))
            return NotFound();
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!EquipmentAccess.CanEdit(actor.Account) || command is "promote" or "demote" && !actor.Account.IsGlobal)
            return Forbid();
        try
        {
            await transactions.RunAsync(actor, fresh => transactions.LockEquipmentAsync(fresh, id, null, cancellation, write: false),
                cancellation, write: false);
            EnsureModel(input, command is not ("archive" or "demote"));
            await commands.ChangeAsync(actor, id, command, input, cancellation);
            if (command == "source")
                query.Tab = "sources";
            query.Normalize();
            var path = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString($"{BasePath}/{id}",
                new Dictionary<string, string?> { ["back"] = EquipmentNavigation.Back(BasePath, back, actor.Account.IsGlobal), ["tab"] = query.Tab });
            return Saved(path, "Изменения сохранены.");
        }
        catch (EquipmentProblem problem)
        {
            if (AccessProblem(problem) is { } access)
                return access;
            try
            {
                await commands.AuditRejectedAsync(actor, id, command, problem, cancellation);
                var page = await ReadDetailAsync(actor, id, query, back, cancellation);
                if (page is null)
                    return NotFound();
                await queries.FillOptionsAsync(page, actor.Account, cancellation);
                page.Panel = command;
                page.Input = input;
                SetProblem(problem);
                return View("Detail", page);
            }
            catch (EquipmentProblem denied) when (AccessProblem(denied) is not null)
            {
                return AccessProblem(denied)!;
            }
        }
    }

    private async Task<IActionResult> ListAsync(bool references, EquipmentQuery query, string? panel,
        CancellationToken cancellation)
    {
        if (current.Value is not { } account)
            return Challenge();
        var creating = panel == "new";
        if (creating && !EquipmentAccess.CanEdit(account))
            return Forbid();
        var page = await queries.ListAsync(account, BasePath, references, query, creating, cancellation);
        if (Request.Headers["X-Equipment-Fragment"] == "list")
            return PartialView("_Results", page);
        page.Feedback = TempData["EquipmentFeedback"] as string;
        if (creating)
            page.Input = new EquipmentInput { CommandId = Guid.NewGuid(), SiteId = query.SiteId };
        return View("Index", page);
    }

    private async Task<IActionResult> CreateAsync(bool reference, EquipmentQuery query, EquipmentInput input,
        CancellationToken cancellation)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!EquipmentAccess.CanEdit(actor.Account) || reference && !actor.Account.IsGlobal)
            return Forbid();
        try
        {
            EnsureModel(input, true);
            var id = await commands.CreateAsync(actor, reference, input, cancellation);
            query.Normalize(reference);
            var origin = new EquipmentListPage(BasePath, reference, query);
            return Saved(origin.Detail(id), "Паспорт сохранён.");
        }
        catch (EquipmentProblem problem)
        {
            if (AccessProblem(problem) is { } access)
                return access;
            try
            {
                await commands.AuditRejectedAsync(actor, null, "create", problem, cancellation);
            }
            catch (EquipmentProblem denied) when (AccessProblem(denied) is not null)
            {
                return AccessProblem(denied)!;
            }
            var page = await queries.ListAsync(actor.Account, BasePath, reference, query, true, cancellation);
            page.Input = input;
            SetProblem(problem);
            return View("Index", page);
        }
    }

    private Task<EquipmentDetailPage?> ReadDetailAsync(EquipmentActor actor, long id, EquipmentDetailQuery query, string? back,
        CancellationToken cancellation) => transactions.RunAsync(actor, async fresh =>
    {
        var machine = await transactions.LockEquipmentAsync(fresh, id, null, cancellation, write: false);
        query.MaintenanceBack = MaintenanceNavigation.TaskReturn(HttpContext, query.MaintenanceBack);
        var backUrl = EquipmentNavigation.Back(BasePath, back, fresh.Account.IsGlobal);
        if (back is null && machine.Mode == EquipmentMode.Reference)
            backUrl = BasePath + "/references";
        return await queries.DetailAsync(fresh.Account, id, BasePath, backUrl, query, cancellation);
    }, cancellation, write: false);

    private void EnsureModel(EquipmentInput input, bool acceptsSource)
    {
        if (!ModelState.IsValid || !Request.HasFormContentType)
            throw new EquipmentProblem("Проверьте значения формы.");
        if (Request.Form.Files.Count != (acceptsSource && input.Source.File is not null ? 1 : 0))
            throw new EquipmentProblem("Файл должен быть выбран в поле источника.", "Source.File");
    }

    private void SetProblem(EquipmentProblem problem)
    {
        foreach (var entry in ModelState.Values.Where(entry => entry.Errors.Count > 0))
        {
            entry.Errors.Clear();
            entry.Errors.Add("Проверьте значение поля.");
        }
        ModelState.AddModelError(problem.Field, problem.Message);
        Response.StatusCode = problem.Status;
    }

    private IActionResult Saved(string path, string message)
    {
        TempData["EquipmentFeedback"] = message;
        Response.Headers.Location = path;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private IActionResult? AccessProblem(EquipmentProblem problem) => problem.Status switch
    {
        StatusCodes.Status401Unauthorized => Challenge(), StatusCodes.Status403Forbidden => Forbid(),
        StatusCodes.Status404NotFound => NotFound(), _ => null
    };
}
