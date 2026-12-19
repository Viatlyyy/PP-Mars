using System.Text.Json;
using Mars.Application.Auth;
using Mars.Application.Dashboard;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Controllers;

[Route("account")]
public sealed class AccountController(AccountService accounts, CurrentAccount current, IConfiguration configuration) : Controller
{
    private const string LoginError = "Не удалось войти. Проверьте логин и пароль";

    [AllowAnonymous]
    [HttpGet("login")]
    public IActionResult Login(string? returnUrl)
    {
        if (current.Value is { } account)
            return account.MustChangePassword ? RedirectToAction(nameof(ChangePassword)) : Redirect(SafeReturn(returnUrl, account.IsGlobal));

        ViewData["PasswordChanged"] = TempData["PasswordChanged"] is true;
        if (TempData["LoginFailed"] is true)
            ModelState.AddModelError(string.Empty, LoginError);
        var savedReturn = TempData["LoginReturn"] as string;
        ModelState.Remove(nameof(LoginInput.ReturnUrl));
        return View(new LoginInput { Login = TempData["LoginName"] as string, ReturnUrl = SafeReturn(returnUrl ?? savedReturn) });
    }

    [AllowAnonymous]
    [LimitLogin]
    [HttpPost("login")]
    [RequestSizeLimit(8192)]
    [RequestFormLimits(ValueLengthLimit = 1024, ValueCountLimit = 16)]
    public async Task<IActionResult> Login([FromForm] LoginInput input, CancellationToken cancellation)
    {
        if (current.Value is { } account)
            return account.MustChangePassword ? RedirectToAction(nameof(ChangePassword)) : Redirect(SafeReturn(input.ReturnUrl, account.IsGlobal));

        var valid = ModelState.IsValid;
        var session = await accounts.LogInAsync(valid ? input.Login : null, valid ? input.Password : null, cancellation);
        var destination = SafeReturn(input.ReturnUrl);

        if (session is null)
        {
            TempData["LoginFailed"] = true;
            TempData["LoginName"] = valid ? input.Login : null;
            TempData["LoginReturn"] = destination;
            return SeeOther(Url.Action(nameof(Login))!);
        }

        await HttpContext.SignInAsync(IdentityConstants.ApplicationScheme, session.Access.Principal(), session.Ticket());
        return session.Access.MustChangePassword ? RedirectToAction(nameof(ChangePassword)) :
            Redirect(SafeReturn(destination, session.Access.IsGlobal));
    }

    [AllowDuringPasswordChange]
    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken cancellation)
    {
        var ticket = await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        if (current.Value is not { } account || ticket.Properties?.GetString("session") is not { } key)
            return Challenge();

        await accounts.LogOutAsync(account, key, cancellation);
        await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
        return RedirectToAction(nameof(Login));
    }

    [AllowDuringPasswordChange]
    [SessionActivity]
    [HttpGet("change-password")]
    public IActionResult ChangePassword()
    {
        ViewData["Mandatory"] = current.Value?.MustChangePassword == true;
        if (TempData["PasswordErrors"] is string json)
        {
            foreach (var (field, errors) in JsonSerializer.Deserialize<Dictionary<string, string[]>>(json)!)
                foreach (var error in errors)
                    ModelState.AddModelError(field, error);
        }
        return View(new ChangePasswordInput());
    }

    [AllowDuringPasswordChange]
    [HttpPost("change-password")]
    [RequestSizeLimit(8192)]
    [RequestFormLimits(ValueLengthLimit = 1024, ValueCountLimit = 16)]
    public async Task<IActionResult> ChangePassword([FromForm] ChangePasswordInput input, CancellationToken cancellation)
    {
        if (ModelState.IsValid)
        {
            var ticket = await HttpContext.AuthenticateAsync(IdentityConstants.ApplicationScheme);
            if (current.Value is not { } account || ticket.Properties?.GetString("session") is not { } key ||
                !AccountSessions.Parse(ticket.Properties.GetString("started"), out var started))
                return Challenge();

            var result = await accounts.ChangePasswordAsync(account, key, started, input.CurrentPassword!,
                input.NewPassword!, cancellation);
            if (result == PasswordChangeResult.Succeeded)
            {
                await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                TempData["PasswordChanged"] = true;
                return RedirectToAction(nameof(Login));
            }

            if (result == PasswordChangeResult.SessionExpired)
            {
                await HttpContext.SignOutAsync(IdentityConstants.ApplicationScheme);
                return Challenge();
            }

            ModelState.AddModelError(string.Empty, "Не удалось сменить пароль. Проверьте текущий пароль.");
        }

        var feedback = new Dictionary<string, string[]>();
        foreach (var (field, entry) in ModelState)
        {
            if (entry?.Errors is { Count: > 0 } errors)
                feedback[field] = errors.Select(error => string.IsNullOrEmpty(error.ErrorMessage)
                    ? "Проверьте данные в поле."
                    : error.ErrorMessage).ToArray();
        }
        TempData["PasswordErrors"] = JsonSerializer.Serialize(feedback);
        return SeeOther(Url.Action(nameof(ChangePassword))!);
    }

    [AllowAnonymous]
    [HttpGet("login-help")]
    public IActionResult LoginHelp() => View(model: configuration["Auth:HelpContact"]);

    [HttpGet("access-denied")]
    public IActionResult AccessDenied()
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return View();
    }

    private string SafeReturn(string? target, bool allowAdministrative = true)
    {
        if (!string.IsNullOrEmpty(target) && target.Length <= 4096 && Url.IsLocalUrl(target) &&
            !target.Contains('#') && !target.Contains('\\') && !target.Any(char.IsControl))
        {
            var home = Url.Action("Index", "Home")!;
            var change = Url.Action(nameof(ChangePassword))!;
            var args = QueryHelpers.ParseQuery(target.Contains('?') ? target[(target.IndexOf('?') + 1)..] : "");
            if (TryMaintenanceLoginReturn(target) is { } maintenance)
                return maintenance;
            if (Mars.Application.Reports.ReportsNavigation.Return(HttpContext, target) is { } report)
                return report;
            if (target == Url.Content("~/reports") || target == Url.Content("~/notifications"))
                return target;
            if (args.ContainsKey("returnUrl") || args.Keys.Any(key => key.Contains('\\') || key.Any(char.IsControl)) ||
                args.Values.Any(values => values.Any(value => value is not null &&
                    (value.Contains('\\') || value.Any(char.IsControl))))) return home;
            if (string.Equals(target, home, StringComparison.OrdinalIgnoreCase))
                return home;
            var homeAlias = Url.Content("~/home/index");
            if (string.Equals(target, homeAlias, StringComparison.OrdinalIgnoreCase))
                return homeAlias;
            if (DashboardNavigation.Overview(target, Request.PathBase) is { } overview)
                return overview;
            if (string.Equals(target, change, StringComparison.OrdinalIgnoreCase))
                return change;
            var path = target!.Split('?', 2)[0];
            if (path == Url.Content("~/help") && !target.Contains('?')) return target;
            var requests = Url.Content("~/requests");
            var list = path == requests;
            var detail = path.StartsWith(requests + "/", StringComparison.Ordinal) &&
                long.TryParse(path.AsSpan(requests.Length + 1), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var requestId) && requestId > 0;
            if (list || detail)
            {
                var allowed = list
                    ? new[] { "q", "tab", "mine", "focus", "overview", "status", "priority", "siteId", "assigneeId",
                        "equipmentId", "from", "to", "unscheduled", "sort", "size", "page" }
                    : ["tab", "historyPage", "historyAnchor", "episodePage", "waitPage", "resultPage", "beforeComment", "afterComment"];
                if (args.Keys.All(key => allowed.Contains(key, StringComparer.OrdinalIgnoreCase)) &&
                    (!args.TryGetValue("overview", out var origin) || origin.Count == 1 &&
                        DashboardNavigation.Overview(origin[0], Request.PathBase) is not null))
                    return target;
                return home;
            }
            var equipment = Url.Content("~/equipment");
            if (path == equipment || (path.StartsWith(equipment + "/", StringComparison.Ordinal) &&
                long.TryParse(path.AsSpan(equipment.Length + 1), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0))
                return target;
            if (allowAdministrative)
            {
                if (path == Url.Content("~/users") || path == Url.Content("~/users/sites") ||
                    path == Url.Content("~/users/fault-categories") || path == equipment + "/references")
                    return target;
            }
        }
        return Url.Action("Index", "Home")!;
    }

    private string? TryMaintenanceLoginReturn(string target)
    {
        var root = MaintenanceNavigation.Base(HttpContext);
        var path = target.Split('?', 2)[0];
        if (path != root)
            return MaintenanceNavigation.TaskReturn(HttpContext, target);
        var canonical = MaintenanceNavigation.SafeReturn(HttpContext, target);
        return canonical == root && path != target ? null : canonical;
    }


    private IActionResult SeeOther(string path)
    {
        Response.Headers.Location = path;
        return StatusCode(StatusCodes.Status303SeeOther);
    }
}
