using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Reports;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[Authorize(Policy = MarsPolicies.ReadReports)]
[Route("reports")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[RequestSizeLimit(24 * 1024)]
[RequestFormLimits(ValueCountLimit = 72, ValueLengthLimit = 350)]
public sealed class ReportsController(EquipmentTransactions transactions, ReportQueries reports, TimeProvider time) : Controller
{
    private string Root => ReportsNavigation.Root(Request.PathBase);

    [HttpGet("")]
    [SessionActivity]
    public Task<IActionResult> Index(CancellationToken ct) => Actor(async actor =>
    {
        var filter = ReportFilter.Parse(Request.Query, time.GetUtcNow(), requireDates: false);
        var page = await reports.FormAsync(actor, filter, ct);
        if (Request.Query["snapshot"] is { Count: 1 } old && old[0] is { } token &&
            await DraftWithSnapshot(actor, token, ct) is { } previous)
            page = page with { Token = previous.Token, Snapshot = previous.Snapshot };
        return View("Index", page);
    }, ct);

    [HttpPost("generate")]
    [SessionActivity]
    public async Task<IActionResult> Generate(CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        var submitted = await Request.ReadFormAsync(ct);
        ReportFilter? filter = null;
        try
        {
            filter = ReportFilter.Parse(submitted, time.GetUtcNow());
            var token = await reports.GenerateAsync(actor, filter, ct);
            return SeeOther(Root + "/" + token);
        }
        catch (EquipmentProblem error)
        {
            return await Failure(actor, error, filter, submitted, ct);
        }
    }

    [HttpPost("options")]
    [SessionActivity]
    public async Task<IActionResult> ChooseEquipment(CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        var submitted = await Request.ReadFormAsync(ct);
        ReportFilter? filter = null;
        try
        {
            filter = ReportFilter.Parse(submitted, time.GetUtcNow());
            await reports.AuthorizeAsync(actor, async account =>
            {
                ReportQueries.RequireSites(await reports.Sites(account, ct), filter);
                await reports.RequireEquipment(account, filter, ct);
                return true;
            }, ct);
            return SeeOther(ReportsNavigation.With(Root + "/options", filter.Parameters().Concat(Previous(submitted["snapshot"]))));
        }
        catch (EquipmentProblem error)
        {
            return await Failure(actor, error, filter, submitted, ct);
        }
    }

    [HttpGet("options")]
    [SessionActivity]
    public Task<IActionResult> Options(CancellationToken ct) => Actor(async actor =>
    {
        var filter = ReportFilter.Parse(Request.Query, time.GetUtcNow(), requireDates: false);
        var input = FilterPickerInput.Parse(Request.Query);
        var model = await reports.AuthorizeAsync(actor, async account =>
        {
            ReportQueries.RequireSites(await reports.Sites(account, ct), filter);
            var machine = await reports.RequireEquipment(account, filter, ct);
            var options = await reports.Machines(account, filter, input, null, ct);
            var prior = Previous(Request.Query["snapshot"]).ToArray();
            string Address(ReportFilter query) => ReportsNavigation.With(Root, query.Parameters().Concat(prior));
            var choices = options.Take(FilterPickerInput.PageSize).Select(row =>
                new FilterPickerChoice(row.Display, Address(filter with { EquipmentId = row.Id }), filter.EquipmentId == row.Id))
                .ToList();
            if (machine is not null && choices.All(choice => !choice.Selected))
                choices.Insert(0, new(machine.Display, Address(filter), true));
            if (filter.EquipmentId is not null)
                choices.Insert(0, new("Всё доступное оборудование", Address(filter with { EquipmentId = null }), false));
            return new FilterPicker("Выбор оборудования для отчёта", "Название или инвентарный номер",
                Root + "/options", Address(filter), filter.Parameters().Concat(prior).ToArray(), input, choices,
                options.Count > FilterPickerInput.PageSize);
        }, ct);
        return BrowserRequests.IsBackground(Request) ? PartialView("_FilterPickerResults", model)
            : View("FilterOptions", model);
    }, ct);

    [HttpGet("{token}")]
    [SessionActivity]
    public Task<IActionResult> Snapshot(string token, CancellationToken ct) => Actor(async actor =>
    {
        var size = ReportSelection.PageSize(Request.Query, "eqSize", 10);
        var page = ReportSelection.Positive(Request.Query, "eqPage", 1, int.MaxValue / 50);
        var order = ReportFilter.Single(Request.Query, "eqSort") switch
        {
            null or "total" => ReportEquipmentOrder.Total,
            "name" => ReportEquipmentOrder.Name,
            _ => throw ReportFilter.Invalid("eqSort", "Укажите допустимую сортировку оборудования.")
        };
        return View("Index", await reports.UseAsync(actor, token,
            (snapshot, account) => reports.PageAsync(snapshot, account, token, page, size, ct, order), ct));
    }, ct);

    [HttpGet("{token}/details")]
    [SessionActivity]
    public Task<IActionResult> Details(string token, CancellationToken ct) => Actor(async actor =>
        View("Details", await reports.DetailAsync(actor, token, ReportSelection.Parse(Request.Query), ct)), ct);

    [HttpGet("{token}/print")]
    [SessionActivity]
    public Task<IActionResult> Print(string token, CancellationToken ct) => Actor(async actor =>
        View("Print", await reports.UseAsync(actor, token,
            (snapshot, account) => reports.PageAsync(snapshot, account, token, 1, 25, ct), ct)), ct);

    [HttpPost("{token}/export")]
    [SessionActivity]
    public Task<IActionResult> Export(string token, CancellationToken ct) => Actor(async actor =>
    {
        var csv = await reports.UseAsync(actor, token, (snapshot, account) =>
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var result = ReportCsv.Encode(snapshot);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            Response.Headers["Server-Timing"] = "csv;dur=" + elapsed.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            reports.Audit(account, snapshot, "ReportExportPrepared");
            Response.Headers["X-Mars-Report-As-Of"] = snapshot.At.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(result);
        }, ct);
        return File(csv.Content, "text/csv; charset=utf-8", csv.Name);
    }, ct);

    private async Task<IActionResult> Actor(Func<EquipmentActor, Task<IActionResult>> operation, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        try { return await operation(actor); }
        catch (EquipmentProblem error) { return await Failure(actor, error, null, null, ct); }
    }

    private async Task<IActionResult> Failure(EquipmentActor actor, EquipmentProblem error, ReportFilter? filter,
        IFormCollection? fields, CancellationToken ct)
    {
        if (error.Status == StatusCodes.Status401Unauthorized) return Challenge();
        if (error.Status == StatusCodes.Status403Forbidden) return StatusCode(error.Status);
        ReportPage? previous = null;
        if (fields is not null && fields["snapshot"] is { Count: 1 } old && old[0] is { } token)
            previous = await DraftWithSnapshot(actor, token, ct);
        ReportPage current;
        try
        {
            filter ??= ReportFilter.Default(time.GetUtcNow());
            current = await reports.FormAsync(actor, filter, ct);
        }
        catch (EquipmentProblem unavailable)
        {
            if (unavailable.Status == StatusCodes.Status401Unauthorized) return Challenge();
            if (unavailable.Status == StatusCodes.Status403Forbidden) return StatusCode(unavailable.Status);
            current = await reports.FormAsync(actor, filter! with { EquipmentId = null, SiteIds = [] }, ct);
        }
        Response.StatusCode = error.Status;
        return View("Index", current with { Token = previous?.Token, Snapshot = previous?.Snapshot, Error = error.Message,
            ErrorField = error.Field, Submitted = fields });
    }

    private async Task<ReportPage?> DraftWithSnapshot(EquipmentActor actor, string token, CancellationToken ct)
    {
        try
        {
            return await reports.UseAsync(actor, token,
                (snapshot, account) => reports.PageAsync(snapshot, account, token, 1, 10, ct), ct);
        }
        catch (EquipmentProblem) { return null; }
    }

    private IActionResult SeeOther(string address)
    {
        Response.Headers.Location = address;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private static IEnumerable<KeyValuePair<string, string?>> Previous(Microsoft.Extensions.Primitives.StringValues token)
    {
        if (token.Count == 1 && token[0] is { } value && ReportSnapshotStore.ValidToken(value))
            yield return new("snapshot", value);
    }
}
