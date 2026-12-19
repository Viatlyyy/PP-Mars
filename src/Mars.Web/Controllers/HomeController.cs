using Mars.Web.Auth;
using Mars.Data.Model;
using Mars.Web.ViewModels;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Web.Controllers;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HomeController(CurrentAccount current, IConfiguration configuration) : Controller
{
    [SessionActivity]
    [HttpGet("/", Order = -1)]
    [HttpGet("/home/index")]
    public IActionResult Index() => RedirectToAction(nameof(Help));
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
