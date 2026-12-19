using Mars.Application.Auth;
using Mars.Library.Model;
using Mars.Application.Dashboard;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Operations;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HomeController(CurrentAccount current, DashboardQueries dashboard,
    EquipmentTransactions transactions, IConfiguration configuration, BackupStatusReader backups) : Controller
{
    [SessionActivity]
    [HttpGet("/", Order = -1)]
    [HttpGet("/home/index")]
    public async Task<IActionResult> Index([FromQuery] DashboardQuery query, CancellationToken ct)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null) return Challenge();
        var title = actor.Account.Role == WorkRoles.Technician ? "Мои работы" : "Обзор работы";
        DashboardView model;
        try
        {
            query.Month = Request.Query.TryGetValue("month", out var month) ? month[0] : null;
            if (!ModelState.IsValid || Request.Query["month"].Count > 1)
                await transactions.RunAsync<object>(actor, _ => throw new EquipmentProblem(
                    "Укажите один период в формате ГГГГ-ММ.", "Month"), ct, write: false);
            var data = await dashboard.ReadAsync(actor, query, ct);
            model = new(data, data.Query.Month, null, title)
            {
                Scope = actor.Account.IsGlobal ? "Все участки" : string.Join(", ", actor.Account.Sites.Select(site => site.Name))
            };
        }
        catch (EquipmentProblem problem) when (problem.Status == 401) { return Challenge(); }
        catch (EquipmentProblem problem) when (problem.Status == 403) { return StatusCode(403); }
        catch (EquipmentProblem problem) when (problem.Status == 422)
        {
            Response.StatusCode = problem.Status;
            model = new(null, query.Month, problem.Message, title);
        }
        if (model.Data is not null && actor.Account.IsGlobal) model = model with { Backup = backups.Read() };
        if (BrowserRequests.IsBackground(Request))
        {
            Response.Headers["X-Mars-Dashboard"] = "1";
            return PartialView("_Dashboard", model);
        }
        return View(model);
    }

    [SessionActivity]
    [HttpGet("/help")]
    public IActionResult Help()
    {
        if (current.Value is not { } account) return Challenge();
        var version = configuration["Application:Version"];
        if (string.IsNullOrWhiteSpace(version))
            version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        return View(new HelpPage(account.Role, account.RoleName,
            account.IsGlobal ? "Все участки" : string.Join(", ", account.Sites.Select(s => s.Name)),
            configuration["Auth:HelpContact"], version));
    }
}
