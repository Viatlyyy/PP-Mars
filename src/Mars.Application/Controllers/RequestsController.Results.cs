using System.Globalization;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Controllers;

public sealed partial class RequestsController
{
    private const long ResultRequestBytes = 54 * 1024 * 1024;

    [HttpPost("{id:long}/results/{operation}")]
    [RequestSizeLimit(ResultRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 48, ValueLengthLimit = 65536)]
    public Task<IActionResult> ResultCommand(long id, string operation, [FromForm] RepairResultInput input,
        [FromQuery] WorkflowLocation context, [FromForm] string? intent, CancellationToken ct) => WithActorAsync(async actor =>
    {
        if (!TryResultAction(operation, out var action)) return Missing();
        try
        {
            await CheckEventAccessAsync(actor, id, action, false, ct);
            if (intent == "refresh")
                return await transactions.RunAsync<IActionResult>(actor, async fresh =>
                {
                    var repair = await commands.LockRepairAsync(fresh.Account, id, ct);
                    var page = await queries.DetailAsync(fresh.Account, id, context.HistoryPage, Back(context.ReturnUrl), ct,
                        context.NormalizedTab, context.EpisodePage, context.WaitPage, context.HistoryAnchor) ?? throw RepairAccess.Missing();
                    input.Version = repair.Version; input.CommandId = Guid.NewGuid();
                    input.ResultEventId = await db.WorkEvents.Where(e => e.RepairRequestId == id && e.Kind == WorkEventKind.ResultSubmitted)
                        .Select(e => (long?)e.Id).MaxAsync(ct);
                    ModelState.Clear();
                    ModelState.AddModelError("", "Проверьте актуальные сведения и сохранённый текст, затем подтвердите действие. После перезагрузки файлы нужно выбрать повторно.");
                    page = await WithDiscussionAsync(fresh, repair, page, context, operation, input, null, ct, allowStale: true);
                    return View("Detail", page);
                }, ct, write: false);
            ValidateEventForm(input.Files, action == RepairResultAction.Submit);
            if (action == RepairResultAction.Submit)
                foreach (var name in new[] { "Outcome", "ObservedCondition" })
                    if (Request.Form[name].Any(value => long.TryParse(value, out _)))
                        throw new EquipmentProblem("Выберите значение из списка.", name, 400);
            var files = action == RepairResultAction.Submit ? await eventFiles.PrepareResultAsync(actor, id, input, ct) : [];
            await resultCommands.ExecuteAsync(actor, id, action, input, files, ct);
            return EventSuccess(id, context, "Результат действия сохранён.");
        }
        catch (PrivateFileValidationException error)
        { return await RenderEventErrorAsync(actor, id, context, new EquipmentProblem(error.Message, "Files"), action, input, null, ct); }
        catch (EquipmentProblem error) when (error.Status is 400 or 409 or 422)
        { return await RenderEventErrorAsync(actor, id, context, error, action, input, null, ct); }
        catch (EquipmentProblem error) when (error.Status == 403)
        { await resultCommands.AuditDeniedAsync(actor, id, action, ct); throw; }
    });

    [HttpGet("{id:long}/results/{operation}/status")]
    public Task<IActionResult> ResultStatus(long id, string operation, Guid commandId,
        [FromQuery] WorkflowLocation context, CancellationToken ct) => WithActorAsync(async actor =>
    {
        if (!TryResultAction(operation, out var action) || commandId == Guid.Empty) return Missing();
        var receipt = await resultCommands.FindResultAsync(actor, id, action, commandId, ct);
        return receipt == null ? Missing() : Json(new { url = EventLink(id, context, "results", resetResult: true) });
    });

    [HttpPost("{id:long}/comments")]
    [RequestSizeLimit(ResultRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 32, ValueLengthLimit = 65536)]
    public Task<IActionResult> Comment(long id, [FromForm] RepairCommentInput input,
        [FromQuery] WorkflowLocation context, CancellationToken ct) => WithActorAsync(async actor =>
    {
        try
        {
            await CheckEventAccessAsync(actor, id, null, true, ct);
            ValidateEventForm(input.Files, true);
            var files = await eventFiles.PrepareAsync(input.Files, ct);
            await commentCommands.AddAsync(actor, id, input, files, ct);
            return EventSuccess(id, context, "Комментарий добавлен.", "comments", resetResult: false, resetComments: true);
        }
        catch (PrivateFileValidationException error)
        { return await RenderEventErrorAsync(actor, id, context, new EquipmentProblem(error.Message, "Files"), null, null, input, ct); }
        catch (EquipmentProblem error) when (error.Status is 400 or 409 or 422)
        { return await RenderEventErrorAsync(actor, id, context, error, null, null, input, ct); }
        catch (EquipmentProblem error) when (error.Status == 403)
        { await commentCommands.AuditDeniedAsync(actor, id, RepairCommentCommands.AddOperation, ct); throw; }
    });

    [HttpPost("{id:long}/comments/{comment:long}/hide")]
    public Task<IActionResult> HideComment(long id, long comment, [FromForm] RepairModerationInput input,
        [FromQuery] WorkflowLocation context, CancellationToken ct) => ModerateEventAsync(id, context, input, RepairCommentCommands.HideOperation,
            actor => commentCommands.HideAsync(actor, id, comment, input, ct), ct);

    [HttpPost("{id:long}/results/files/{file:guid}/hide")]
    public Task<IActionResult> HideResultFile(long id, Guid file, [FromForm] RepairModerationInput input,
        [FromQuery] WorkflowLocation context, CancellationToken ct) => ModerateEventAsync(id, context, input, RepairCommentCommands.HideFileOperation,
            actor => commentCommands.HideFileAsync(actor, id, file, input, ct), ct);

    [HttpGet("{id:long}/discussion/{operation}/status")]
    public Task<IActionResult> DiscussionStatus(long id, string operation, Guid commandId,
        [FromQuery] WorkflowLocation context, CancellationToken ct) => WithActorAsync(async actor =>
    {
        var name = operation switch { "comment" => RepairCommentCommands.AddOperation, "hide-comment" => RepairCommentCommands.HideOperation,
            "hide-file" => RepairCommentCommands.HideFileOperation, _ => null };
        if (name == null || commandId == Guid.Empty) return Missing();
        var receipt = await commentCommands.FindResultAsync(actor, id, name, commandId, ct);
        return receipt == null ? Missing() : Json(new { url = EventLink(id, context,
            operation == "comment" ? "comments" : context.NormalizedTab, resetComments: operation == "comment") });
    });

    private Task<IActionResult> ModerateEventAsync(long id, WorkflowLocation context, RepairModerationInput input, string operation,
        Func<EquipmentActor, Task<RepairCommentReceipt>> work, CancellationToken ct) => WithActorAsync(async actor =>
    {
        try
        {
            if (!ModelState.IsValid) throw new EquipmentProblem("Проверьте поля формы.", status: 400);
            await work(actor);
            return EventSuccess(id, context, "Содержимое скрыто.", context.NormalizedTab, resetResult: false);
        }
        catch (EquipmentProblem error) when (error.Status is 400 or 409 or 422)
        { return await RenderEventErrorAsync(actor, id, context, error, null, null, null, ct); }
        catch (EquipmentProblem error) when (error.Status == 403)
        { await commentCommands.AuditDeniedAsync(actor, id, operation, ct); throw; }
    });

    private void ValidateEventForm(IReadOnlyCollection<IFormFile> files, bool allowFiles)
    {
        if (!ModelState.IsValid) throw new EquipmentProblem("Проверьте значения полей формы.", status: 400);
        if (Request.Form.Files.Count != files.Count || !allowFiles && files.Count != 0)
            throw new EquipmentProblem("Проверьте поля вложений.", "Files", 400);
    }

    private Task<bool> CheckEventAccessAsync(EquipmentActor actor, long id, RepairResultAction? action, bool comment,
        CancellationToken ct) => transactions.RunAsync(actor, async fresh =>
    {
        var repair = await commands.LockRepairAsync(fresh.Account, id, ct);
        var allowed = action is { } selected ? RepairResultRules.CanReplay(fresh.Account, repair, selected) :
            comment && fresh.Account.Role is WorkRoles.SiteMaster or WorkRoles.Technician or WorkRoles.RepairCoordinator;
        if (!allowed) throw EquipmentTransactions.Denied();
        return true;
    }, ct, write: false);

    private Task<IActionResult> RenderEventErrorAsync(EquipmentActor actor, long id, WorkflowLocation context,
        EquipmentProblem error, RepairResultAction? action, RepairResultInput? result, RepairCommentInput? comment,
        CancellationToken ct) => transactions.RunAsync<IActionResult>(actor, async fresh =>
    {
        var repair = await commands.LockRepairAsync(fresh.Account, id, ct);
        var page = await queries.DetailAsync(fresh.Account, id, context.HistoryPage, Back(context.ReturnUrl), ct,
            context.NormalizedTab, context.EpisodePage, context.WaitPage, context.HistoryAnchor) ?? throw RepairAccess.Missing();
        foreach (var item in ModelState.Values) item.Errors.Clear();
        ModelState.AddModelError(error.Field, error.Message);
        if (result?.Files.Count > 0 || comment?.Files.Count > 0)
            ModelState.AddModelError("Files", "После полной перезагрузки страницы выберите те же файлы повторно. При потере ответа сначала проверьте результат операции.");
        page = await WithDiscussionAsync(fresh, repair, page, context, action?.ToString().ToLowerInvariant(), result, comment, ct, allowStale: true);
        Response.StatusCode = error.Status;
        return View("Detail", page);
    }, ct, write: false);

    private async Task<RepairDetailPage> WithDiscussionAsync(EquipmentActor actor, RepairRequest repair, RepairDetailPage page,
        WorkflowLocation context, string? panel, RepairResultInput? result, RepairCommentInput? comment,
        CancellationToken ct, bool allowStale = false)
    {
        var tab = comment != null ? "comments" : context.Tab is "history" or "episodes" or "results" ? context.Tab : "comments";
        var discussion = await discussions.ReadAsync(actor.Account, repair, tab, panel != null ? 1 : context.ResultPage,
            context.BeforeComment, context.AfterComment, ct);
        discussion = discussion with { BeforeComment = context.BeforeComment, AfterComment = context.AfterComment, ReturnResultPage = context.ResultPage };
        if (panel != null)
        {
            if (!TryResultAction(panel, out var action)) throw RepairAccess.Missing();
            if (!allowStale && !discussion.Actions.Contains(action))
            {
                if (!RepairResultRules.CanReplay(actor.Account, repair, action) ||
                    RepairResultRules.CanApply(actor.Account, repair, action, independent: true))
                    throw EquipmentTransactions.Denied();
                ModelState.AddModelError("", "Состояние заявки изменилось. Форма закрыта; при потере ответа проверьте результат предыдущей операции.");
                return page with { Discussion = discussion };
            }
            var input = result ?? new RepairResultInput { Version = repair.Version, CommandId = Guid.NewGuid(), ResultEventId = discussion.Result?.Id };
            var people = action == RepairResultAction.Submit && discussion.Coordinator ? await workflowQueries.PeopleAsync(repair.SiteId, ct) : [];
            IReadOnlyList<RepairCopyOption> documents = [];
            if (action == RepairResultAction.Submit && page.Row.Passport)
                documents = await db.Attachments.AsNoTracking().Where(f => f.EquipmentId == repair.EquipmentId && f.State == FileState.Ready &&
                    f.ReplacedAt == null && f.DocumentKind != null).OrderBy(f => f.OriginalName).ThenBy(f => f.Id)
                    .Select(f => new RepairCopyOption(f.Id, f.OriginalName, f.DocumentRevision, f.SizeBytes)).ToArrayAsync(ct);
            discussion = discussion with { Panel = action, ResultInput = input, People = people, Documents = documents };
        }
        if (comment != null) discussion = discussion with { CommentInput = comment };
        return page with { Discussion = discussion };
    }

    private IActionResult EventSuccess(long id, WorkflowLocation context, string message, string tab = "results",
        bool resetResult = true, bool resetComments = false)
    {
        TempData["RepairEventFeedback"] = message;
        var url = EventLink(id, context, tab, resetResult, resetComments);
        return BrowserRequests.IsBackground(Request) ? Json(new { url }) : SeeOther(url);
    }

    private string EventLink(long id, WorkflowLocation context, string tab, bool resetResult = false, bool resetComments = false) =>
        WorkflowLink(id, context with
        {
            Tab = tab, ResultPage = resetResult ? 1 : context.ResultPage,
            BeforeComment = resetComments ? null : context.BeforeComment,
            AfterComment = resetComments ? null : context.AfterComment
        });

    private static bool TryResultAction(string operation, out RepairResultAction action)
    {
        foreach (var candidate in Enum.GetValues<RepairResultAction>())
            if (candidate.ToString().ToLowerInvariant() == operation) { action = candidate; return true; }
        action = default; return false;
    }
}
