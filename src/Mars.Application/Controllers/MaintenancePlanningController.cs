using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Controllers;

[Authorize]
[Route("maintenance")]
[RequestSizeLimit(192 * 1024)]
[RequestFormLimits(ValueCountLimit = 150, ValueLengthLimit = 12000)]
public sealed class MaintenancePlanningController(MarsDbContext db, EquipmentTransactions transactions,
    MaintenancePlanningCommands commands, MaintenancePlanningProofs proofs, TimeProvider time) : Controller
{
    [HttpGet("create")]
    [SessionActivity]
    public Task<IActionResult> Create(long? equipmentId, DateOnly? day, string? returnUrl, CancellationToken cancellation) =>
        ReadAsync(null, null, equipmentId, day, returnUrl, cancellation);

    [HttpGet("{id:long}/edit")]
    [SessionActivity]
    public Task<IActionResult> Edit(long id, string? returnUrl, CancellationToken cancellation) =>
        ReadAsync(id, null, null, null, returnUrl, cancellation);

    [HttpGet("{id:long}/follow-up")]
    [SessionActivity]
    public Task<IActionResult> FollowUp(long id, string? returnUrl, CancellationToken cancellation) =>
        ReadAsync(null, id, null, null, returnUrl, cancellation);

    [HttpPost("create")]
    [SessionActivity]
    public Task<IActionResult> Create([FromForm] MaintenancePlanInput input, [FromForm] string? intent, [FromQuery] string? returnUrl,
        CancellationToken cancellation) => SubmitAsync(null, null, input, intent, returnUrl, cancellation);

    [HttpPost("{id:long}/edit")]
    [SessionActivity]
    public Task<IActionResult> Edit(long id, [FromForm] MaintenancePlanInput input, [FromForm] string? intent, [FromQuery] string? returnUrl,
        CancellationToken cancellation) => SubmitAsync(id, null, input, intent, returnUrl, cancellation);

    [HttpPost("{id:long}/follow-up")]
    [SessionActivity]
    public Task<IActionResult> FollowUp(long id, [FromForm] MaintenancePlanInput input, [FromForm] string? intent, [FromQuery] string? returnUrl,
        CancellationToken cancellation) => SubmitAsync(null, id, input, intent, returnUrl, cancellation);

    [HttpGet("create/status")]
    public Task<IActionResult> CreateStatus(Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(null, null, commandId, returnUrl, cancellation);

    [HttpGet("{id:long}/edit/status")]
    public Task<IActionResult> EditStatus(long id, Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(id, null, commandId, returnUrl, cancellation);

    [HttpGet("{id:long}/follow-up/status")]
    public Task<IActionResult> FollowUpStatus(long id, Guid commandId, string? returnUrl, CancellationToken cancellation) =>
        StatusAsync(null, id, commandId, returnUrl, cancellation);

    private async Task<IActionResult> ReadAsync(long? id, long? relatedId, long? machineId, DateOnly? day,
        string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!ModelState.IsValid)
            return BadRequest("Проверьте параметры формы планирования.");
        try
        {
            var page = await transactions.RunAsync(actor, async fresh =>
            {
                var parent = await Parent(fresh, id ?? relatedId, ct);
                RequireForm(parent, id, relatedId);
                var input = new MaintenancePlanInput
                {
                    CommandId = Guid.NewGuid(), EquipmentId = parent?.EquipmentId ?? machineId, Version = parent?.Version
                };
                if (id is not null)
                {
                    input.AdjustInProgress = parent!.Status == MaintenanceStatus.InProgress;
                    input.Title = parent.Title;
                    input.Notes = parent.Notes;
                    input.AssigneeId = parent.AssigneeId;
                    input.TemplateId = parent.TemplateId;
                    input.PlannedStart = MaintenancePlanningRules.MoscowInput(parent.PlannedStartAt);
                    input.PlannedEnd = MaintenancePlanningRules.MoscowInput(parent.PlannedEndAt);
                    input.PlannedMinutes = parent.PlannedMinutes;
                    input.Items = MaintenanceChecklist.Parse(parent.Checklist).Select(item => item.Description).ToList();
                }
                else
                {
                    input.Items.Add("");
                    input.PlannedStart = DefaultStart(day);
                }
                return await BuildAsync(fresh, id, relatedId, parent, input, returnUrl, "choose-equipment", null, ct);
            }, ct, write: false);
            return View("Plan", page);
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<IActionResult> SubmitAsync(long? id, long? relatedId, MaintenancePlanInput input,
        string? intent, string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        MaintenanceOverlapWarning? warning = null;
        var status = StatusCodes.Status200OK;
        try
        {
            if (intent is null or "" or "save")
            {
                if (ModelState.IsValid)
                {
                    var receipt = await commands.SaveAsync(actor, id, relatedId, input, ct);
                    var url = DetailUrl(receipt.Id, returnUrl);
                    if (Request.Headers["X-Requested-With"] == "XMLHttpRequest")
                        return Ok(new { url, receipt.Id, receipt.Version });
                    Response.Headers.Location = url;
                    return StatusCode(StatusCodes.Status303SeeOther);
                }
                status = StatusCodes.Status422UnprocessableEntity;
            }
        }
        catch (MaintenanceOverlapProblem problem)
        {
            warning = problem.Warning;
            input.OverlapToken = warning.Token;
            ModelState.Remove("OverlapToken");
            ModelState.AddModelError("OverlapReason", problem.Message);
            status = StatusCodes.Status409Conflict;
        }
        catch (EquipmentProblem problem)
        {
            if (problem.Status is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
                return Failure(problem);
            ModelState.AddModelError(problem.Field, problem.Message);
            status = problem.Status;
        }

        try
        {
            var page = await transactions.RunAsync(actor, async fresh =>
            {
                var parent = await Parent(fresh, id ?? relatedId, ct);
                if (status == StatusCodes.Status200OK)
                    RequireForm(parent, id, relatedId);
                try
                {
                    return await BuildAsync(fresh, id, relatedId, parent, input, returnUrl, intent, warning, ct);
                }
                catch (EquipmentProblem problem) when (problem.Status is StatusCodes.Status409Conflict or StatusCodes.Status422UnprocessableEntity)
                {
                    ModelState.AddModelError(problem.Field, problem.Message);
                    status = problem.Status;
                    return await BuildAsync(fresh, id, relatedId, parent, input, returnUrl, null, warning, ct);
                }
            }, ct, write: false);
            Response.StatusCode = status;
            return View("Plan", page);
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<IActionResult> StatusAsync(long? id, long? relatedId, Guid commandId, string? returnUrl, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (!ModelState.IsValid || commandId == Guid.Empty)
            return BadRequest();
        try
        {
            var receipt = await commands.FindReceiptAsync(actor, id, relatedId, commandId, ct);
            return receipt is null
                ? Ok(new { state = "unknown", message = "Результат пока не подтверждён. Можно повторить отправку той же формы." })
                : Ok(new { state = "committed", url = DetailUrl(receipt.Id, returnUrl), receipt.Id, receipt.Version });
        }
        catch (EquipmentProblem problem)
        {
            return Failure(problem);
        }
    }

    private async Task<MaintenanceTask?> Parent(EquipmentActor actor, long? id, CancellationToken ct)
    {
        var parent = id is { } key
            ? await db.VisibleMaintenance(actor.Account, includeVoided: true).AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == key, ct) ?? throw EquipmentTransactions.Missing()
            : null;
        MaintenancePlanningCommands.RequireCoordinator(actor);
        return parent;
    }

    private static void RequireForm(MaintenanceTask? parent, long? id, long? relatedId)
    {
        if (id is not null && !MaintenancePlanningRules.IsOpen(parent!) ||
            relatedId is not null && !MaintenancePlanningRules.CanFollow(parent!))
            throw EquipmentTransactions.Denied();
    }

    private async Task<MaintenancePlanPage> BuildAsync(EquipmentActor actor, long? id, long? relatedId, MaintenanceTask? parent,
        MaintenancePlanInput input, string? returnUrl, string? intent, MaintenanceOverlapWarning? warning, CancellationToken ct)
    {
        var scope = actor.Account.Sites.Select(site => (long?)site.Id).ToArray();
        var equipment = db.Equipment.AsNoTracking().Where(row => row.Mode == EquipmentMode.Working && !row.IsArchived &&
            scope.Contains(row.SiteId));
        var selectedId = parent?.EquipmentId ?? input.EquipmentId;
        if (intent == "choose-equipment" && selectedId is <= 0)
            throw EquipmentTransactions.Missing();
        var selected = selectedId is { } key
            ? await equipment.Where(row => row.Id == key).Select(row => new { row.SiteId, row.Version }).SingleOrDefaultAsync(ct)
            : null;
        if (intent == "choose-equipment" && selectedId is not null && selected is null)
            throw EquipmentTransactions.Missing();
        if (intent == "choose-equipment" && id is null)
        {
            input.EquipmentId = selectedId;
            input.EquipmentVersion = selected?.Version;
            ModelState.Remove("EquipmentVersion");
        }

        var search = input.EquipmentSearch?.Trim();
        if (intent == "choose-equipment")
            search = EquipmentProof.Text(search, 0, 100, "EquipmentSearch");
        if (search?.Length > 400)
            search = null;
        if (id is not null || relatedId is not null)
            equipment = equipment.Where(row => row.Id == selectedId);
        else if (!string.IsNullOrEmpty(search))
        {
            var pattern = MaintenancePlanningRules.Pattern(search);
            equipment = equipment.Where(row => row.Id == selectedId ||
                EF.Functions.ILike(EF.Functions.Collate(row.Name, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.InventoryNumber!, "und-x-icu"), pattern, "\\"));
        }

        var machines = await equipment.OrderByDescending(row => row.Id == selectedId)
            .ThenBy(row => row.InventoryNumber).ThenBy(row => row.Id)
            .Select(row => new MaintenancePlanMachine(row.Id, row.Name, row.InventoryNumber!,
                db.Sites.Where(site => site.Id == row.SiteId).Select(site => site.Name).First()))
            .Take(51).ToArrayAsync(ct);
        var people = selected?.SiteId is { } siteId
            ? await RepairWorkflowRules.EligiblePeople(db, siteId)
                .OrderBy(person => person.FullName).ThenBy(person => person.Id)
                .Select(person => new MaintenancePlanChoice(person.Id, person.FullName)).ToArrayAsync(ct)
            : [];
        var existingTemplateId = id is not null ? parent?.TemplateId : null;
        var templates = selected?.SiteId is { } site && !input.AdjustInProgress
            ? await db.MaintenanceTemplates.AsNoTracking().Where(row => row.SiteId == site &&
                        (row.IsActive || row.Id == existingTemplateId))
                .OrderBy(row => row.Name).ThenBy(row => row.Id)
                .Select(row => new MaintenancePlanChoice(row.Id, row.Name)).ToArrayAsync(ct)
            : [];
        string? message = null;
        if (intent == "choose-equipment" && id is null)
        {
            if (input.AssigneeId is not null && people.All(person => person.Id != input.AssigneeId))
            {
                input.AssigneeId = null;
                ModelState.Remove("AssigneeId");
                message = "Для выбранного участка укажите исполнителя повторно.";
            }
            if (input.TemplateId is not null && templates.All(row => row.Id != input.TemplateId))
            {
                input.TemplateId = null;
                input.TemplateProof = null;
                ModelState.Remove("TemplateId");
                ModelState.Remove("TemplateProof");
                message = "Выбранный ранее шаблон недоступен. Введённые пункты сохранены.";
            }
        }
        if (intent == "apply-template")
        {
            if (input.AdjustInProgress || selected?.SiteId is not { } templateSite || input.TemplateId is not { } templateId)
                throw new EquipmentProblem("Выберите оборудование и шаблон текущего участка.", "TemplateId");
            if (input.Items.Any(item => !string.IsNullOrWhiteSpace(item)) && !input.ConfirmReplaceItems)
                throw new EquipmentProblem("Подтвердите замену текущих пунктов.", "ConfirmReplaceItems");
            var template = await db.MaintenanceTemplates.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == templateId && row.SiteId == templateSite && row.IsActive, ct)
                ?? throw new EquipmentProblem("Шаблон недоступен. Выберите действующий шаблон участка.", "TemplateId",
                    StatusCodes.Status409Conflict);
            var items = MaintenanceChecklist.Parse(template.Checklist, allowEmpty: true);
            if (items.Length == 0 || items.Any(item => item.Outcome is not null || item.Explanation is not null))
                throw new EquipmentProblem("Исправьте чек-лист шаблона перед применением.", "TemplateId");
            input.TemplateProof = proofs.Template(actor.Account.Id, template);
            input.Items = items.Select(item => item.Description).ToList();
            input.ConfirmReplaceItems = false;
            ModelState.Remove("TemplateProof");
            ModelState.Remove("Items");
            ModelState.Remove("ConfirmReplaceItems");
            message = "Пункты скопированы. Изменения в задании сохраняются отдельно от шаблона.";
        }
        if (intent == "copy-related" && relatedId is not null && parent is not null)
        {
            if (input.Items.Any(item => !string.IsNullOrWhiteSpace(item)) && !input.ConfirmReplaceItems)
                throw new EquipmentProblem("Подтвердите замену текущих пунктов.", "ConfirmReplaceItems");
            input.Items = MaintenanceChecklist.Parse(parent.Checklist).Select(item => item.Description).ToList();
            input.ConfirmReplaceItems = false;
            ModelState.Remove("Items");
            ModelState.Remove("ConfirmReplaceItems");
            message = "Скопированы описания пунктов.";
        }
        if (!input.AdjustInProgress && EditItems(input.Items, intent))
            ModelState.Remove("Items");

        if (!input.AdjustInProgress)
        {
            input.PlannedEnd = null;
            if (input.PlannedMinutes is >= 15 and <= 1440)
            {
                try
                {
                    var start = MaintenancePlanningRules.ParseMoscow(input.PlannedStart, "PlannedStart");
                    input.PlannedEnd = MaintenancePlanningRules.MoscowInput(
                        MaintenancePlanningRules.End(start, input.PlannedMinutes.Value, "PlannedMinutes"));
                }
                catch (EquipmentProblem)
                {
                }
            }
        }
        else if (parent is not null)
            input.PlannedStart = MaintenancePlanningRules.MoscowInput(parent.PlannedStartAt);

        return new(input, MaintenanceNavigation.SafeReturn(HttpContext, returnUrl), id, relatedId,
            input.AdjustInProgress, relatedId is not null && parent?.VoidedAt is not null, machines, people, templates, warning, message);
    }

    internal static bool EditItems(List<string> items, string? intent)
    {
        if (intent == "add-item")
        {
            if (items.Count >= 30)
                throw new EquipmentProblem("В чек-листе может быть до 30 пунктов.", "Items");
            items.Add("");
            return true;
        }

        if (intent?.Split(':') is not [var action, var which] || !int.TryParse(which, out var index) ||
            index < 0 || index >= items.Count)
            return false;
        if (action == "remove-item")
        {
            items.RemoveAt(index);
            if (items.Count == 0)
                items.Add("");
            return true;
        }
        var neighbor = action switch { "move-up" => index - 1, "move-down" => index + 1, _ => -1 };
        if (neighbor < 0 || neighbor >= items.Count)
            return false;
        (items[index], items[neighbor]) = (items[neighbor], items[index]);
        return true;
    }

    private string DefaultStart(DateOnly? day)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var today = TimeZoneInfo.ConvertTimeFromUtc(now, EquipmentText.Moscow);
        if (day > DateOnly.FromDateTime(today))
            return day.Value.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + "T09:00";
        var next = now.AddHours(1);
        return MaintenancePlanningRules.MoscowInput(next.AddTicks(-(next.Ticks % TimeSpan.TicksPerMinute)));
    }

    private string DetailUrl(long id, string? returnUrl) =>
        QueryHelpers.AddQueryString(Url.Content("~/maintenance/") + id, "returnUrl", MaintenanceNavigation.SafeReturn(HttpContext, returnUrl));

    private IActionResult Failure(EquipmentProblem problem) => problem.Status switch
    {
        StatusCodes.Status401Unauthorized => Challenge(),
        StatusCodes.Status403Forbidden => StatusCode(problem.Status, problem.Message),
        StatusCodes.Status404NotFound => NotFound(),
        _ => StatusCode(problem.Status, problem.Message)
    };
}
