using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[Authorize(Policy = MarsPolicies.ManageAccounts)]
[Route("users")]
[RequestSizeLimit(131072)]
[RequestFormLimits(ValueCountLimit = 2048, ValueLengthLimit = 4096)]
public sealed class UsersController(AdminQueries queries, AdminCommands commands, CurrentAccount current,
    AccountAccessReader access) : Controller
{
    private const string Users = "users";

    [HttpGet("")]
    [SessionActivity]
    public Task<IActionResult> Index([FromQuery] AdminQuery query, [FromQuery] string? panel, [FromQuery] long? id,
        CancellationToken cancellation) => ShowAsync(Users, query, panel, id, cancellation);

    [HttpGet("{kind}")]
    [SessionActivity]
    public async Task<IActionResult> Catalog(string kind, [FromQuery] AdminQuery query, [FromQuery] string? panel,
        [FromQuery] long? id, CancellationToken cancellation) => IsCatalog(kind)
        ? await ShowAsync(kind, query, panel, id, cancellation) : NotFound();

    [HttpPost("create")]
    public Task<IActionResult> Create([FromQuery] AdminQuery query, [FromForm] UserEditInput input,
        CancellationToken cancellation) => SaveUserAsync("new", null, query, input, cancellation);

    [HttpPost("edit")]
    public Task<IActionResult> Edit([FromQuery] long id, [FromQuery] AdminQuery query, [FromForm] UserEditInput input,
        CancellationToken cancellation) => SaveUserAsync("edit", id, query, input, cancellation);

    [HttpPost("reset")]
    public Task<IActionResult> Reset([FromQuery] long id, [FromQuery] AdminQuery query, [FromForm] UserEditInput input,
        CancellationToken cancellation) => SaveUserAsync("reset", id, query, input, cancellation);

    [HttpPost("{kind}/create")]
    public Task<IActionResult> CreateCatalog(string kind, [FromQuery] AdminQuery query, [FromForm] CatalogEditInput input,
        CancellationToken cancellation) => SaveCatalogAsync(kind, null, query, input, cancellation);

    [HttpPost("{kind}/edit")]
    public Task<IActionResult> EditCatalog(string kind, [FromQuery] long id, [FromQuery] AdminQuery query,
        [FromForm] CatalogEditInput input, CancellationToken cancellation) => SaveCatalogAsync(kind, id, query, input, cancellation);

    private async Task<IActionResult> ShowAsync(string kind, AdminQuery query, string? panel, long? id,
        CancellationToken cancellation)
    {
        var page = await ListAsync(kind, query, cancellation);
        if (Request.Headers["X-Mars-Results"] == "true")
            return PartialView("_Results", page);

        page.Feedback = TempData["AdminFeedback"] as string;
        switch (panel)
        {
            case "new":
                page.Panel = panel;
                if (page.IsUsers)
                    page.User = new UserEditInput { IsActive = true, Generate = true, CommandId = Guid.NewGuid() };
                else
                    page.Entry = new CatalogEditInput { IsActive = true };
                break;
            case "edit" or "reset" when id > 0 && (page.IsUsers || panel == "edit"):
                page.Panel = panel;
                page.TargetId = id;
                if (page.IsUsers)
                {
                    page.User = await queries.ReadUserAsync(id.Value, cancellation);
                    if (page.User is null)
                        return NotFound();
                    page.User.Generate = panel == "reset";
                    page.OriginalIsActive = page.User.IsActive;
                }
                else
                {
                    page.Entry = await queries.ReadEntryAsync(kind, id.Value, cancellation);
                    if (page.Entry is null)
                        return NotFound();
                    page.EntryIsSystem = kind == "fault-categories" && page.Entry.Code == FaultCategory.OtherCode;
                    page.OriginalIsActive = page.Entry.IsActive;
                }
                break;
        }
        return View("Index", page);
    }

    private async Task<IActionResult> SaveUserAsync(string panel, long? id, AdminQuery query, UserEditInput input,
        CancellationToken cancellation)
    {
        var actor = await ReadActorAsync();
        if (actor is null)
            return Challenge();
        AdminChange result;
        if (ModelState.IsValid)
            result = panel == "reset" && id is { } target
                ? await commands.ResetPasswordAsync(actor, target, input, cancellation)
                : await commands.SaveUserAsync(actor, id, input, cancellation);
        else
        {
            await commands.AuditInvalidAsync(actor, "Employee", id,
                panel == "reset" ? "ResetTemporaryPassword" : id is null ? "CreateEmployee" : "EditEmployee", cancellation);
            result = InvalidForm(id);
        }
        input.Password = null;
        ModelState.Remove(nameof(UserEditInput.Password));

        if (result.Issue is { Status: 401 })
            return Challenge();
        if (result.Issue is { Status: 404 })
            return NotFound();

        if (result.Issue is { } issue)
        {
            var page = await ListAsync(Users, query, cancellation);
            page.User = input;
            page.Panel = panel;
            page.TargetId = id;
            UserEditInput? saved = id is { } key ? await queries.ReadUserAsync(key, cancellation) : null;
            page.OriginalIsActive = saved?.IsActive ?? false;
            if (issue.Status == 409 && saved is not null)
                page.CurrentSummary = $"{saved.FullName} · {saved.Login} · {AdminPage.RoleName(saved.Role)} · " +
                    $"{(saved.IsActive ? "Активен" : "Отключён")} · {ScopeDescription(page, saved)}";
            if (panel == "reset" && saved is not null)
            {
                input.FullName = saved.FullName;
                input.Login = saved.Login;
                input.IsActive = saved.IsActive;
            }
            return RenderProblem(page, issue);
        }

        var selfRevoked = false;
        if (id == actor.Account.Id)
        {
            var updated = await access.ReadAsync(actor.Account.Id, cancellation);
            selfRevoked = updated is not { IsGlobal: true, MustChangePassword: false } || updated.Stamp != actor.Account.Stamp;
            if (selfRevoked)
                await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        }
        if (result.Password is { } issued)
        {
            query.Normalize();
            var page = selfRevoked ? new AdminPage(Users, PathFor(Users), query) : await ListAsync(Users, query, cancellation);
            page.Panel = "issued";
            page.TargetId = result.Id;
            page.IssuedPassword = issued;
            return View("Index", page);
        }
        if (selfRevoked)
            return SeeOther(Url.Action("Login", "Account")!);

        TempData["AdminFeedback"] = "Изменения сохранены.";
        return SeeOther(Back(Users, query));
    }

    private async Task<IActionResult> SaveCatalogAsync(string kind, long? id, AdminQuery query, CatalogEditInput input,
        CancellationToken cancellation)
    {
        if (!IsCatalog(kind))
            return NotFound();
        var actor = await ReadActorAsync();
        if (actor is null)
            return Challenge();

        AdminChange result;
        if (ModelState.IsValid)
            result = await commands.SaveCatalogAsync(actor, kind, id, input, cancellation);
        else
        {
            var type = kind == "sites" ? "Site" : "FaultCategory";
            await commands.AuditInvalidAsync(actor, type, id, id is null ? $"Create{type}" : $"Edit{type}", cancellation);
            result = InvalidForm(id);
        }
        if (result.Issue is { Status: 401 })
            return Challenge();
        if (result.Issue is { Status: 404 })
            return NotFound();
        if (result.Issue is { } issue)
        {
            var page = await ListAsync(kind, query, cancellation);
            page.Panel = id is null ? "new" : "edit";
            page.TargetId = id;
            page.Entry = input;
            if (id is { } key && await queries.ReadEntryAsync(kind, key, cancellation) is { } saved)
            {
                page.OriginalIsActive = saved.IsActive;
                page.EntryIsSystem = kind == "fault-categories" && saved.Code == FaultCategory.OtherCode;
                if (issue.Status == 409)
                    page.CurrentSummary = $"{saved.Code} · {saved.Name} · {(saved.IsActive ? "Активна" : "Отключена")}";
            }
            return RenderProblem(page, issue);
        }
        TempData["AdminFeedback"] = id is null ? "Запись добавлена." : "Изменения сохранены.";
        return SeeOther(Back(kind, query));
    }

    private async Task<AdminActor?> ReadActorAsync()
    {
        var ticket = await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        return current.Value is { IsGlobal: true } signedIn && ticket.Properties?.GetString("session") is { } key &&
            AccountSessions.Parse(ticket.Properties.GetString("started"), out var started)
            ? new(signedIn, key, started) : null;
    }

    private IActionResult RenderProblem(AdminPage page, AdminIssue issue)
    {
        foreach (var entry in ModelState.Values)
        {
            if (entry.Errors.Count == 0)
                continue;
            entry.Errors.Clear();
            entry.Errors.Add("Проверьте значение поля.");
        }
        ModelState.AddModelError(issue.Field, issue.Message);
        Response.StatusCode = issue.Status;
        return View("Index", page);
    }

    private Task<AdminPage> ListAsync(string kind, AdminQuery query, CancellationToken cancellation) =>
        queries.ListAsync(kind, PathFor(kind), query, cancellation);

    private string PathFor(string kind) => Url.Content(kind == Users ? "~/users" : $"~/users/{kind}");

    private string Back(string kind, AdminQuery query)
    {
        query.Normalize();
        return new AdminPage(kind, PathFor(kind), query).Url();
    }

    private static string ScopeDescription(AdminPage page, UserEditInput user) => user.Role == WorkRoles.Administrator
        ? "Все участки" : string.Join(", ", page.SiteOptions.Where(site => user.SiteIds.Contains(site.Id)).Select(site => site.Name));

    private IActionResult SeeOther(string path)
    {
        Response.Headers.Location = path;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private static bool IsCatalog(string kind) => kind is "sites" or "fault-categories";

    private static AdminChange InvalidForm(long? id) =>
        new(id, Issue: new("", "Проверьте значения формы.", "InvalidForm"));
}
