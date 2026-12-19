using System.Globalization;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Controllers;

public sealed partial class MaintenanceController
{
    private const long DiscussionRequestBytes = 54 * 1024 * 1024;

    [HttpPost("{id:long}/comment")]
    [RequestSizeLimit(DiscussionRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 32, ValueLengthLimit = 65536)]
    public Task<IActionResult> AddMaintenanceComment(long id, [FromForm] MaintenanceDiscussionInput input,
        CancellationToken ct) => WriteDiscussionAsync(id, "comment", input, null, null, ct);

    [HttpPost("{id:long}/files")]
    [RequestSizeLimit(DiscussionRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 32, ValueLengthLimit = 65536)]
    public Task<IActionResult> AddMaintenanceFiles(long id, [FromForm] MaintenanceDiscussionInput input,
        CancellationToken ct) => WriteDiscussionAsync(id, "files", input, null, null, ct);

    [HttpPost("{id:long}/comments/{commentId:long}/hide")]
    public Task<IActionResult> HideMaintenanceComment(long id, long commentId, [FromForm] MaintenanceDiscussionInput input,
        CancellationToken ct) => WriteDiscussionAsync(id, "hide-comment", input, commentId, null, ct);

    [HttpPost("{id:long}/files/{attachmentId:guid}/hide")]
    public Task<IActionResult> HideMaintenanceFile(long id, Guid attachmentId, [FromForm] MaintenanceDiscussionInput input,
        CancellationToken ct) => WriteDiscussionAsync(id, "hide-file", input, null, attachmentId, ct);

    [HttpGet("{id:long}/discussion-status")]
    public async Task<IActionResult> MaintenanceDiscussionStatus(long id, string operation, Guid commandId,
        string? returnUrl, CancellationToken ct)
    {
        if (await HttpContext.RequestServices.GetRequiredService<EquipmentTransactions>().ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        if (DiscussionOperation(operation) is not { } name || commandId == Guid.Empty || !ModelState.IsValid)
            return NotFound();
        try
        {
            var commands = HttpContext.RequestServices.GetRequiredService<MaintenanceDiscussionCommands>();
            var receipt = await commands.FindAsync(actor, id, name, commandId, ct);
            return receipt is null ? NotFound() : Json(new { url = DiscussionUrl(id, returnUrl, operation) });
        }
        catch (EquipmentProblem problem)
        {
            return ProblemResponse(problem);
        }
    }

    private async Task<IActionResult> WriteDiscussionAsync(long id, string operation, MaintenanceDiscussionInput input,
        long? commentId, Guid? attachmentId, CancellationToken ct)
    {
        if (await HttpContext.RequestServices.GetRequiredService<EquipmentTransactions>().ReadActorAsync(HttpContext) is not { } actor)
            return Challenge();
        var commands = HttpContext.RequestServices.GetRequiredService<MaintenanceDiscussionCommands>();
        var name = DiscussionOperation(operation)!;
        try
        {
            await commands.AuthorizeAsync(actor, id, name, ct);
            if (!ModelState.IsValid || !Request.HasFormContentType ||
                Request.Form.Files.Count(file => file.Length > 0 || !string.IsNullOrEmpty(file.FileName)) != input.Files.Count ||
                (operation is "hide-file" or "hide-comment") && input.Files.Count != 0)
                throw new EquipmentProblem("Проверьте значения полей формы.", status: 400);
            if (operation is "comment" or "files")
            {
                var files = await HttpContext.RequestServices.GetRequiredService<MaintenanceFiles>().PrepareAsync(input.Files, ct);
                await commands.AddAsync(actor, id, name, input.CommandId, operation == "files" ? input.Version : null,
                    input.Text, operation == "comment" ? input.RelatedEventId : null, files, ct);
            }
            else
                await commands.HideAsync(actor, id, input.CommandId, commentId, attachmentId, input.Reason, ct);

            var url = DiscussionUrl(id, input.ReturnUrl, operation);
            TempData["MaintenanceFeedback"] = operation switch
            {
                "comment" => "Комментарий добавлен.",
                "files" => "Файлы добавлены.",
                _ => "Запись скрыта."
            };
            if (BrowserRequests.IsBackground(Request))
                return Json(new { url });
            Response.Headers.Location = url;
            return StatusCode(StatusCodes.Status303SeeOther);
        }
        catch (PrivateFileValidationException error)
        {
            return await RenderDiscussionErrorAsync(actor, id, operation, input, new EquipmentProblem(error.Message, "Files"), ct);
        }
        catch (EquipmentProblem problem) when (problem.Status is 400 or 409 or 422)
        {
            return await RenderDiscussionErrorAsync(actor, id, operation, input, problem, ct);
        }
        catch (EquipmentProblem problem)
        {
            if (problem.Status == 403)
                await commands.AuditDeniedAsync(actor, id, name, ct);
            return ProblemResponse(problem);
        }
    }

    private Task<IActionResult> RenderDiscussionErrorAsync(EquipmentActor actor, long id, string operation,
        MaintenanceDiscussionInput input, EquipmentProblem problem, CancellationToken ct)
    {
        Response.StatusCode = problem.Status;
        var values = new Dictionary<string, string?>
        {
            ["Text"] = input.Text, ["Reason"] = input.Reason,
            ["CommandId"] = input.CommandId.ToString(), ["Version"] = input.Version?.ToString(CultureInfo.InvariantCulture),
            ["RelatedEventId"] = input.RelatedEventId?.ToString(CultureInfo.InvariantCulture)
        };
        return RenderDetailAsync(actor, id, input.ReturnUrl, ReadHistoryPage(), Cursor("beforeComment"),
            Cursor("afterComment"), ct, new MaintenanceOperationError(operation, problem.Message, problem.Field, values));
    }

    private string DiscussionUrl(long id, string? returnUrl, string operation)
    {
        var url = MaintenanceNavigation.Detail(HttpContext, id, returnUrl);
        return QueryHelpers.AddQueryString(url, new Dictionary<string, string?>
        {
            ["historyPage"] = ReadHistoryPage() > 1 ? ReadHistoryPage().ToString(CultureInfo.InvariantCulture) : null,
            ["filePage"] = Cursor("filePage")?.ToString(CultureInfo.InvariantCulture),
            ["beforeComment"] = operation != "comment" ? Cursor("beforeComment")?.ToString(CultureInfo.InvariantCulture) : null,
            ["afterComment"] = operation != "comment" ? Cursor("afterComment")?.ToString(CultureInfo.InvariantCulture) : null
        }) + (operation is "comment" or "hide-comment" ? "#maintenance-comments" : "#maintenance-files");
    }

    private long? Cursor(string name) => Request.Query[name].Count == 1 &&
        long.TryParse(Request.Query[name][0], NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
            ? value : null;

    private int ReadHistoryPage() => Cursor("historyPage") is > 0 and <= int.MaxValue / 50 and { } value ? (int)value : 1;

    private static string? DiscussionOperation(string operation) => operation switch
    {
        "comment" => MaintenanceDiscussionCommands.CommentOperation,
        "files" => MaintenanceDiscussionCommands.FilesOperation,
        "hide-comment" => MaintenanceDiscussionCommands.HideCommentOperation,
        "hide-file" => MaintenanceDiscussionCommands.HideFileOperation,
        _ => null
    };
}

public sealed class MaintenanceDiscussionInput
{
    public Guid CommandId { get; set; }
    public uint? Version { get; set; }
    public string? Text { get; set; }
    public string? Reason { get; set; }
    public long? RelatedEventId { get; set; }
    public List<IFormFile> Files { get; set; } = [];
    public string? ReturnUrl { get; set; }
}
