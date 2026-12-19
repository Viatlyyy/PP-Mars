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
    private static readonly HashSet<string> ExecutionFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "__RequestVerificationToken", "CommandId", "Version", "ReturnUrl", "HistoryPage", "FilePage", "BeforeComment",
        "AfterComment", "Position", "Outcome", "Explanation", "Reason", "RepairRequestId", "ConfirmSharedIssue",
        "SharedIssueExplanation", "Confirm", "CompletionNotes", "ActualAssigneeId", "ActingReason", "DifferenceReason"
    };

    [HttpPost("{id:long}/{operation}")]
    [RequestSizeLimit(54 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 36, ValueLengthLimit = 32768)]
    public async Task<IActionResult> ExecuteMaintenance(long id, string operation, [FromForm] MaintenanceExecutionInput input,
        [FromServices] MaintenanceExecutionCommands commands, [FromServices] RequestCorrelation correlation, CancellationToken ct)
    {
        if (!TryExecutionAction(operation, out var action)) return NotFound();
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        try
        {
            ValidateExecutionForm(input, action);
            await commands.ExecuteAsync(actor, id, action, input, ct);
            var destination = ExecutionDestination(id, input.ReturnUrl, input.HistoryPage, input.FilePage,
                input.BeforeComment, input.AfterComment);
            if (BrowserRequests.IsBackground(Request))
                return Json(new { url = destination });
            Response.Headers.Location = destination;
            return StatusCode(StatusCodes.Status303SeeOther);
        }
        catch (PrivateFileValidationException error)
        {
            return await ExecutionErrorAsync(actor, id, operation, input,
                new EquipmentProblem($"{error.Message} Код обращения {correlation.Id:N}.", "Files"), ct);
        }
        catch (EquipmentProblem error) when (error.Status is 400 or 409 or 422)
        {
            return await ExecutionErrorAsync(actor, id, operation, input, error, ct);
        }
        catch (EquipmentProblem error)
        {
            if (error.Status == 403)
            {
                try { await commands.AuditDeniedAsync(actor, id, action, ct); }
                catch (EquipmentProblem denied) { return ProblemResponse(denied); }
            }
            return ProblemResponse(error);
        }
    }

    [HttpGet("{id:long}/{operation}/status")]
    public async Task<IActionResult> ExecutionStatus(long id, string operation, [FromQuery] Guid commandId,
        [FromQuery] string? returnUrl, [FromQuery] int historyPage, [FromQuery] int filePage,
        [FromQuery] long? beforeComment, [FromQuery] long? afterComment,
        [FromServices] MaintenanceExecutionCommands commands, CancellationToken ct)
    {
        if (!TryExecutionAction(operation, out var action) || !ModelState.IsValid || commandId == Guid.Empty) return NotFound();
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        try
        {
            var result = await commands.FindAsync(actor, id, action, commandId, ct);
            return result == null ? NotFound() : Json(new
            {
                url = ExecutionDestination(result.Id, returnUrl, historyPage, filePage, beforeComment, afterComment)
            });
        }
        catch (EquipmentProblem problem) { return ProblemResponse(problem); }
    }

    [HttpGet("{id:long}/repairs")]
    public async Task<IActionResult> ExecutionRepairOptions(long id, [FromQuery] int position, [FromQuery] string? q,
        [FromServices] MaintenanceExecutionCommands commands, CancellationToken ct, [FromQuery] int page = 1)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        if (!ModelState.IsValid || Request.Query["position"].Count != 1 || Request.Query["page"].Count > 1 ||
            Request.Query["q"].Count > 1) return BadRequest();
        try { return Json(await commands.RepairOptionsAsync(actor, id, position, q, page, ct)); }
        catch (EquipmentProblem problem) { return ProblemResponse(problem); }
    }

    [HttpGet("{id:long}/repair-origin")]
    [SessionActivity]
    public async Task<IActionResult> ExecutionRepairOrigin(long id, [FromQuery] int position, [FromQuery] string? returnUrl,
        [FromServices] MaintenanceRepairOrigins origins, CancellationToken ct)
    {
        if (await transactions.ReadActorAsync(HttpContext) is not { } actor) return Challenge();
        if (!ModelState.IsValid || Request.Query["position"].Count != 1 || Request.Query["returnUrl"].Count > 1 ||
            position is < 1 or > 30) return BadRequest();
        try
        {
            var back = Url.IsLocalUrl(returnUrl) ? MaintenanceNavigation.SafeReturn(HttpContext, returnUrl) :
                MaintenanceNavigation.Base(HttpContext);
            var token = await origins.IssueAsync(actor, id, position, back, ct);
            return LocalRedirect(QueryHelpers.AddQueryString(Url.Content("~/requests/create")!, "maintenanceOrigin", token));
        }
        catch (EquipmentProblem problem) { return ProblemResponse(problem); }
    }

    private void ValidateExecutionForm(MaintenanceExecutionInput input, MaintenanceExecutionAction action)
    {
        var emptyUploadAllowed = action == MaintenanceExecutionAction.Complete && Request.Form.Files.Count == 0 &&
            Request.GetTypedHeaders().ContentType?.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase) == true;
        if (!ModelState.IsValid || Request.Form.Any(field => field.Value.Count > 1 ||
                (!ExecutionFields.Contains(field.Key) && !(emptyUploadAllowed &&
                    field.Key.Equals(nameof(input.Files), StringComparison.OrdinalIgnoreCase) &&
                    field.Value.Count == 1 && field.Value[0] == ""))))
            throw new EquipmentProblem("Проверьте значения полей формы.", status: 400);
        if (input.HistoryPage is < 1 or > int.MaxValue / 50 || input.FilePage is < 1 or > int.MaxValue / 50 ||
            input.BeforeComment is <= 0 || input.AfterComment is <= 0 ||
            input.BeforeComment != null && input.AfterComment != null)
            throw new EquipmentProblem("Недопустимый контекст карточки.", status: 400);
        var submitted = Request.Form.Files.Count(file => file.Length > 0 || !string.IsNullOrEmpty(file.FileName));
        if (submitted != input.Files.Count)
            throw new EquipmentProblem("Проверьте поля вложений.", "Files", 400);
    }

    private Task<IActionResult> ExecutionErrorAsync(EquipmentActor actor, long id, string operation,
        MaintenanceExecutionInput input, EquipmentProblem problem, CancellationToken ct)
    {
        Response.StatusCode = problem.Status;
        var values = Request.Form.Where(field => ExecutionFields.Contains(field.Key) &&
                field.Key is not ("__RequestVerificationToken" or "CommandId" or "Version" or "ReturnUrl") && field.Value.Count == 1)
            .ToDictionary(field => field.Key, field => (string?)field.Value[0], StringComparer.OrdinalIgnoreCase);
        var error = new MaintenanceOperationError(operation, problem.Message, problem.Field, values);
        return RenderDetailAsync(actor, id, input.ReturnUrl, Math.Max(1, input.HistoryPage),
            input.BeforeComment is > 0 && input.AfterComment == null ? input.BeforeComment : null,
            input.AfterComment is > 0 && input.BeforeComment == null ? input.AfterComment : null, ct, error);
    }

    private string ExecutionDestination(long id, string? returnUrl, int historyPage, int filePage, long? before, long? after)
    {
        var destination = MaintenanceNavigation.Detail(HttpContext, id, returnUrl);
        if (historyPage > 1)
            destination = QueryHelpers.AddQueryString(destination, "historyPage", historyPage.ToString(CultureInfo.InvariantCulture));
        if (filePage > 1)
            destination = QueryHelpers.AddQueryString(destination, "filePage", filePage.ToString(CultureInfo.InvariantCulture));
        if (before is > 0 && after == null)
            destination = QueryHelpers.AddQueryString(destination, "beforeComment", before.Value.ToString(CultureInfo.InvariantCulture));
        if (after is > 0 && before == null)
            destination = QueryHelpers.AddQueryString(destination, "afterComment", after.Value.ToString(CultureInfo.InvariantCulture));
        return destination;
    }

    private static bool TryExecutionAction(string operation, out MaintenanceExecutionAction action)
    {
        action = operation switch
        {
            "start" => MaintenanceExecutionAction.Start,
            "mark" => MaintenanceExecutionAction.Mark,
            "clear" => MaintenanceExecutionAction.Clear,
            "link" => MaintenanceExecutionAction.Link,
            "confirm-shared" => MaintenanceExecutionAction.ConfirmShared,
            "complete" => MaintenanceExecutionAction.Complete,
            "cancel" => MaintenanceExecutionAction.Cancel,
            "void" => MaintenanceExecutionAction.Void,
            _ => (MaintenanceExecutionAction)(-1)
        };
        return Enum.IsDefined(action);
    }
}
