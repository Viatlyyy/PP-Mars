using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.MaintenanceRegistry;

public sealed record MaintenancePlanReceipt(long Id, uint Version);
public sealed class MaintenanceOverlapProblem(MaintenanceOverlapWarning warning)
    : Exception("Обнаружено пересечение. Проверьте возможность параллельной работы и поясните решение.")
{
    public MaintenanceOverlapWarning Warning { get; } = warning;
}

public sealed class MaintenancePlanningCommands(MarsDbContext db, EquipmentTransactions transactions,
    MaintenanceTransactions maintenance, AccountTransactions audit, RequestCorrelation correlation,
    EquipmentProof equipmentProof, MaintenancePlanningProofs proofs, TimeProvider time,
    ILogger<MaintenancePlanningCommands> logger)
{
    internal static string Operation(long? editId, long? relatedId) => editId is not null ? "Maintenance.EditPlan" :
        relatedId is not null ? "Maintenance.FollowUp" : "Maintenance.Create";

    public async Task<MaintenancePlanReceipt> SaveAsync(EquipmentActor actor, long? editId, long? relatedId,
        MaintenancePlanInput input, CancellationToken cancellation)
    {
        try
        {
            return await transactions.RunAsync(actor, fresh => SaveInTransaction(fresh, editId, relatedId, input, cancellation),
                cancellation, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation } postgres)
        {
            logger.LogWarning("Maintenance plan database guard {Correlation} {SqlState} {Constraint}",
                correlation.Id, postgres.SqlState, postgres.ConstraintName);
            if (postgres.MessageText == "Maintenance cannot be planned in the past")
                throw MaintenancePlanningRules.PastStart();
            throw new EquipmentProblem("Не удалось сохранить план. Проверьте исходные данные и актуальность задания.",
                status: StatusCodes.Status409Conflict);
        }
    }

    private async Task<MaintenancePlanReceipt> SaveInTransaction(EquipmentActor actor, long? editId, long? relatedId,
        MaintenancePlanInput input, CancellationToken ct)
    {
        var parentId = editId ?? relatedId;
        var preview = parentId is { } known
            ? await db.VisibleMaintenance(actor.Account, includeVoided: true).AsNoTracking()
                .Where(row => row.Id == known).Select(row => new { row.EquipmentId }).SingleOrDefaultAsync(ct)
                ?? throw EquipmentTransactions.Missing()
            : null;
        RequireCoordinator(actor);
        var equipmentId = preview?.EquipmentId ?? input.EquipmentId
            ?? throw new EquipmentProblem("Выберите оборудование.", "EquipmentId");
        if (equipmentId <= 0 || input.EquipmentId is { } sentEquipment && sentEquipment != equipmentId)
            throw EquipmentTransactions.Missing();

        var payload = Normalize(editId, relatedId, equipmentId, input);
        var operation = Operation(editId, relatedId);
        var hash = EquipmentTransactions.Hash(payload);
        var prior = await transactions.LockCommandAsync(actor, operation, input.CommandId, ct);
        if (prior is not null)
        {
            var receipt = await ReadAuthorizedReceipt(actor, prior, editId, relatedId, ct);
            EquipmentTransactions.VerifyCommandPayload(prior, hash);
            return receipt;
        }

        await MaintenancePlanningLock.EnterAsync(db, ct);
        var machine = await transactions.LockEquipmentAsync(actor, equipmentId, null, ct);
        if (machine.Mode != EquipmentMode.Working || machine.IsArchived || machine.SiteId is not { } siteId ||
            !actor.Account.Includes(siteId))
            throw new EquipmentProblem("Для планирования нужен действующий рабочий паспорт.", "EquipmentId",
                StatusCodes.Status409Conflict);
        if (editId is null && input.EquipmentVersion != machine.Version)
            throw new EquipmentProblem("Паспорт изменился или оборудование не подтверждено. Выберите его повторно.",
                "EquipmentId", StatusCodes.Status409Conflict);

        MaintenanceTemplate? template = null;
        if (payload.TemplateId is { } templateId)
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.maintenance_templates WHERE id = {templateId} AND site_id = {siteId} FOR SHARE", ct);
            template = await db.MaintenanceTemplates.AsNoTracking()
                .SingleOrDefaultAsync(row => row.Id == templateId && row.SiteId == siteId, ct);
        }

        MaintenanceTask? original = null;
        if (parentId is { } parent)
        {
            original = await maintenance.LockTaskAsync(actor, parent, ct, includeVoided: true);
            EquipmentTransactions.RequireVersion(input.Version);
            if (original.Version != input.Version || original.EquipmentId != machine.Id)
                throw EquipmentTransactions.Conflict();
            if (relatedId is not null && !MaintenancePlanningRules.CanFollow(original))
                throw new EquipmentProblem("Связанное задание создаётся по завершённому или отменённому ТО.",
                    status: StatusCodes.Status409Conflict);
        }

        var task = editId is not null ? original : null;
        if (task is not null && (!MaintenancePlanningRules.IsOpen(task) || task.SiteId != siteId ||
            payload.AdjustInProgress != (task.Status == MaintenanceStatus.InProgress)))
            throw EquipmentTransactions.Conflict();

        if (!payload.AdjustInProgress)
            await equipmentProof.EnsureAsync(machine, [], null, ct);
        if (payload.TemplateId is not null && (task?.TemplateId != payload.TemplateId || payload.TemplateProof is not null))
            RequireTemplate(actor, template, payload.TemplateProof);

        var before = task is null ? null : Snapshot(task);
        var start = payload.Start ?? task!.PlannedStartAt;
        var minutes = payload.End is { } end ? MaintenancePlanningRules.Duration(start, end) : payload.Minutes!.Value;
        var finish = MaintenancePlanningRules.End(start, minutes, payload.AdjustInProgress ? "PlannedEnd" : "PlannedMinutes");
        var planChanged = task is not null && (task.PlannedStartAt != start || task.PlannedMinutes != minutes);
        var assignmentChanged = task is not null && task.AssigneeId != payload.AssigneeId;
        var now = time.GetUtcNow().UtcDateTime;
        if ((task is null || task.PlannedStartAt != start) && start < now)
            throw MaintenancePlanningRules.PastStart();
        if (payload.AdjustInProgress && planChanged && finish <= now)
            throw new EquipmentProblem("Новое окончание должно быть позже текущего времени.", "PlannedEnd");
        if (planChanged)
            MaintenancePlanningRules.Reason(payload.PlanReason, "PlanReason", required: true);
        if (assignmentChanged)
            MaintenancePlanningRules.Reason(payload.AssignmentReason, "AssignmentReason", required: true);
        if (payload.AdjustInProgress && payload.AssigneeId is null)
            throw new EquipmentProblem("У выполняемого задания должен быть исполнитель.", "AssigneeId");

        string? assignedName = null;
        if (payload.AssigneeId is { } assignee)
        {
            var candidates = task is null || assignmentChanged
                ? RepairWorkflowRules.EligiblePeople(db, siteId) : db.Users.AsNoTracking();
            assignedName = await candidates.Where(row => row.Id == assignee).Select(row => row.FullName).SingleOrDefaultAsync(ct)
                ?? throw new EquipmentProblem("Выберите доступного исполнителя участка.", "AssigneeId");
        }

        JsonElement? checklist = payload.Items is null ? null : MaintenanceChecklist.Serialize(payload.Items);
        var edited = task is not null && !payload.AdjustInProgress && UpdateContent(task, payload);
        if (task is not null && !planChanged && !assignmentChanged && !edited)
            throw new EquipmentProblem("Данные плана совпадают с сохранёнными.");

        MaintenanceOverlapRow[]? approved = null;
        if (task is null || planChanged || assignmentChanged)
            approved = await CheckOverlap(actor, payload, start, finish, ct);

        if (task is null)
        {
            task = new MaintenanceTask
            {
                EquipmentId = machine.Id, SiteId = siteId, CreatedById = actor.Account.Id, RelatedTaskId = relatedId,
                Title = payload.Title!, Status = MaintenanceStatus.Scheduled, Notes = payload.Notes, TemplateId = payload.TemplateId,
                Checklist = checklist!.Value, PlannedStartAt = start, PlannedMinutes = minutes, AssigneeId = payload.AssigneeId
            };
            db.MaintenanceTasks.Add(task);
        }
        else
        {
            task.PlannedStartAt = start;
            task.PlannedMinutes = minutes;
            task.AssigneeId = payload.AssigneeId;
        }

        await db.SaveChangesAsync(ct);
        var after = Snapshot(task);
        if (before is null)
            maintenance.Event(actor, task.Id, WorkEventKind.Created, next: new
            {
                status = task.Status.ToString(), equipment_id = machine.Id, equipment_name = machine.Name,
                inventory_number = machine.InventoryNumber, site_id = siteId, related_task_id = relatedId,
                title = task.Title, notes = task.Notes, template_id = task.TemplateId, checklist = task.Checklist,
                planned_start_at = task.PlannedStartAt, planned_minutes = task.PlannedMinutes, planned_end_at = task.PlannedEndAt,
                assignee_id = task.AssigneeId, assignee_name = assignedName
            });
        else
        {
            if (planChanged)
                maintenance.Event(actor, task.Id, "PlanChanged", before.Interval, after.Interval, payload.PlanReason);
            if (assignmentChanged)
            {
                var oldName = before.AssigneeId is { } oldAssignee
                    ? await db.Users.AsNoTracking().Where(row => row.Id == oldAssignee).Select(row => row.FullName).SingleOrDefaultAsync(ct)
                    : null;
                maintenance.Event(actor, task.Id, "AssignmentChanged",
                    new { assignee_id = before.AssigneeId, assignee_name = oldName },
                    new { assignee_id = task.AssigneeId, assignee_name = assignedName }, payload.AssignmentReason,
                    subjectUserId: task.AssigneeId);
            }
            if (edited)
                maintenance.Event(actor, task.Id, "TaskEdited", before.Content, after.Content);
        }
        if (approved is not null)
            maintenance.Event(actor, task.Id, "OverlapConfirmed",
                next: new { visible_task_ids = approved.Select(row => row.Id).ToArray() }, reason: payload.OverlapReason);
        audit.Audit(operation, "Succeeded", correlation.Id, actor.Account.Id, actor.Account.FullName,
            "MaintenanceTask", task.Id, JsonSerializer.SerializeToElement(new { related_task_id = relatedId }));
        var result = new MaintenancePlanReceipt(task.Id, task.Version);
        transactions.AddCommand(actor, operation, input.CommandId, hash, new { result.Id, result.Version, RelatedId = relatedId });
        return result;
    }

    public Task<MaintenancePlanReceipt?> FindReceiptAsync(EquipmentActor actor, long? editId, long? relatedId,
        Guid key, CancellationToken cancellation) =>
        transactions.RunAsync<MaintenancePlanReceipt?>(actor, async fresh =>
        {
            if (editId is { } id && !await db.VisibleMaintenance(fresh.Account, includeVoided: true)
                    .AnyAsync(row => row.Id == id, cancellation) ||
                relatedId is { } origin && !await db.VisibleMaintenance(fresh.Account, includeVoided: true)
                    .AnyAsync(row => row.Id == origin, cancellation))
                throw EquipmentTransactions.Missing();
            RequireCoordinator(fresh);
            var prior = await transactions.LockCommandAsync(fresh, Operation(editId, relatedId), key, cancellation);
            return prior is null ? null : await ReadAuthorizedReceipt(fresh, prior, editId, relatedId, cancellation);
        }, cancellation, write: false);

    private async Task<MaintenancePlanReceipt> ReadAuthorizedReceipt(EquipmentActor actor, WorkEvent prior,
        long? editId, long? relatedId, CancellationToken ct)
    {
        var data = prior.NewValues!.Value;
        var id = data.GetProperty("Id").GetInt64();
        var storedRelated = data.GetProperty("RelatedId");
        if (!await db.VisibleMaintenance(actor.Account, includeVoided: true).AnyAsync(row => row.Id == id, ct))
            throw EquipmentTransactions.Missing();
        if (editId is not null && id != editId || relatedId is not null && storedRelated.GetInt64() != relatedId)
            throw new EquipmentProblem("Этот ключ использован для другого задания.", "CommandId", StatusCodes.Status409Conflict);
        return new(id, data.GetProperty("Version").GetUInt32());
    }

    private async Task<MaintenanceOverlapRow[]?> CheckOverlap(EquipmentActor actor, PlanPayload payload,
        DateTime start, DateTime end, CancellationToken ct)
    {
        var visible = db.VisibleMaintenance(actor.Account).Select(row => row.Id);
        var overlaps = await db.MaintenanceTasks.AsNoTracking().Where(row => row.Id != payload.EditId &&
                row.VoidedAt == null && (row.Status == MaintenanceStatus.Scheduled || row.Status == MaintenanceStatus.InProgress) &&
                (row.EquipmentId == payload.EquipmentId || payload.AssigneeId != null && row.AssigneeId == payload.AssigneeId) &&
                row.PlannedStartAt < end && row.PlannedEndAt > start)
            .OrderBy(row => row.Id)
            .Select(row => new
            {
                row.Id, row.Version, Visible = visible.Contains(row.Id), row.PlannedStartAt, row.PlannedEndAt,
                SameEquipment = row.EquipmentId == payload.EquipmentId,
                SameAssignee = payload.AssigneeId != null && row.AssigneeId == payload.AssigneeId
            }).ToArrayAsync(ct);
        if (overlaps.Length == 0)
            return null;

        var scope = new
        {
            Actor = actor.Account.Id, Plan = payload with { OverlapToken = null, OverlapReason = null },
            Start = start, End = end, Conflicts = overlaps.Select(row => new { row.Id, row.Version, row.Visible }).ToArray()
        };
        var allowed = overlaps.Where(row => row.Visible).OrderBy(row => row.PlannedStartAt).ThenBy(row => row.Id)
            .Select(row => new MaintenanceOverlapRow(row.Id, row.PlannedStartAt, row.PlannedEndAt, row.SameEquipment, row.SameAssignee))
            .ToArray();
        if (!proofs.MatchesOverlap(payload.OverlapToken, scope) || string.IsNullOrEmpty(payload.OverlapReason))
            throw new MaintenanceOverlapProblem(new(proofs.Overlap(scope), allowed, overlaps.Any(row => !row.Visible)));
        return allowed;
    }

    internal static void RequireCoordinator(EquipmentActor actor)
    {
        if (!MaintenanceAccess.CanPlan(actor.Account))
            throw EquipmentTransactions.Denied();
    }

    private void RequireTemplate(EquipmentActor actor, MaintenanceTemplate? template, string? token)
    {
        if (template is not { IsActive: true })
            throw new EquipmentProblem("Выбранный шаблон недоступен. Выберите действующий шаблон текущего участка.",
                "TemplateId", StatusCodes.Status409Conflict);
        var items = MaintenanceChecklist.Parse(template.Checklist, allowEmpty: true);
        if (items.Length == 0 || items.Any(item => item.Outcome is not null || item.Explanation is not null))
            throw new EquipmentProblem("Исправьте чек-лист шаблона перед применением.", "TemplateId");
        if (!proofs.MatchesTemplate(actor.Account.Id, template, token))
            throw new EquipmentProblem("Шаблон изменился или не был выбран. Загрузите его актуальные пункты.",
                "TemplateId", StatusCodes.Status409Conflict);
    }

    private static PlanPayload Normalize(long? editId, long? relatedId, long equipmentId, MaintenancePlanInput input)
    {
        if (input.AdjustInProgress && (editId is null || input.Title is not null || input.Notes is not null ||
            input.PlannedStart is not null || input.TemplateId is not null || input.Items.Count > 0) ||
            !input.AdjustInProgress && input.PlannedEnd is not null)
            throw new EquipmentProblem("Проверьте поля для текущего состояния задания.");
        if (!input.AdjustInProgress && input.PlannedMinutes is null or < 15 or > 1440)
            throw MaintenancePlanningRules.InvalidDuration("PlannedMinutes");
        if (input.AssigneeId is <= 0 || input.TemplateId is <= 0)
            throw new EquipmentProblem("Выберите допустимые значения исполнителя и шаблона.");

        return new(editId, relatedId, equipmentId, input.EquipmentVersion, input.Version, input.AdjustInProgress,
            input.AdjustInProgress ? null : EquipmentProof.Text(input.Title, 5, 150, "Title", required: true),
            input.AdjustInProgress ? null : MaintenancePlanningRules.ParseMoscow(input.PlannedStart, "PlannedStart"),
            input.AdjustInProgress ? MaintenancePlanningRules.ParseMoscow(input.PlannedEnd, "PlannedEnd") : null,
            input.AdjustInProgress ? null : input.PlannedMinutes, input.AssigneeId, input.TemplateId, input.TemplateProof,
            input.AdjustInProgress ? null : MaintenanceChecklist.New(input.Items, input.ConfirmDuplicateItems),
            EquipmentProof.Text(input.Notes, 0, 2000, "Notes"), MaintenancePlanningRules.Reason(input.PlanReason, "PlanReason"),
            MaintenancePlanningRules.Reason(input.AssignmentReason, "AssignmentReason"), input.OverlapToken,
            MaintenancePlanningRules.Reason(input.OverlapReason, "OverlapReason"));
    }

    private static bool UpdateContent(MaintenanceTask task, PlanPayload payload)
    {
        var checklist = MaintenanceChecklist.ReplaceDraft(task.Checklist, payload.Items!);
        var changed = checklist is not null || task.Title != payload.Title || task.Notes != payload.Notes || task.TemplateId != payload.TemplateId;
        if (changed)
        {
            task.Title = payload.Title!;
            task.Notes = payload.Notes;
            task.TemplateId = payload.TemplateId;
            if (checklist is { } updated)
                task.Checklist = updated;
        }
        return changed;
    }

    private static PlanSnapshot Snapshot(MaintenanceTask task) =>
        new(task.AssigneeId, new { planned_start_at = task.PlannedStartAt, planned_minutes = task.PlannedMinutes,
            planned_end_at = task.PlannedEndAt },
            new { title = task.Title, notes = task.Notes, template_id = task.TemplateId, checklist = task.Checklist });

    private sealed record PlanSnapshot(long? AssigneeId, object Interval, object Content);

    private sealed record PlanPayload(long? EditId, long? RelatedId, long EquipmentId, uint? EquipmentVersion, uint? Version,
        bool AdjustInProgress, string? Title, DateTime? Start, DateTime? End, int? Minutes, long? AssigneeId,
        long? TemplateId, string? TemplateProof, MaintenanceChecklistItem[]? Items, string? Notes, string? PlanReason,
        string? AssignmentReason, string? OverlapToken, string? OverlapReason);
}
