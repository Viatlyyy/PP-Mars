using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.MaintenanceRegistry;

public enum MaintenanceExecutionAction { Start, Mark, Clear, Link, Complete, Cancel, Void, ConfirmShared }

public sealed record MaintenanceExecutionReceipt(long Id, uint Version, bool Replay = false);

public sealed partial class MaintenanceExecutionCommands(MarsDbContext db, EquipmentTransactions transactions,
    MaintenanceTransactions maintenance, EquipmentProof proof, MaintenanceFiles files,
    AccountTransactions accounts, RequestCorrelation correlation)
{
    public const string ChecklistMarked = "ChecklistMarked";
    public const string ChecklistCorrected = "ChecklistCorrected";
    public const string ChecklistCleared = "ChecklistCleared";
    public const string IssueLinked = "IssueLinked";
    public const string IssueLinkChanged = "IssueLinkChanged";
    public const string SharedIssueConfirmed = "SharedIssueConfirmed";
    public const string Voided = "Voided";

    public async Task<MaintenanceExecutionReceipt> ExecuteAsync(EquipmentActor actor, long id,
        MaintenanceExecutionAction action, MaintenanceExecutionInput input, CancellationToken ct)
    {
        IReadOnlyList<PreparedUpload> uploads = [];
        if (input.Files.Count > 0)
        {
            if (action != MaintenanceExecutionAction.Complete)
                throw new EquipmentProblem("Вложения доступны в форме завершения.", "Files");
            await transactions.RunAsync(actor, fresh => CheckAccessAsync(fresh, id, action, ct), ct, write: false);
            uploads = await files.PrepareAsync(input.Files, ct);
        }

        try
        {
            return await transactions.RunAsync(actor, async fresh =>
            {
                var visible = await CheckAccessAsync(fresh, id, action, ct);
                EquipmentTransactions.RequireVersion(input.Version);
                ValidateActorFields(fresh.Account, action, input);
                var operation = Operation(action);
                var previous = await transactions.LockCommandAsync(fresh, operation, input.CommandId, ct);
                var data = Normalize(action, input);
                var hash = EquipmentTransactions.Hash(new
                {
                    format = 1, id, action = operation, version = input.Version, data, files = MaintenanceFiles.Fingerprint(uploads)
                });
                if (previous != null)
                {
                    var current = await maintenance.LockTaskAsync(fresh, id, ct, includeVoided: true);
                    RequireAccess(fresh.Account, current, action);
                    var receipt = ReadReceipt(previous.NewValues, id) ?? throw EquipmentTransactions.Missing();
                    EquipmentTransactions.VerifyCommandPayload(previous, hash);
                    return receipt with { Replay = true };
                }

                if (action is MaintenanceExecutionAction.Start or MaintenanceExecutionAction.Complete or
                    MaintenanceExecutionAction.Cancel or MaintenanceExecutionAction.Void)
                {
                    await MaintenancePlanningLock.EnterAsync(db, ct);
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT id FROM mars.equipment WHERE id = {visible.EquipmentId} FOR UPDATE", ct);
                }

                var task = await maintenance.LockTaskAsync(fresh, id, ct, includeVoided: true);
                RequireAccess(fresh.Account, task, action);
                if (task.Version != input.Version) throw EquipmentTransactions.Conflict();
                RequireState(task, action);
                var acting = UsesActing(action) ? await ReadActingAsync(fresh, task, data, ct) : null;
                switch (action)
                {
                    case MaintenanceExecutionAction.Start:
                        await StartAsync(fresh, task, acting!, await DatabaseNowAsync(ct), ct);
                        break;
                    case MaintenanceExecutionAction.Mark:
                    case MaintenanceExecutionAction.Clear:
                    case MaintenanceExecutionAction.Link:
                    case MaintenanceExecutionAction.ConfirmShared:
                        await UpdateItemAsync(fresh, task, action, data, acting!, await DatabaseNowAsync(ct), ct);
                        break;
                    case MaintenanceExecutionAction.Complete:
                        await CompleteAsync(fresh, task, data, acting!, uploads, ct);
                        break;
                    case MaintenanceExecutionAction.Cancel:
                        await SetStatusAsync(fresh, task, MaintenanceStatus.Cancelled, null, data.Reason!, null, ct);
                        break;
                    case MaintenanceExecutionAction.Void:
                        var now = await DatabaseNowAsync(ct);
                        task.VoidedAt = now;
                        task.VoidedById = fresh.Account.Id;
                        task.VoidReason = data.Reason;
                        maintenance.Event(fresh, id, Voided, previous: new { voided_at = (DateTime?)null },
                            next: new { voided_at = now, status = task.Status.ToString() }, reason: data.Reason).OccurredAt = now;
                        break;
                }

                await db.SaveChangesAsync(ct);
                var result = new MaintenanceExecutionReceipt(id, task.Version);
                transactions.AddCommand(fresh, operation, input.CommandId, hash, new { id, version = result.Version });
                Audit(fresh, id, action, "Succeeded");
                return result;
            }, ct, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation })
        {
            throw new EquipmentProblem($"Данные изменились или действие недоступно. Код обращения {correlation.Id:N}.", status: 409);
        }
    }

    public Task<MaintenanceExecutionReceipt?> FindAsync(EquipmentActor actor, long id, MaintenanceExecutionAction action,
        Guid key, CancellationToken ct) => transactions.RunAsync(actor, async fresh =>
    {
        await CheckAccessAsync(fresh, id, action, ct);
        if (key == Guid.Empty) return null;
        var command = await transactions.LockCommandAsync(fresh, Operation(action), key, ct);
        var task = await maintenance.LockTaskAsync(fresh, id, ct, includeVoided: true);
        RequireAccess(fresh.Account, task, action);
        return ReadReceipt(command?.NewValues, id);
    }, ct, write: false);

    public Task<bool> AuditDeniedAsync(EquipmentActor actor, long id, MaintenanceExecutionAction action, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            if (!await db.VisibleMaintenance(fresh.Account, includeVoided: true).AnyAsync(row => row.Id == id, ct))
                return false;
            Audit(fresh, id, action, "Denied");
            return true;
        }, ct, write: false);

    private void Audit(EquipmentActor actor, long id, MaintenanceExecutionAction action, string outcome) =>
        accounts.Audit(Operation(action), outcome, correlation.Id, actor.Account.Id, actor.Account.FullName,
            "MaintenanceTask", id);

    private async Task<MaintenanceTask> CheckAccessAsync(EquipmentActor fresh, long id, MaintenanceExecutionAction action,
        CancellationToken ct)
    {
        var task = await db.VisibleMaintenance(fresh.Account, includeVoided: true).SingleOrDefaultAsync(row => row.Id == id, ct)
            ?? throw EquipmentTransactions.Missing();
        RequireAccess(fresh.Account, task, action);
        return task;
    }

    private static void RequireAccess(AccountAccess account, MaintenanceTask task, MaintenanceExecutionAction action)
    {
        var permitted = action switch
        {
            MaintenanceExecutionAction.Cancel => MaintenanceAccess.CanPlan(account),
            MaintenanceExecutionAction.Void => MaintenanceAccess.CanVoid(account),
            _ => MaintenanceAccess.CanExecute(account, task)
        };
        if (!permitted) throw EquipmentTransactions.Denied();
    }

    private static void RequireState(MaintenanceTask task, MaintenanceExecutionAction action)
    {
        var allowed = task.VoidedAt == null && (action switch
        {
            MaintenanceExecutionAction.Start => task.Status == MaintenanceStatus.Scheduled,
            MaintenanceExecutionAction.Cancel => task.Status is MaintenanceStatus.Scheduled or MaintenanceStatus.InProgress,
            MaintenanceExecutionAction.Void => task.Status is MaintenanceStatus.Completed or MaintenanceStatus.Cancelled,
            _ => task.Status == MaintenanceStatus.InProgress
        });
        if (!allowed)
            throw new EquipmentProblem("Текущее состояние задания не допускает это действие. Обновите карточку.", status: 409);
    }

    private static void ValidateActorFields(AccountAccess account, MaintenanceExecutionAction action,
        MaintenanceExecutionInput input)
    {
        if ((!UsesActing(action) || account.Role == WorkRoles.Technician) &&
            (input.ActualAssigneeId != null || input.ActingReason != null || input.DifferenceReason != null))
            throw EquipmentTransactions.Denied();
    }

    private async Task<Acting> ReadActingAsync(EquipmentActor actor, MaintenanceTask task, Mutation data, CancellationToken ct)
    {
        if (task.AssigneeId is not { } assigned)
            throw new EquipmentProblem("Назначьте исполнителя перед началом ТО.", "ActualAssigneeId");
        var account = actor.Account;
        var actual = data.Actual ?? account.Id;
        var delegated = account.Id != assigned || actual != account.Id;
        if (delegated && (data.Actual == null || data.ActingReason == null))
            throw new EquipmentProblem("Укажите фактического исполнителя и причину делегирования.", "ActingReason");
        if (!delegated && (data.ActingReason != null || data.DifferenceReason != null))
            throw new EquipmentProblem("При самостоятельном выполнении причина делегирования не требуется.", "ActingReason");
        if (actual != assigned && data.DifferenceReason == null)
            throw new EquipmentProblem("Укажите причину отличия фактического исполнителя от назначенного.", "DifferenceReason");
        if (actual == assigned && data.DifferenceReason != null)
            throw new EquipmentProblem("Фактический исполнитель совпадает с назначенным.", "DifferenceReason");

        var people = await RepairWorkflowRules.EligiblePeople(db, task.SiteId)
            .Where(person => person.Id == assigned || person.Id == actual).Select(person => new { person.Id, person.FullName })
            .ToDictionaryAsync(person => person.Id, person => person.FullName, ct);
        if (!people.TryGetValue(assigned, out var assignedName))
            throw new EquipmentProblem("Назначенный сотрудник больше не может выполнять работы участка.", "ActualAssigneeId", 409);
        if (!people.TryGetValue(actual, out var actualName))
            throw new EquipmentProblem("Выберите действующего сотрудника участка.", "ActualAssigneeId");
        return new(assigned, assignedName, actual, actualName, data.ActingReason, data.DifferenceReason);
    }

    private async Task StartAsync(EquipmentActor actor, MaintenanceTask task, Acting acting, DateTime now, CancellationToken ct)
    {
        if (task.PlannedStartAt - now > TimeSpan.FromDays(1))
            throw new EquipmentProblem("ТО можно начать за 24 часа до плана. При необходимости согласуйте перенос.");
        var machine = await db.Equipment.AsNoTracking().SingleOrDefaultAsync(row => row.Id == task.EquipmentId &&
            row.Mode == EquipmentMode.Working && !row.IsArchived && row.SiteId == task.SiteId &&
            db.Sites.Any(site => site.Id == task.SiteId && site.IsActive), ct)
            ?? throw new EquipmentProblem("Для начала ТО требуется рабочий паспорт в исходном участке.", status: 409);
        await proof.EnsureAsync(machine, [], null, ct);
        if (MaintenanceChecklist.Parse(task.Checklist).Any(item => item.Outcome != null))
            throw new EquipmentProblem("Чек-лист запланированного задания содержит отметки.", status: 409);
        await SetStatusAsync(actor, task, MaintenanceStatus.InProgress, acting, acting.Reason, null, ct);
    }

    private async Task<DateTime> SetStatusAsync(EquipmentActor actor, MaintenanceTask task, MaintenanceStatus status, Acting? acting,
        string? reason, IReadOnlyList<PreparedUpload>? uploads, CancellationToken ct)
    {
        var before = new { status = task.Status.ToString(), started_at = task.StartedAt, finished_at = task.FinishedAt };
        task.Status = status;
        await db.SaveChangesAsync(ct);
        var changed = (status == MaintenanceStatus.InProgress ? task.StartedAt : task.FinishedAt)
            ?? throw new InvalidOperationException("Maintenance transition did not return the database timestamp.");
        var next = new Dictionary<string, object?>
        {
            ["status"] = task.Status.ToString(), ["started_at"] = task.StartedAt, ["finished_at"] = task.FinishedAt,
            ["assignee_id"] = task.AssigneeId
        };
        if (status == MaintenanceStatus.Completed)
        {
            next["completion_notes"] = task.CompletionNotes;
            next["file_ids"] = uploads?.Select(file => file.Id).ToArray();
        }
        acting?.CopyTo(next);
        var history = maintenance.Event(actor, task.Id, WorkEventKind.StatusChanged, previous: before,
            next: next, reason: reason, subjectUserId: acting?.ActualId);
        history.OccurredAt = changed;
        history.Details = acting?.Details();
        return changed;
    }

    private async Task CompleteAsync(EquipmentActor actor, MaintenanceTask task, Mutation data, Acting acting,
        IReadOnlyList<PreparedUpload> uploads, CancellationToken ct)
    {
        var checklist = MaintenanceChecklist.Parse(task.Checklist);
        var missing = checklist.Where(item => item.Outcome == null).Select(item => item.Position).ToArray();
        if (missing.Length != 0)
            throw new EquipmentProblem($"Нет отметок для пунктов: {string.Join(", ", missing)}.", "CompletionNotes");
        var issues = checklist.Where(item => item.Outcome == MaintenanceItemOutcome.Issue).ToArray();
        var eligible = await MaintenanceIssueRepairs.LockEligibleAsync(db, actor.Account, task,
            issues.Select(item => item.RepairRequestId).OfType<long>().Distinct().ToArray(), ct);
        var unresolved = issues.Where(item => item.RepairRequestId == null || !eligible.Contains(item.RepairRequestId.Value))
            .Select(item => item.Position).ToArray();
        if (unresolved.Length != 0)
            throw new EquipmentProblem($"Выберите доступные ремонтные заявки для пунктов: {string.Join(", ", unresolved)}.", "CompletionNotes");

        var unconfirmed = MaintenanceChecklist.SharedIssueGroups(issues).Where(group => group.Confirmation == null)
            .Select(group => string.Join(", ", group.Positions)).ToArray();
        if (unconfirmed.Length != 0)
            throw new EquipmentProblem(
                $"Подтвердите общую неисправность и её пояснение для групп пунктов: {string.Join("; ", unconfirmed)}.",
                "CompletionNotes");

        task.CompletionNotes = data.CompletionNotes;
        var finishedAt = await SetStatusAsync(actor, task, MaintenanceStatus.Completed, acting, acting.Reason, uploads, ct);
        await files.AttachAsync(actor, task.Id, null, uploads, finishedAt, ct);
    }

    private Task<DateTime> DatabaseNowAsync(CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private static bool UsesActing(MaintenanceExecutionAction action) =>
        action is MaintenanceExecutionAction.Start or MaintenanceExecutionAction.Mark or MaintenanceExecutionAction.Clear or
            MaintenanceExecutionAction.Link or MaintenanceExecutionAction.ConfirmShared or MaintenanceExecutionAction.Complete;

    private static string Operation(MaintenanceExecutionAction action) => "MaintenanceExecution." + action;

    private static MaintenanceExecutionReceipt? ReadReceipt(JsonElement? raw, long expected) =>
        raw is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("id", out var id) &&
        id.TryGetInt64(out var value) && value == expected && json.TryGetProperty("version", out var version) &&
        version.TryGetUInt32(out var xmin) ? new(value, xmin) : null;

    private sealed record Acting(long AssignedId, string AssignedName, long ActualId, string ActualName,
        string? Reason, string? Difference)
    {
        public JsonElement Details() => JsonSerializer.SerializeToElement(new
        {
            assigned_id = AssignedId, assigned_name = AssignedName, actual_id = ActualId, actual_name = ActualName,
            acting_reason = Reason, difference_reason = Difference
        });

        public void CopyTo(Dictionary<string, object?> fields)
        {
            fields["assignee_id"] = AssignedId;
            fields["assignee_name"] = AssignedName;
            fields["actual_actor_id"] = ActualId;
            fields["actual_actor_name"] = ActualName;
            fields["acting_reason"] = Reason;
            fields["difference_reason"] = Difference;
        }
    }
}
