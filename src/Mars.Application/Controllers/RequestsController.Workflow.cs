using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Controllers;

public sealed partial class RequestsController
{
    private const int WorkflowRequestBytes = 96 * 1024;

    [HttpPost("{id:long}/workflow/assign")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Assign(long id, [FromForm] RepairAssignmentInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Assign, input, context, ct);

    [HttpPost("{id:long}/workflow/deadline")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Deadline(long id, [FromForm] RepairDeadlineInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Deadline, input, context, ct);

    [HttpPost("{id:long}/workflow/priority")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Priority(long id, [FromForm] RepairPriorityInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Priority, input, context, ct);

    [HttpPost("{id:long}/workflow/description")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 65536)]
    public Task<IActionResult> Description(long id, [FromForm] RepairDescriptionInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Description, input, context, ct);

    [HttpPost("{id:long}/workflow/category")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Category(long id, [FromForm] RepairCategoryInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Category, input, context, ct);

    [HttpPost("{id:long}/workflow/start")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Start(long id, [FromForm] RepairStartInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Start, input, context, ct);

    [HttpPost("{id:long}/workflow/wait")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Wait(long id, [FromForm] RepairWaitInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Wait, input, context, ct);

    [HttpPost("{id:long}/workflow/resume")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Resume(long id, [FromForm] RepairResumeInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Resume, input, context, ct);

    [HttpPost("{id:long}/workflow/cancel")]
    [RequestSizeLimit(WorkflowRequestBytes)]
    [RequestFormLimits(ValueCountLimit = 32, ValueLengthLimit = 25000)]
    public Task<IActionResult> Cancel(long id, [FromForm] RepairCancelInput input, [FromQuery] WorkflowLocation context,
        CancellationToken ct) => ApplyWorkflowAsync(id, RepairAction.Cancel, input, context, ct);

    [HttpGet("{id:long}/workflow/{actionName}/status")]
    public Task<IActionResult> WorkflowStatus(long id, string actionName, Guid commandId,
        [FromQuery] WorkflowLocation context, CancellationToken ct) =>
        WithActorAsync(async actor =>
        {
            if (!RepairWorkflowText.TryAction(actionName, out var action)) return Missing();
            var receipt = await workflowCommands.FindResultAsync(actor, id, action, commandId, ct);
            if (receipt is null) return Missing();
            SetWorkflowFeedback(receipt, actor, id);
            return Json(new { url = WorkflowLink(id, context with { HistoryPage = 1, HistoryAnchor = null }), receipt.Changed });
        });

    private Task<IActionResult> ApplyWorkflowAsync(long id, RepairAction action, RepairWorkflowInput input,
        WorkflowLocation context, CancellationToken ct) => WithActorAsync(async actor =>
    {
        try
        {
            var receipt = await workflowCommands.ExecuteAsync(actor, id, action, input, ModelState.IsValid, ct);
            var destination = WorkflowLink(id, context with { HistoryPage = 1, HistoryAnchor = null });
            SetWorkflowFeedback(receipt, actor, id);
            return BrowserRequests.IsBackground(Request) ? Json(new { url = destination }) : SeeOther(destination);
        }
        catch (EquipmentProblem problem) when (problem.Status == StatusCodes.Status403Forbidden)
        {
            await workflowCommands.AuditDeniedAsync(actor, id, action, ct);
            throw;
        }
        catch (EquipmentProblem problem) when (problem.Status is 400 or 409 or 422)
        {
            return await transactions.RunAsync<IActionResult>(actor, async fresh =>
            {
                var repair = await commands.LockRepairAsync(fresh.Account, id, ct);
                if (!RepairWorkflowRules.CanReplay(fresh.Account, repair, action))
                    throw EquipmentTransactions.Denied();
                var page = await queries.DetailAsync(fresh.Account, id, context.HistoryPage, Back(context.ReturnUrl), ct,
                    context.NormalizedTab, context.EpisodePage, context.WaitPage, context.HistoryAnchor);
                if (page is null) return Missing();

                foreach (var entry in ModelState.Values.Where(entry => entry.Errors.Count > 0))
                {
                    entry.Errors.Clear();
                    entry.Errors.Add("Проверьте значение поля.");
                }
                ModelState.AddModelError(problem.Field, problem.Message);
                var conflict = problem.Status == StatusCodes.Status409Conflict;
                if (conflict)
                {
                    input.Version = repair.Version;
                    input.CommandId = Guid.NewGuid();
                }
                Response.StatusCode = problem.Status;
                return View("Detail", page with { Form = await WorkflowFormAsync(fresh, repair, page, action, context, input, conflict, ct) });
            }, ct, write: false);
        }
    });

    private async Task<RepairWorkflowForm> WorkflowFormAsync(EquipmentActor actor, Library.Model.RepairRequest repair,
        RepairDetailPage page, RepairAction action, WorkflowLocation context, RepairWorkflowInput? input, bool conflict,
        CancellationToken ct)
    {
        var canApply = page.Workflow.Actions.Contains(action) &&
            (action != RepairAction.Start || page.Workflow.StartBlockers.Count == 0);
        var coordinator = RepairWorkflowRules.IsCoordinator(actor.Account);
        var canDelegate = coordinator && action is RepairAction.Start or RepairAction.Wait or RepairAction.Resume;
        var people = canApply && (action == RepairAction.Assign || canDelegate)
            ? await workflowQueries.PeopleAsync(repair.SiteId, ct) : [];
        var (categories, other) = canApply && action == RepairAction.Category
            ? await workflowQueries.CategoryOptionsAsync(ct) : ([], null);
        if (input is null)
        {
            input = action switch
            {
                RepairAction.Assign => new RepairAssignmentInput { AssigneeId = repair.AssigneeId },
                RepairAction.Deadline => new RepairDeadlineInput { Deadline = RepairWorkflowText.LocalDeadline(repair.DeadlineAt) },
                RepairAction.Description => new RepairDescriptionInput { Subject = repair.Subject, Description = repair.Description },
                RepairAction.Priority => new RepairPriorityInput { Priority = repair.Priority },
                RepairAction.Category => new RepairCategoryInput { CategoryId = repair.FaultCategoryId, CategoryNotes = repair.CategoryNotes },
                RepairAction.Start => new RepairStartInput(),
                RepairAction.Wait => new RepairWaitInput(),
                RepairAction.Resume => new RepairResumeInput(),
                RepairAction.Cancel => new RepairCancelInput(),
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            input.Version = repair.Version;
            input.CommandId = Guid.NewGuid();
        }
        var route = $"workflow/{RepairWorkflowText.Route(action)}";
        return new(action, input, people, categories, repair.AssigneeId, canDelegate,
            canDelegate && repair.AssigneeId != actor.Account.Id, page.Workflow.Episode != null, conflict,
            WorkflowLink(repair.Id, context, route + "/status"), WorkflowLink(repair.Id, context, route), actor.Account.Id)
        {
            OtherCategoryId = other,
            CanSubmit = canApply
        };
    }

    private void SetWorkflowFeedback(RepairWorkflowReceipt receipt, EquipmentActor actor, long id) =>
        TempData["RepairFeedback"] = FeedbackKey(receipt.Changed ? "workflow-changed" : "workflow-same", actor.Account.Id, id);

    private string WorkflowLink(long id, WorkflowLocation context, string? suffix = null)
    {
        var path = $"{Url.Content("~/requests")}/{id}" + (suffix is null ? "" : "/" + suffix);
        return QueryHelpers.AddQueryString(path, new Dictionary<string, string?>
        {
            ["returnUrl"] = Back(context.ReturnUrl),
            ["tab"] = context.NormalizedTab,
            ["historyPage"] = context.HistoryPage > 1 ? context.HistoryPage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["episodePage"] = context.EpisodePage > 1 ? context.EpisodePage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["waitPage"] = context.WaitPage > 1 ? context.WaitPage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["resultPage"] = context.ResultPage > 1 ? context.ResultPage.ToString(System.Globalization.CultureInfo.InvariantCulture) : null,
            ["beforeComment"] = context.BeforeComment?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["afterComment"] = context.AfterComment?.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["historyAnchor"] = context.HistoryAnchor?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        });
    }
}

public sealed record WorkflowLocation
{
    public string? ReturnUrl { get; set; }
    public string? Tab { get; set; }
    public int HistoryPage { get; set; }
    public long? HistoryAnchor { get; set; }
    public int EpisodePage { get; set; }
    public int WaitPage { get; set; }
    public int ResultPage { get; set; }
    public long? BeforeComment { get; set; }
    public long? AfterComment { get; set; }
    internal string NormalizedTab => Tab is "comments" or "episodes" or "results" ? Tab : "history";
}
