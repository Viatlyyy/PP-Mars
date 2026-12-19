using System.Globalization;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[Route("maintenance")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed partial class MaintenanceController(EquipmentTransactions transactions, MaintenanceQueries queries) : Controller
{
    [HttpGet("")]
    [SessionActivity]
    public async Task<IActionResult> Index(CancellationToken ct)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null) return Challenge();
        MaintenancePage model;
        try
        {
            model = await transactions.RunAsync(actor, async fresh =>
            {
                var filter = MaintenanceFilter.Parse(Request.Query, queries.Today);
                var page = await queries.ReadAsync(fresh, filter, ct);
                if (filter.IsCalendar && filter.Day is { } day &&
                    page.Days.SingleOrDefault(group => group.Date == day)?.Rows.FirstOrDefault() is { } item)
                {
                    var card = await queries.CardAsync(fresh, item.Id, false,
                        MaintenanceNavigation.Index(HttpContext, filter), 1, null, null, ct);
                    return page with { Card = card };
                }
                return page;
            }, ct, write: false);
        }
        catch (EquipmentProblem problem) when (problem.Status == 422)
        {
            Response.StatusCode = problem.Status;
            var filter = MaintenanceFilter.Parse([], queries.Today);
            model = queries.Empty(actor, filter, problem.Message) with
            {
                BadFilter = problem.Field,
                SubmittedQuery = Request.Query
            };
        }
        catch (EquipmentProblem problem)
        {
            return ProblemResponse(problem);
        }
        return RenderPage(model);
    }

    [HttpGet("filter-options")]
    [SessionActivity]
    public async Task<IActionResult> FilterOptions(CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        try
        {
            var find = Request.Query["find"];
            if (find.Count != 1 || find[0] is not ("equipment" or "assignee"))
                throw MaintenanceFilter.Invalid("find");
            var equipment = find[0] == "equipment";
            var input = FilterPickerInput.Parse(Request.Query);
            var filter = MaintenanceFilter.Parse(Request.Query, queries.Today);
            var window = await transactions.RunAsync(actor,
                fresh => queries.FindOptionsAsync(fresh, filter, equipment, input, ct), ct, write: false);
            var fields = MaintenanceNavigation.IndexFields(filter);
            fields.Add(new("find", find[0]));
            var choices = window.Take(FilterPickerInput.PageSize).Select(option =>
            {
                var selected = filter with { Page = 1 };
                selected = equipment ? selected with { EquipmentId = option.Id } : selected with { AssigneeId = option.Id };
                return new FilterPickerChoice(option.Name, MaintenanceNavigation.Index(HttpContext, selected),
                    option.Id == (equipment ? filter.EquipmentId : filter.AssigneeId));
            }).ToArray();
            var model = new FilterPicker(equipment ? "Найти оборудование" : "Найти исполнителя",
                equipment ? "Название или инвентарный номер" : "ФИО исполнителя",
                MaintenanceNavigation.Base(HttpContext) + "/filter-options", MaintenanceNavigation.Index(HttpContext, filter),
                fields, input, choices, window.Count > FilterPickerInput.PageSize);
            return BrowserRequests.IsBackground(Request) ? PartialView("_FilterPickerResults", model) : View(model);
        }
        catch (EquipmentProblem problem)
        {
            return ProblemResponse(problem);
        }
    }


    [HttpGet("{id:long}")]
    [SessionActivity]
    public async Task<IActionResult> Detail(long id, string? returnUrl, int historyPage = 1, long? beforeComment = null,
        long? afterComment = null, CancellationToken ct = default)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        return await RenderDetailAsync(actor, id, returnUrl, historyPage, beforeComment, afterComment, ct);
    }

    private async Task<IActionResult> RenderDetailAsync(EquipmentActor actor, long id, string? returnUrl, int historyPage,
        long? beforeComment, long? afterComment, CancellationToken ct, MaintenanceOperationError? error = null)
    {
        try
        {
            var model = await transactions.RunAsync(actor, async fresh =>
            {
                var filterValid = Url.IsLocalUrl(returnUrl) &&
                    MaintenanceNavigation.TryReturn(HttpContext, returnUrl, queries.Today, out _);
                MaintenanceNavigation.TryReturn(HttpContext, filterValid ? returnUrl : null, queries.Today, out var filter);
                var preview = error is null && Request.Query["preview"].Count == 1 && Request.Query["preview"][0] == "1";
                if (id <= 0) throw EquipmentTransactions.Missing();
                if (Request.Query["historyPage"].Count > 1 || historyPage < 1 ||
                    Request.Query["beforeComment"].Count > 1 || beforeComment is <= 0 ||
                    Request.Query["afterComment"].Count > 1 || afterComment is <= 0 ||
                    beforeComment is not null && afterComment is not null ||
                    !ModelState.IsValid && HttpMethods.IsGet(Request.Method)) throw MaintenanceFilter.Invalid("historyPage");

                var filePage = PositivePage("filePage");
                var canonical = filterValid ? MaintenanceNavigation.Index(HttpContext, filter) : MaintenanceNavigation.SafeReturn(HttpContext, returnUrl);
                var card = await queries.CardAsync(fresh, id, !preview, canonical, historyPage, beforeComment, afterComment, ct, filePage);
                if (!filterValid) filter = filter with
                {
                    Month = MaintenanceFilter.MonthKey(card.Row.Day), Start = new(card.Row.Day.Year, card.Row.Day.Month, 1),
                    Day = card.Row.Day
                };
                if (!preview)
                    return queries.Empty(fresh, filter, "") with { Card = card, Error = null };

                var page = await queries.ReadAsync(fresh, filter, ct);
                return page with { Card = card };
            }, ct, write: false);

            if (model.Card is not { } card) return NotFound();
            var searchPosition = HttpMethods.IsGet(Request.Method) && Request.Query.ContainsKey("repairFor")
                ? PositivePage("repairFor")
                : error?.Operation == "link" && int.TryParse(error.Values.GetValueOrDefault("Position"), out var postedPosition)
                    ? postedPosition : 0;
            if (searchPosition > 0 && card.CanWork && card.Task.Status == Library.Model.MaintenanceStatus.InProgress)
            {
                if (!card.Checklist.Any(row => row.Position == searchPosition && row.Outcome == Library.Model.MaintenanceItemOutcome.Issue))
                    return NotFound();
                var repairPage = PositivePage("repairPage");
                var search = Request.Query["repairSearch"];
                if (search.Count > 1 || Request.Query["createdRepair"].Count > 1) return StatusCode(422);
                var execution = HttpContext.RequestServices.GetRequiredService<MaintenanceExecutionCommands>();
                var candidate = error?.Values.GetValueOrDefault("RepairRequestId") ?? Request.Query["createdRepair"].FirstOrDefault();
                var selected = long.TryParse(candidate, NumberStyles.None, CultureInfo.InvariantCulture, out var created) ? (long?)created : null;
                var options = await execution.RepairOptionsAsync(actor, id, searchPosition, search.FirstOrDefault(), repairPage, ct, selected);
                model = model with { Card = card with
                {
                    RepairOptions = options, RepairFor = searchPosition, RepairSearch = search.FirstOrDefault()
                } };
            }
            return RenderPage(model with { OperationError = error });
        }
        catch (EquipmentProblem problem)
        {
            return ProblemResponse(problem);
        }
    }

    private int PositivePage(string field)
    {
        if (!Request.Query.TryGetValue(field, out var value)) return 1;
        return value.Count == 1 && int.TryParse(value[0], NumberStyles.None, CultureInfo.InvariantCulture, out var result) &&
            result is > 0 and <= int.MaxValue / 50 ? result : throw MaintenanceFilter.Invalid(field);
    }

    private IActionResult RenderPage(MaintenancePage model)
    {
        if (BrowserRequests.IsBackground(Request))
        {
            Response.Headers["X-Mars-Maintenance"] = "1";
            return PartialView("_Page", model);
        }
        return View("Index", model);
    }

    private IActionResult ProblemResponse(EquipmentProblem problem) => problem.Status switch
    {
        401 => Challenge(),
        404 => NotFound(),
        _ => StatusCode(problem.Status, problem.Message)
    };
}
