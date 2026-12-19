using Mars.Application.Auth;
using Mars.Application.Dashboard;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Controllers;

[Authorize]
[Route("requests")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class RequestsController(RepairQueries queries, RepairCommands commands,
    RepairWorkflowCommands workflowCommands, RepairWorkflowQueries workflowQueries,
    EquipmentTransactions transactions, RequestCorrelation correlation, RepairResultCommands resultCommands,
    RepairCommentCommands commentCommands, RepairDiscussionQueries discussions, RepairEventFiles eventFiles,
    Mars.Library.MarsDbContext db, MaintenanceRepairOrigins maintenanceOrigins) : Controller
{
    [SessionActivity]
    [HttpGet("")]
    public Task<IActionResult> Index([FromQuery] RepairQuery query, CancellationToken ct) =>
        WithActorAsync(actor => transactions.RunAsync<IActionResult>(actor, async fresh =>
        {
            if (Request.Query.TryGetValue("focus", out var focus) && focus.Count != 1)
                throw new EquipmentProblem("Укажите один фильтр рабочей очереди.", "Focus", 400);
            query.Focus = focus.Count == 1 ? focus[0] : null;
            query.Overview = DashboardNavigation.Overview(query.Overview, Request.PathBase);
            var page = await queries.ListAsync(fresh.Account, query, ModelState.IsValid, ct);
            if (!page.Valid) Response.StatusCode = StatusCodes.Status400BadRequest;
            return View("Index", page);
        }, ct, write: false));

    [SessionActivity]
    [HttpGet("{id:long}")]
    public Task<IActionResult> Detail(long id, [FromQuery] WorkflowLocation context, [FromQuery] string? panel,
        [FromQuery] string? resultPanel, CancellationToken ct) =>
        WithActorAsync(actor => transactions.RunAsync<IActionResult>(actor, async fresh =>
        {
            var repair = await commands.LockRepairAsync(fresh.Account, id, ct);
            var page = await queries.DetailAsync(fresh.Account, id, context.HistoryPage, Back(context.ReturnUrl), ct,
                context.NormalizedTab, context.EpisodePage, context.WaitPage, context.HistoryAnchor);
            if (page is null) return Missing();
            page = await WithDiscussionAsync(fresh, repair, page, context, resultPanel, null, null, ct);
            if (panel != null)
            {
                if (!RepairWorkflowText.TryAction(panel, out var action)) return Missing();
                if (!page.Workflow.Actions.Contains(action)) throw EquipmentTransactions.Denied();
                page = page with { Form = await WorkflowFormAsync(fresh, repair, page, action, context, null, false, ct) };
            }
            var marker = TempData["RepairFeedback"] as string;
            if (marker == FeedbackKey("created", fresh.Account.Id, id))
                ViewData["RepairFeedback"] = $"Заявка {page.Row.Number} создана.";
            else if (marker == FeedbackKey("created-maintenance", fresh.Account.Id, id))
                ViewData["RepairFeedback"] = $"Заявка {page.Row.Number} создана. Связь с техническим обслуживанием не подтверждена.";
            else if (marker == FeedbackKey("hidden", fresh.Account.Id, id))
                ViewData["RepairFeedback"] = "Вложение скрыто.";
            else if (marker == FeedbackKey("workflow-changed", fresh.Account.Id, id))
                ViewData["RepairFeedback"] = "Изменения сохранены.";
            else if (marker == FeedbackKey("workflow-same", fresh.Account.Id, id))
                ViewData["RepairFeedback"] = "Данные уже актуальны.";
            return View("Detail", page);
        }, ct, write: false));

    [SessionActivity]
    [HttpGet("create")]
    public Task<IActionResult> Create([FromQuery] long? equipmentId, [FromQuery] string? returnUrl,
        [FromQuery] string? equipmentSearch, [FromQuery] string? maintenanceOrigin, CancellationToken ct) => WithActorAsync(async actor =>
        {
            RequireCreator(actor);
            var input = new RepairCreateInput
            {
                EquipmentId = equipmentId, Priority = Library.Model.RepairPriority.Medium,
                CommandId = Guid.NewGuid(), ReturnUrl = Back(returnUrl)
            };
            if (Request.Query.TryGetValue("maintenanceOrigin", out var origin))
            {
                if (origin.Count != 1 || string.IsNullOrEmpty(maintenanceOrigin)) return BadRequest();
                try
                {
                    var prefill = await maintenanceOrigins.PrefillAsync(actor, maintenanceOrigin, HttpContext, ct);
                    if (equipmentId != null && equipmentId != prefill.EquipmentId)
                        throw MaintenanceRepairOrigins.Changed();
                    input.MaintenanceOrigin = maintenanceOrigin;
                    input.EquipmentId = prefill.EquipmentId;
                    input.CommandId = prefill.CommandId;
                    input.Subject = prefill.Subject;
                    input.Description = prefill.Description;
                }
                catch (EquipmentProblem problem) when (problem.Status is 409 or 422)
                {
                    return StatusCode(problem.Status, problem.Message);
                }
            }
            var page = await CreatePageAsync(actor, input, equipmentSearch, ct);
            if (input.EquipmentId != null && page.Selection.Machine is null)
                ModelState.AddModelError("EquipmentId", "Выберите доступный рабочий паспорт.");
            return View("Create", page);
        });

    [HttpGet("equipment-options")]
    public Task<IActionResult> EquipmentOptions([FromQuery] string? q, CancellationToken ct) =>
        WithActorAsync(async actor =>
        {
            RequireCreator(actor);
            return Json(await queries.PickAsync(actor.Account, q, ct));
        });

    [HttpPost("selection")]
    [Authorize(Policy = MarsPolicies.CreateRepairRequest)]
    [RequestSizeLimit(65536)]
    [RequestFormLimits(ValueCountLimit = 8, ValueLengthLimit = 32768)]
    public Task<IActionResult> Selection([FromForm] long? equipmentId, [FromForm] string? subject, [FromForm] string? returnUrl, CancellationToken ct) =>
        WithActorAsync(async actor =>
        {
            RequireCreator(actor);
            var selection = await queries.SelectAsync(actor.Account, equipmentId, subject, ct);
            if (equipmentId != null && selection.Machine is null) return Missing();
            ViewData["RequestsBack"] = Back(returnUrl);
            return PartialView("_SelectionUpdate", selection);
        });

    [HttpGet("create-status")]
    public Task<IActionResult> CreateStatus([FromQuery] Guid commandId, CancellationToken ct) =>
        WithActorAsync(async actor =>
        {
            var receipt = ModelState.IsValid && commandId != Guid.Empty ? await commands.StatusAsync(actor, commandId, ct) : null;
            if (receipt == null) return Missing();
            var destination = receipt.Maintenance == null ? $"{Url.Content("~/requests")}/{receipt.Id}" :
                await RepairDestinationAsync(actor, receipt, null, ct);
            return Json(new { receipt.Number, url = destination, maintenance = receipt.Maintenance != null });
        });

    [HttpPost("create")]
    [Authorize(Policy = MarsPolicies.CreateRepairRequest)]
    [RequestSizeLimit(54 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 32, ValueLengthLimit = 32768)]
    public Task<IActionResult> Save([FromForm] RepairCreateInput input, [FromForm] string? intent,
        [FromForm] string? equipmentSearch, CancellationToken ct) => WithActorAsync(async actor =>
        {
            RequireCreator(actor);
            try
            {
                if (intent == "select")
                {
                    ResetWarning(input);
                    ModelState.Clear();
                    var refreshed = await CreatePageAsync(actor, input, equipmentSearch, ct);
                    if (input.Files.Count > 0)
                        ModelState.AddModelError("Files", "После обновления выбора прикрепите файлы повторно.");
                    if (input.EquipmentId != null && refreshed.Selection.Machine is null)
                        ModelState.AddModelError("EquipmentId", "Выберите доступный рабочий паспорт.");
                    return View("Create", refreshed);
                }
                if (!ModelState.IsValid)
                    throw new EquipmentProblem("Проверьте значения полей формы.", status: 400);
                var submitted = Request.Form.Files.Count(file => file.Length > 0 || !string.IsNullOrEmpty(file.FileName));
                if (submitted != input.Files.Count)
                    throw new EquipmentProblem("Проверьте поля вложений.", "Files", 400);
                var receipt = await commands.CreateAsync(actor, input, ct);
                var destination = await RepairDestinationAsync(actor, receipt, input.ReturnUrl, ct);
                return BrowserRequests.IsBackground(Request) ? Json(new { url = destination }) : SeeOther(destination);
            }
            catch (PrivateFileValidationException error)
            {
                return await RenderCreateErrorAsync(actor, input, new EquipmentProblem(
                    $"{error.Message} Код обращения {correlation.Id:N}.", "Files"), ct);
            }
            catch (EquipmentProblem problem) when (problem.Status is not (401 or 403 or 404))
            {
                return await RenderCreateErrorAsync(actor, input, problem, ct);
            }
        });

    [HttpPost("{id:long}/files/{fileId:guid}/hide")]
    [RequestSizeLimit(32768)]
    [RequestFormLimits(ValueCountLimit = 12, ValueLengthLimit = 8192)]
    public Task<IActionResult> Hide(long id, Guid fileId, [FromForm] RepairHideInput input, CancellationToken ct) =>
        WithActorAsync(async actor =>
        {
            try
            {
                await commands.HideAsync(actor, id, fileId, input, ct);
                TempData["RepairFeedback"] = FeedbackKey("hidden", actor.Account.Id, id);
                return SeeOther(QueryHelpers.AddQueryString($"{Url.Content("~/requests")}/{id}", "returnUrl", Back(input.ReturnUrl)));
            }
            catch (EquipmentProblem problem) when (problem.Status is 409 or 422)
            {
                var page = await transactions.RunAsync(actor, async fresh =>
                {
                    await commands.LockRepairAsync(fresh.Account, id, ct);
                    return await queries.DetailAsync(fresh.Account, id, 1, Back(input.ReturnUrl), ct);
                }, ct, write: false);
                if (page is null) return Missing();
                Response.StatusCode = problem.Status;
                ModelState.AddModelError(problem.Field, problem.Message);
                return View("Detail", page);
            }
        });

    private async Task<RepairCreatePage> CreatePageAsync(EquipmentActor actor, RepairCreateInput input,
        string? equipmentSearch, CancellationToken ct)
    {
        var selection = await queries.SelectAsync(actor.Account, input.EquipmentId, input.Subject, ct);
        var choices = input.MaintenanceOrigin == null
            ? (await queries.PickAsync(actor.Account, equipmentSearch, ct)).ToList() : [];
        if (selection.Machine is { } selected && !choices.Any(row => row.Id == selected.Id))
            choices.Insert(0, new(selected.Id, selected.Name + " · " + selected.Inventory));
        input.EquipmentProof = selection.EquipmentProof;
        if (input.DistinctFault && !queries.SameWarning(input.DuplicateProof, selection.DuplicateProof))
            ResetWarning(input, clearReason: false);
        input.DuplicateProof = selection.DuplicateProof;
        input.ReturnUrl = await maintenanceOrigins.CancelDestinationAsync(actor, input.MaintenanceOrigin, HttpContext, ct)
            ?? Back(input.ReturnUrl);
        return new(input, selection, choices, await queries.CategoriesAsync(ct), actor.Account.Id, input.ReturnUrl);
    }

    private async Task<string> RepairDestinationAsync(EquipmentActor actor, RepairCreation receipt, string? returnUrl,
        CancellationToken ct)
    {
        if (receipt.Maintenance is { } source)
        {
            string? destination;
            try { destination = await maintenanceOrigins.ReturnAfterCreateAsync(actor, source, receipt.Id, HttpContext, ct); }
            catch (EquipmentProblem) { destination = null; }
            if (destination != null) return destination;
            TempData["RepairFeedback"] = FeedbackKey("created-maintenance", actor.Account.Id, receipt.Id);
        }
        else
            TempData["RepairFeedback"] = FeedbackKey("created", actor.Account.Id, receipt.Id);
        return QueryHelpers.AddQueryString($"{Url.Content("~/requests")}/{receipt.Id}", "returnUrl", Back(returnUrl));
    }

    private async Task<IActionResult> RenderCreateErrorAsync(EquipmentActor actor, RepairCreateInput input,
        EquipmentProblem problem, CancellationToken ct)
    {
        foreach (var entry in ModelState.Values)
            entry.Errors.Clear();
        if (problem.Field is "EquipmentId" or "DistinctFault" or "RelatedRequestId")
            ResetWarning(input, clearReason: false);
        ModelState.AddModelError(problem.Field, problem.Message);
        if (input.Files.Count > 0 && !BrowserRequests.IsBackground(Request))
            ModelState.AddModelError("Files", "Если страница была перезагружена, выберите вложения повторно.");
        var previousProof = input.EquipmentProof;
        var page = await CreatePageAsync(actor, input, null, ct);
        if (page.Selection.Machine is not null && previousProof != null && problem.Field != "EquipmentId" &&
            !queries.VerifyDisplayedPassport(actor.Account, page.Selection.Machine, previousProof))
            ModelState.AddModelError("EquipmentId", "Паспорт оборудования изменился. Проверьте актуальные данные и отправьте форму повторно.");
        Response.StatusCode = problem.Status;
        return View("Create", page);
    }

    private async Task<IActionResult> WithActorAsync(Func<EquipmentActor, Task<IActionResult>> action)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null) return Challenge();
        try { return await action(actor); }
        catch (EquipmentProblem problem) when (problem.Status == 401) { return Challenge(); }
        catch (EquipmentProblem problem) when (problem.Status == 403) { return StatusCode(403); }
        catch (EquipmentProblem problem) when (problem.Status == 404) { return Missing(); }
        catch (EquipmentProblem problem) when (problem.Status == 400) { return BadRequest(problem.Message); }
    }

    private static void RequireCreator(EquipmentActor actor)
    {
        if (!RepairAccess.CanCreate(actor.Account)) throw EquipmentTransactions.Denied();
    }

    private static string FeedbackKey(string action, long actor, long id) =>
        FormattableString.Invariant($"{action}:{actor}:{id}");

    private IActionResult SeeOther(string path)
    {
        Response.Headers.Location = path;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private IActionResult Missing() => NotFound("Запись не найдена или недоступна.");

    private string Back(string? value)
    {
        var root = Url.Content("~/requests");
        if (string.IsNullOrEmpty(value) || value.Length > 4096 || !Url.IsLocalUrl(value) ||
            value.Contains('#') || value.Contains('\\') || value.Any(char.IsControl))
            return root;
        var path = value.Split('?', 2)[0];
        if (DashboardNavigation.Overview(value, Request.PathBase) is { } overview) return overview;
        if (MaintenanceNavigation.TaskReturn(HttpContext, value) is { } maintenance) return maintenance;
        if (Mars.Application.Reports.ReportsNavigation.Return(HttpContext, value) is { } report) return report;
        if (string.Equals(path, root, StringComparison.Ordinal))
        {
            var args = QueryHelpers.ParseQuery(value.Contains('?') ? value[(value.IndexOf('?') + 1)..] : "");
            if (args.ContainsKey("returnUrl") || args.TryGetValue("overview", out var origin) &&
                (origin.Count != 1 || DashboardNavigation.Overview(origin[0], Request.PathBase) is null)) return root;
            return value;
        }
        var equipment = Url.Content("~/equipment/");
        if (path.StartsWith(equipment, StringComparison.Ordinal) &&
            long.TryParse(path.AsSpan(equipment.Length), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0)
            return value;
        return root;
    }

    private static void ResetWarning(RepairCreateInput input, bool clearReason = true)
    {
        input.DistinctFault = false;
        if (clearReason) input.DistinctReason = null;
        input.RelatedRequestId = null;
        input.DuplicateProof = null;
    }
}
