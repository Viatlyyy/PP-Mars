using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Notifications;
using Microsoft.AspNetCore.Mvc;

namespace Mars.Application.Controllers;

[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[Route("notifications")]
public sealed class NotificationsController(EquipmentTransactions transactions, NotificationInbox inbox) : Controller
{
    [SessionActivity]
    [HttpGet]
    public Task<IActionResult> Index(CancellationToken ct) =>
        RunAsync(async actor => View(await inbox.ReadAsync(actor, ct, Request.PathBase)));

    [HttpGet("summary")]
    public Task<IActionResult> Summary(CancellationToken ct) =>
        RunAsync(async actor => Json(await inbox.ReadAsync(actor, ct, Request.PathBase)));

    [SessionActivity]
    [ValidateAntiForgeryToken]
    [HttpPost("{id:long}/read")]
    public Task<IActionResult> Read(long id, CancellationToken ct) => MarkAsync(id, ct);

    [SessionActivity]
    [ValidateAntiForgeryToken]
    [HttpPost("read-all")]
    public Task<IActionResult> ReadAll(CancellationToken ct) => MarkAsync(null, ct);

    private Task<IActionResult> MarkAsync(long? id, CancellationToken ct) => RunAsync(async actor =>
    {
        var unreadCount = await inbox.MarkAsync(actor, id, ct);
        if (Request.GetTypedHeaders().Accept?.Any(type => type.MediaType.Value == "application/json") == true)
            return Json(new { unreadCount });
        Response.Headers.Location = Request.PathBase.Add("/notifications").ToUriComponent();
        return StatusCode(StatusCodes.Status303SeeOther);
    });

    private async Task<IActionResult> RunAsync(Func<EquipmentActor, Task<IActionResult>> action)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null) return Challenge();
        try { return await action(actor); }
        catch (EquipmentProblem problem) when (problem.Status == StatusCodes.Status401Unauthorized) { return Challenge(); }
        catch (EquipmentProblem problem) { return StatusCode(problem.Status); }
    }
}
