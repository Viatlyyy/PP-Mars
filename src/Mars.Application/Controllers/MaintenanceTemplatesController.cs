using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Controllers;

[Authorize]
[Route("maintenance/templates")]
[RequestSizeLimit(192 * 1024)]
[RequestFormLimits(ValueCountLimit = 150, ValueLengthLimit = 12000)]
public sealed class MaintenanceTemplatesController(EquipmentTransactions transactions, MaintenanceTemplateCommands commands,
    MaintenancePlanningProofs proofs) : Controller
{
    private const int PageSize = 25;

    [HttpGet("")]
    [SessionActivity]
    public async Task<IActionResult> Index(long? siteId, string? search, bool archived, int page = 1, string? returnUrl = null,
        CancellationToken cancellation = default)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!ModelState.IsValid || page is < 1 or > int.MaxValue / PageSize)
            return BadRequest("Проверьте параметры списка шаблонов.");
        try
        {
            var result = await transactions.RunAsync(actor, async fresh =>
            {
                MaintenancePlanningCommands.RequireCoordinator(fresh);
                if (siteId is not null && !fresh.Account.Includes(siteId))
                    throw EquipmentTransactions.Missing();
                search = EquipmentProof.Text(search, 0, 100, "Search");
                var query = commands.Visible(fresh).AsNoTracking().Where(row => row.IsActive != archived &&
                    (siteId == null || row.SiteId == siteId));
                if (search is not null)
                {
                    var pattern = MaintenancePlanningRules.Pattern(search);
                    query = query.Where(row => EF.Functions.ILike(EF.Functions.Collate(row.Name, "und-x-icu"), pattern, "\\") ||
                        EF.Functions.ILike(EF.Functions.Collate(row.EquipmentType!, "und-x-icu"), pattern, "\\"));
                }
                var sites = SiteChoices(fresh);
                var siteNames = sites.ToDictionary(site => site.Id, site => site.Name);
                var count = await query.CountAsync(cancellation);
                var rows = await query.OrderBy(row => row.Name).ThenBy(row => row.Id).Skip((page - 1) * PageSize).Take(PageSize)
                    .Select(row => new { row.Id, row.Name, row.EquipmentType, row.SiteId, row.IsActive }).ToArrayAsync(cancellation);
                return new MaintenanceTemplatePage(rows.Select(row => new MaintenanceTemplateRow(row.Id, row.Name, row.EquipmentType,
                    siteNames[row.SiteId], row.IsActive)).ToArray(), sites, siteId, search, archived, page, count, Back(returnUrl));
            }, cancellation, write: false);
            return View(result);
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    [HttpGet("create")]
    [SessionActivity]
    public Task<IActionResult> Create(string? returnUrl, CancellationToken cancellation) =>
        ReadAsync(null, returnUrl, cancellation);

    [HttpGet("{id:long}/edit")]
    [SessionActivity]
    public Task<IActionResult> Edit(long id, string? returnUrl, CancellationToken cancellation) =>
        ReadAsync(id, returnUrl, cancellation);

    [HttpPost("create")]
    [SessionActivity]
    public Task<IActionResult> Create([FromForm] MaintenanceTemplateInput input, [FromForm] string? intent,
        [FromQuery] string? returnUrl, CancellationToken cancellation) =>
        SubmitAsync(null, false, input, intent, returnUrl, cancellation);

    [HttpPost("{id:long}/edit")]
    [SessionActivity]
    public Task<IActionResult> Edit(long id, [FromForm] MaintenanceTemplateInput input, [FromForm] string? intent,
        [FromQuery] string? returnUrl, CancellationToken cancellation) =>
        SubmitAsync(id, false, input, intent, returnUrl, cancellation);

    [HttpPost("{id:long}/archive")]
    [SessionActivity]
    public Task<IActionResult> Archive(long id, [FromForm] MaintenanceTemplateInput input, [FromQuery] string? returnUrl,
        CancellationToken cancellation) => SubmitAsync(id, true, input, null, returnUrl, cancellation);

    [HttpGet("create/status")]
    public Task<IActionResult> CreateStatus(Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(null, false, commandId, returnUrl, cancellation);

    [HttpGet("{id:long}/edit/status")]
    public Task<IActionResult> EditStatus(long id, Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(id, false, commandId, returnUrl, cancellation);

    [HttpGet("{id:long}/archive/status")]
    public Task<IActionResult> ArchiveStatus(long id, Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(id, true, commandId, returnUrl, cancellation);

    private async Task<IActionResult> ReadAsync(long? id, string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        try
        {
            var page = await transactions.RunAsync(actor, fresh => BuildAsync(fresh, id, null, false, returnUrl, ct), ct, write: false);
            return View("Edit", page);
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<IActionResult> SubmitAsync(long? id, bool archive, MaintenanceTemplateInput input, string? intent,
        string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        var status = StatusCodes.Status200OK;
        try
        {
            if (intent is null or "" or "save")
            {
                if (ModelState.IsValid)
                {
                    var result = await commands.SaveAsync(actor, id, archive, input, ct);
                    var url = ResultUrl(result, archive, returnUrl);
                    if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                        return Ok(new { id = result, url });
                    Response.Headers.Location = url;
                    return StatusCode(StatusCodes.Status303SeeOther);
                }
                status = StatusCodes.Status422UnprocessableEntity;
            }
            else if (MaintenancePlanningController.EditItems(input.Items, intent))
                ModelState.Remove("Items");
        }
        catch (EquipmentProblem problem)
        {
            if (problem.Status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
                return Failure(problem);
            status = problem.Status;
            ModelState.AddModelError(problem.Field, problem.Message);
        }
        try
        {
            var page = await transactions.RunAsync(actor, fresh => BuildAsync(fresh, id, input, archive, returnUrl, ct), ct, write: false);
            Response.StatusCode = status;
            return View("Edit", page);
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<IActionResult> StatusAsync(long? id, bool archive, Guid key, string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!ModelState.IsValid || key == Guid.Empty)
            return BadRequest();
        try
        {
            var result = await commands.FindReceiptAsync(actor, id, archive, key, ct);
            return result is { } templateId
                ? Ok(new { state = "committed", id = templateId, url = ResultUrl(templateId, archive, returnUrl) })
                : Ok(new { state = "unknown", message = "Результат пока не подтверждён. Можно повторить отправку той же формы." });
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<MaintenanceTemplateEditPage> BuildAsync(EquipmentActor actor, long? id, MaintenanceTemplateInput? input,
        bool archive, string? returnUrl, CancellationToken ct)
    {
        MaintenancePlanningCommands.RequireCoordinator(actor);
        var row = id is { } key ? await commands.Visible(actor).AsNoTracking()
            .SingleOrDefaultAsync(item => item.Id == key, ct) ?? throw EquipmentTransactions.Missing() : null;
        if (input is null)
        {
            input = new()
            {
                CommandId = Guid.NewGuid(), Name = row?.Name, EquipmentType = row?.EquipmentType,
                SiteId = row?.SiteId ?? (actor.Account.Sites.Length == 1 ? actor.Account.Sites[0].Id : null),
                VersionProof = row is null ? null : proofs.Template(actor.Account.Id, row),
                Items = row is null ? [""] : MaintenanceChecklist.Parse(row.Checklist, allowEmpty: true)
                    .Select(item => item.Description).ToList()
            };
            if (input.Items.Count == 0)
                input.Items.Add("");
        }
        else if (archive)
        {
            input.SiteId = row!.SiteId;
            input.Name = row.Name;
            input.EquipmentType = row.EquipmentType;
            input.Items = MaintenanceChecklist.Parse(row.Checklist, allowEmpty: true).Select(item => item.Description).ToList();
        }
        return new(input, SiteChoices(actor), id, row?.IsActive ?? true, Back(returnUrl));
    }

    private static MaintenancePlanChoice[] SiteChoices(EquipmentActor actor) =>
        actor.Account.Sites.Select(site => new MaintenancePlanChoice(site.Id, site.Name)).ToArray();

    private string Back(string? returnUrl) => MaintenanceNavigation.SafeReturn(HttpContext, returnUrl);

    private string ResultUrl(long id, bool archive, string? returnUrl) => QueryHelpers.AddQueryString(
        archive ? Url.Content("~/maintenance/templates?archived=true") : Url.Content("~/maintenance/templates/") + id + "/edit",
        "returnUrl", Back(returnUrl));

    private IActionResult Failure(EquipmentProblem problem) => problem.Status switch
    {
        StatusCodes.Status401Unauthorized => Challenge(),
        StatusCodes.Status403Forbidden => StatusCode(problem.Status, problem.Message),
        StatusCodes.Status404NotFound => NotFound(),
        _ => StatusCode(problem.Status, problem.Message)
    };
}
