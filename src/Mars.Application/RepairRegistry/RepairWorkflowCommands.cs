using System.Globalization;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.RepairRegistry;

public sealed class RepairWorkflowCommands(MarsDbContext db, EquipmentTransactions transactions, RepairCommands repairs,
    AccountTransactions accounts, EquipmentProof proof, RequestCorrelation correlation)
{
    internal const string Assignment = "AssignmentChanged";
    internal const string Deadline = "DeadlineChanged";
    internal const string Category = "CategoryChanged";
    internal const string Priority = "PriorityChanged";
    internal const string Description = "DescriptionChanged";

    public async Task<RepairWorkflowReceipt> ExecuteAsync(EquipmentActor actor, long id, RepairAction action,
        RepairWorkflowInput input, bool valid, CancellationToken ct)
    {
        try
        {
            return await transactions.RunAsync(actor, async fresh =>
            {
                var visible = await ReadPermissionAsync(fresh, id, action, ct);
                if (!valid) throw new EquipmentProblem("Проверьте значения полей формы.", status: 400);
                if (input.Version is null) throw EquipmentTransactions.Conflict();

                var operation = Operation(action);
                var previous = await transactions.LockCommandAsync(fresh, operation, input.CommandId, ct);
                if (previous is not null)
                {
                    var current = await repairs.LockRepairAsync(fresh.Account, id, ct);
                    if (!RepairWorkflowRules.CanReplay(fresh.Account, current, action))
                        throw EquipmentTransactions.Denied();
                    var receipt = ReadReceipt(previous.NewValues, id) ?? throw RepairAccess.Missing();
                    var replay = Normalize(input);
                    EquipmentTransactions.VerifyCommandPayload(previous, Hash(id, action, input.Version.Value, replay));
                    return receipt with { Replay = true };
                }

                Equipment? equipment = null;
                if (action == RepairAction.Start)
                {
                    try { equipment = await transactions.LockEquipmentAsync(fresh, visible.EquipmentId, null, ct); }
                    catch (EquipmentProblem problem) when (problem.Status == 404)
                    { throw new EquipmentProblem("Для начала работ нужен доступный рабочий паспорт исходного участка."); }
                }

                var repair = await repairs.LockRepairAsync(fresh.Account, id, ct, hide: true);
                if (!RepairWorkflowRules.CanReplay(fresh.Account, repair, action))
                    throw EquipmentTransactions.Denied();
                if (repair.Version != input.Version) throw EquipmentTransactions.Conflict();
                var episode = await RepairWorkflowRules.Events(db, id).Where(item => item.Kind == WorkEventKind.EpisodeStarted)
                    .MaxAsync(item => item.EpisodeOrdinal, ct);
                if (!RepairWorkflowRules.CanApply(fresh.Account, repair, action, episode != null))
                    throw EquipmentTransactions.Denied();

                var payload = Normalize(input);
                var hash = Hash(id, action, input.Version.Value, payload);
                db.RepairRequests.Attach(repair);
                var now = await db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
                var changed = await ApplyAsync(fresh, repair, action, payload, now, episode, equipment, ct);
                if (changed)
                    accounts.Audit(operation, "Succeeded", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                        "RepairRequest", id);

                transactions.AddCommand(fresh, operation, input.CommandId, hash,
                    new { id, changed, status = repair.Status.ToString() });
                return new RepairWorkflowReceipt(id, changed);
            }, ct, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation })
        {
            throw new EquipmentProblem($"Данные изменились или переход недоступен. Код обращения {correlation.Id:N}.", status: 409);
        }
    }

    public Task<RepairWorkflowReceipt?> FindResultAsync(EquipmentActor actor, long id, RepairAction action, Guid key,
        CancellationToken ct) => transactions.RunAsync(actor, async fresh =>
        {
            await ReadPermissionAsync(fresh, id, action, ct);
            if (key == Guid.Empty) return null;

            var receipt = await transactions.LockCommandAsync(fresh, Operation(action), key, ct);
            var repair = await repairs.LockRepairAsync(fresh.Account, id, ct);
            if (!RepairWorkflowRules.CanReplay(fresh.Account, repair, action)) throw EquipmentTransactions.Denied();
            return ReadReceipt(receipt?.NewValues, id);
        }, ct, write: false);

    private async Task<RepairRequest> ReadPermissionAsync(EquipmentActor actor, long id, RepairAction action,
        CancellationToken ct)
    {
        var repair = await db.VisibleRepairs(actor.Account).SingleOrDefaultAsync(row => row.Id == id, ct)
            ?? throw RepairAccess.Missing();
        if (!RepairWorkflowRules.CanReplay(actor.Account, repair, action)) throw EquipmentTransactions.Denied();
        return repair;
    }

    public Task<bool> AuditDeniedAsync(EquipmentActor actor, long id, RepairAction action, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            if (!await db.VisibleRepairs(fresh.Account).AnyAsync(row => row.Id == id, ct)) return false;
            accounts.Audit(Operation(action), "Denied", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                "RepairRequest", id);
            return true;
        }, ct, write: false);
    private async Task<bool> ApplyAsync(EquipmentActor actor, RepairRequest repair, RepairAction action,
        Change data, DateTime now, int? episode, Equipment? equipment, CancellationToken ct)
    {
        var activeEpisode = repair.Status is RepairStatus.InProgress or RepairStatus.Waiting ? episode : null;
        switch (action)
        {
            case RepairAction.Assign:
            case RepairAction.Deadline:
                return await PlanAsync(actor, repair, action, data, now, activeEpisode, ct);
            case RepairAction.Priority:
                if (data.Priority == repair.Priority) return false;
                Add(actor, repair, Priority, now, new { priority = repair.Priority.ToString() },
                    new { priority = data.Priority!.Value.ToString() }, data.Reason, activeEpisode);
                repair.Priority = data.Priority.Value;
                return true;
            case RepairAction.Description:
                if (data.Subject == repair.Subject && data.Description == repair.Description) return false;
                Add(actor, repair, Description, now, new { subject = repair.Subject, description = repair.Description },
                    new { subject = data.Subject, description = data.Description });
                repair.Subject = data.Subject!;
                repair.Description = data.Description!;
                return true;
            case RepairAction.Category:
                return await SetCategoryAsync(actor, repair, data, now, activeEpisode, ct);
            default:
                await TransitionAsync(actor, repair, action, data, now, episode, equipment, ct);
                return true;
        }
    }

    private async Task<bool> PlanAsync(EquipmentActor actor, RepairRequest repair, RepairAction action, Change data,
        DateTime now, int? episode, CancellationToken ct)
    {
        if (action == RepairAction.Assign && data.Assignee == null && data.Deadline == null)
            throw new EquipmentProblem("Выберите исполнителя или укажите срок.", "AssigneeId");
        var assignmentChanged = data.Assignee != null && data.Assignee != repair.AssigneeId;
        var deadlineChanged = data.Deadline != null && data.Deadline != repair.DeadlineAt;
        if (assignmentChanged)
        {
            var assignmentReason = NeedReason(data.AssignmentReason, "AssignmentReason", repair.AssigneeId != null);
            var assignee = (await RequirePeopleAsync(repair.SiteId, [data.Assignee!.Value], "AssigneeId", ct)).Single();
            var oldName = await NameAsync(repair.AssigneeId, ct);
            Add(actor, repair, Assignment, now, new { assignee_id = repair.AssigneeId, name = oldName },
                new { assignee_id = assignee.Id, name = assignee.Name }, assignmentReason, episode, subject: assignee.Id);
            repair.AssigneeId = assignee.Id;
        }
        if (deadlineChanged)
        {
            if (data.Deadline <= now || data.Deadline <= repair.CreatedAt)
                throw new EquipmentProblem("Новый срок должен быть позже текущего времени и даты создания.", "Deadline");
            var deadlineReason = NeedReason(data.DeadlineReason, "DeadlineReason", repair.DeadlineAt != null, 10, 1000);
            Add(actor, repair, Deadline, now, new { deadline_at = repair.DeadlineAt, revision = repair.DeadlineRevision },
                new { deadline_at = data.Deadline, revision = repair.DeadlineRevision + 1 }, deadlineReason, episode);
            repair.DeadlineAt = data.Deadline;
        }
        return assignmentChanged || deadlineChanged;
    }

    private async Task<bool> SetCategoryAsync(EquipmentActor actor, RepairRequest repair, Change data, DateTime now,
        int? episode, CancellationToken ct)
    {
        var selected = await ActiveCategoryAsync(data.CategoryId!.Value, ct);
        var notes = selected.Code == "OTHER" ? NeedReason(data.CategoryNotes, "CategoryNotes", true) : null;
        if (selected.Code != "OTHER" && data.CategoryNotes != null)
            throw new EquipmentProblem("Пояснение предусмотрено для категории «Другое».", "CategoryNotes");
        if (selected.Id == repair.FaultCategoryId && repair.CategoryConfirmedById == actor.Account.Id && notes == repair.CategoryNotes)
            return false;

        var reason = NeedReason(data.Reason, "Reason", repair.Status is RepairStatus.InProgress or RepairStatus.Waiting);
        var old = await db.FaultCategories.AsNoTracking().SingleOrDefaultAsync(item => item.Id == repair.FaultCategoryId, ct);
        var oldName = await NameAsync(repair.CategoryConfirmedById, ct);
        Add(actor, repair, Category, now,
            new { fault_category_id = repair.FaultCategoryId, code = old?.Code, name = old?.Name,
                confirmed_by_id = repair.CategoryConfirmedById, confirmed_by = oldName, notes = repair.CategoryNotes },
            new { fault_category_id = selected.Id, code = selected.Code, name = selected.Name,
                confirmed_by_id = actor.Account.Id, confirmed_by = actor.Account.FullName, notes },
            reason, episode);
        repair.FaultCategoryId = selected.Id;
        repair.CategoryConfirmedById = actor.Account.Id;
        repair.CategoryNotes = notes;
        return true;
    }

    private async Task TransitionAsync(EquipmentActor actor, RepairRequest repair, RepairAction action, Change data,
        DateTime now, int? episode, Equipment? equipment, CancellationToken ct)
    {
        var changingWork = action != RepairAction.Cancel;
        Acting? acting = null;
        if (changingWork)
            acting = await ResolveActingAsync(actor.Account, repair, data.Actual, data.ActingReason, data.DifferenceReason, ct);
        var next = action switch
        {
            RepairAction.Start or RepairAction.Resume => RepairStatus.InProgress,
            RepairAction.Wait => RepairStatus.Waiting,
            RepairAction.Cancel => RepairStatus.Cancelled,
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        var before = repair.Status;
        var current = RepairWorkflowRules.Events(db, repair.Id).Where(item => item.EpisodeOrdinal == episode);
        if (action == RepairAction.Start)
        {
            if (repair.DeadlineAt is null || repair.DeadlineAt <= now)
                throw new EquipmentProblem("Перед началом работ установите будущий срок.");
            if (repair.FaultCategoryId is not { } category || repair.CategoryConfirmedById is null)
                throw new EquipmentProblem("Перед началом работ подтвердите категорию неисправности.");
            await ActiveCategoryAsync(category, ct);
            if (equipment is null || equipment.Id != repair.EquipmentId || equipment.SiteId != repair.SiteId ||
                equipment.Mode != EquipmentMode.Working || equipment.IsArchived)
                throw new EquipmentProblem("Для начала работ нужен рабочий паспорт исходного участка.");
            try { await proof.EnsureAsync(equipment, [], null, ct); }
            catch (EquipmentProblem) { throw new EquipmentProblem("Перед началом работ подтвердите рабочий паспорт оборудования."); }
            if (episode != null && !await current.AnyAsync(item => item.Kind == WorkEventKind.EpisodeFinished, ct))
                throw new EquipmentProblem("Предыдущий эпизод ещё открыт.", status: 409);
            episode = checked((episode ?? 0) + 1);
            Add(actor, repair, WorkEventKind.EpisodeStarted, now,
                next: new { assignee_id = repair.AssigneeId, name = acting!.Assigned.Name },
                episode: episode, subject: acting!.Actual.Id, details: acting.Details);
        }
        else if (before is RepairStatus.InProgress or RepairStatus.Waiting)
        {
            if (episode is null || await current.AnyAsync(item => item.Kind == WorkEventKind.EpisodeFinished, ct))
                throw new EquipmentProblem("Активный эпизод недоступен. Обновите карточку.", status: 409);
            var ends = current.Where(item => item.Kind == WorkEventKind.WaitingFinished);
            var open = await current.Where(item => item.Kind == WorkEventKind.WaitingStarted &&
                !ends.Any(end => end.RelatedEventId == item.Id)).Select(item => item.Id).SingleOrDefaultAsync(ct);
            if ((before == RepairStatus.Waiting) != (open != 0))
                throw new EquipmentProblem("Состояние ожидания изменилось. Обновите карточку.", status: 409);

            if (action == RepairAction.Wait)
                Add(actor, repair, WorkEventKind.WaitingStarted, now,
                    next: new { reason = data.WaitingReason!.Value.ToString(), explanation = data.Explanation },
                    episode: episode, subject: acting!.Actual.Id, details: acting.Details);
            if (open != 0)
            {
                Add(actor, repair, WorkEventKind.WaitingFinished, now,
                    next: new { explanation = action == RepairAction.Resume ? data.Explanation : data.Reason },
                    reason: action == RepairAction.Cancel ? data.Reason : null,
                    episode: episode, subject: acting?.Actual.Id, related: open, details: acting?.Details);
                await db.SaveChangesAsync(ct);
            }
            if (action == RepairAction.Cancel)
                Add(actor, repair, WorkEventKind.EpisodeFinished, now,
                    next: new { outcome = nameof(EpisodeOutcome.Cancelled) }, reason: data.Reason, episode: episode);
            if (acting != null)
                await AddParticipantsAsync(actor, repair, episode.Value, acting, now, ct);
        }

        if (before == RepairStatus.Completed && action == RepairAction.Cancel)
            await RepairResultCommands.SubmittedAsync(current, requireAccepted: false, ct);

        await db.SaveChangesAsync(ct);
        Add(actor, repair, WorkEventKind.StatusChanged, now, new { status = before.ToString() },
            new { status = next.ToString() }, action == RepairAction.Cancel ? data.Reason : null,
            before == RepairStatus.New && action == RepairAction.Cancel ? null : episode, acting?.Actual.Id, details: acting?.Details);
        repair.Status = next;
    }

    internal async Task<Acting> ResolveActingAsync(AccountAccess account, RepairRequest repair, long? requestedActual,
        string? requestedReason, string? requestedDifference, CancellationToken ct)
    {
        if (repair.AssigneeId is not { } assigned)
            throw new EquipmentProblem("Сначала назначьте исполнителя.");
        var coordinator = RepairWorkflowRules.IsCoordinator(account);
        if (!coordinator && (assigned != account.Id || requestedActual != null && requestedActual != account.Id ||
            requestedReason != null || requestedDifference != null))
            throw EquipmentTransactions.Denied();

        var actual = requestedActual ?? (assigned == account.Id ? account.Id : (long?)null);
        if (actual is null)
            throw new EquipmentProblem("Укажите фактического исполнителя.", "ActualAssigneeId");
        var delegated = coordinator && (assigned != account.Id || actual != account.Id);
        var actingReason = NeedReason(requestedReason, "ActingReason", delegated);
        var difference = NeedReason(requestedDifference, "DifferenceReason", delegated && actual != assigned);
        if (!delegated && (actingReason != null || difference != null) || actual == assigned && difference != null)
            throw new EquipmentProblem("Пояснения делегирования должны соответствовать выбранному исполнителю.", "DifferenceReason");
        var people = await RequirePeopleAsync(repair.SiteId, [assigned, actual.Value], "ActualAssigneeId", ct);
        return new(people.Single(person => person.Id == assigned), people.Single(person => person.Id == actual),
            delegated, actingReason, difference);
    }

    internal async Task AddParticipantsAsync(EquipmentActor actor, RepairRequest repair, int episode, Acting people,
        DateTime now, CancellationToken ct)
    {
        var events = RepairWorkflowRules.Events(db, repair.Id).Where(item => item.EpisodeOrdinal == episode);
        if (await events.AnyAsync(item => item.Kind == WorkEventKind.EpisodeFinished, ct))
            throw new EquipmentProblem("Состав участников завершённого эпизода зафиксирован.", status: 409);
        var existing = (await events.Where(item => item.Kind == WorkEventKind.Participant)
            .Select(item => item.SubjectUserId).ToListAsync(ct)).ToHashSet();
        void Append(RepairOption person, ParticipantBasis basis)
        {
            if (existing.Add(person.Id))
                Add(actor, repair, WorkEventKind.Participant, now, next: new { basis = basis.ToString(), name = person.Name },
                    episode: episode, subject: person.Id);
        }
        Append(people.Assigned, ParticipantBasis.Assigned);
        Append(people.Actual, ParticipantBasis.ActualAssignee);
        if (people.Delegated)
            Append(new(actor.Account.Id, actor.Account.FullName), ParticipantBasis.ActingCoordinator);
    }

    private async Task<RepairOption[]> RequirePeopleAsync(long site, long[] ids, string field, CancellationToken ct)
    {
        var distinct = ids.Distinct().Order().ToArray();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM mars.users WHERE id = ANY({distinct}) ORDER BY id FOR SHARE", ct);
        var persons = await RepairWorkflowRules.EligiblePeople(db, site).Where(item => distinct.Contains(item.Id))
            .Select(item => new RepairOption(item.Id, item.FullName)).ToArrayAsync(ct);
        if (persons.Length != distinct.Length)
            throw new EquipmentProblem("Выберите действующего сотрудника с ремонтной ролью и доступом к участку.", field);
        return persons;
    }

    private async Task<FaultCategory> ActiveCategoryAsync(long id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.fault_categories WHERE id = {id} FOR SHARE", ct);
        return await db.FaultCategories.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id && row.IsActive &&
            row.Code != "UNDEFINED", ct) ?? throw new EquipmentProblem("Выберите действующую определённую категорию.", "CategoryId");
    }

    private Task<string?> NameAsync(long? id, CancellationToken ct) => db.Users.Where(row => row.Id == id)
        .Select(row => (string?)row.FullName).SingleOrDefaultAsync(ct);

    internal WorkEvent Add(EquipmentActor actor, RepairRequest repair, string kind, DateTime now,
        object? previous = null, object? next = null, string? reason = null, int? episode = null,
        long? subject = null, long? related = null, object? details = null) =>
        db.WorkEvents.Add(new WorkEvent
        {
            Kind = kind, RepairRequestId = repair.Id, EpisodeOrdinal = episode, SubjectUserId = subject, RelatedEventId = related,
            ActorId = actor.Account.Id, ActorName = actor.Account.FullName, CorrelationId = correlation.Id,
            OccurredAt = now, PreviousValues = Json(previous), NewValues = Json(next), Details = Json(details), Reason = reason
        }).Entity;

    private static string Operation(RepairAction action) => "RepairWorkflow." + action;

    private static byte[] Hash(long id, RepairAction action, uint version, Change data) =>
        EquipmentTransactions.Hash(new { format = 1, id, operation = Operation(action), version, data });

    private static RepairWorkflowReceipt? ReadReceipt(JsonElement? values, long expected)
    {
        if (values is not { ValueKind: JsonValueKind.Object } json ||
            !json.TryGetProperty("id", out var key) || !key.TryGetInt64(out var id) || id != expected ||
            !json.TryGetProperty("changed", out var changed) || changed.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            return null;
        return new(id, changed.GetBoolean());
    }

    private static JsonElement? Json(object? data) => data is null ? null : JsonSerializer.SerializeToElement(data);

    private static string? NeedReason(string? value, string field, bool required, int min = 1, int max = 2000) =>
        EquipmentProof.Text(value?.ReplaceLineEndings("\n"), min, max, field, required);

    private static DateTime? ParseDeadline(string? value, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value) && !required) return null;
        if (!DateTime.TryParseExact(value?.Trim(), ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss",
            "yyyy-MM-dd'T'HH:mm:ss.FFFFFF"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            EquipmentText.Moscow.IsInvalidTime(local) || EquipmentText.Moscow.IsAmbiguousTime(local))
            throw new EquipmentProblem("Укажите корректную дату и время по Москве.", "Deadline");
        var utc = TimeZoneInfo.ConvertTimeToUtc(local, EquipmentText.Moscow);
        if (TimeZoneInfo.ConvertTimeFromUtc(utc, EquipmentText.Moscow) != local)
            throw new EquipmentProblem("Дата находится вне допустимого диапазона.", "Deadline");
        return utc;
    }

    private static Change Normalize(RepairWorkflowInput input) => input switch
    {
        RepairAssignmentInput data => new(Assignee: data.AssigneeId, Deadline: ParseDeadline(data.Deadline),
            AssignmentReason: NeedReason(data.AssignmentReason, "AssignmentReason", false),
            DeadlineReason: NeedReason(data.DeadlineReason, "DeadlineReason", false, max: 1000)),
        RepairDeadlineInput data => new(Deadline: ParseDeadline(data.Deadline, true),
            DeadlineReason: NeedReason(data.DeadlineReason, "DeadlineReason", false, max: 1000)),
        RepairDescriptionInput data => new(Subject: EquipmentProof.Text(data.Subject, 5, 150, "Subject", true),
            Description: EquipmentProof.Text(data.Description?.ReplaceLineEndings("\n"), 20, 5000, "Description", true)),
        RepairPriorityInput data when data.Priority is { } priority && Enum.IsDefined(priority) =>
            new(Priority: priority, Reason: NeedReason(data.Reason, "Reason", false)),
        RepairPriorityInput => throw new EquipmentProblem("Выберите приоритет.", "Priority"),
        RepairCategoryInput data when data.CategoryId > 0 => new(CategoryId: data.CategoryId,
            CategoryNotes: NeedReason(data.CategoryNotes, "CategoryNotes", false), Reason: NeedReason(data.Reason, "Reason", false)),
        RepairCategoryInput => throw new EquipmentProblem("Выберите категорию неисправности.", "CategoryId"),
        RepairStartInput data => NormalizeActing(data),
        RepairCancelInput data => new(Reason: NeedReason(data.Reason, "Reason", true)),
        _ => throw new ArgumentOutOfRangeException(nameof(input))
    };

    private static Change NormalizeActing(RepairStartInput input)
    {
        var common = new Change(Actual: input.ActualAssigneeId,
            ActingReason: NeedReason(input.ActingReason, "ActingReason", false),
            DifferenceReason: NeedReason(input.DifferenceReason, "DifferenceReason", false));
        return input switch
        {
            RepairWaitInput data when data.WaitingReason is { } reason && Enum.IsDefined(reason) =>
                common with { WaitingReason = reason, Explanation = NeedReason(data.Explanation, "Explanation", true) },
            RepairWaitInput => throw new EquipmentProblem("Выберите причину ожидания.", "WaitingReason"),
            RepairResumeInput data => common with { Explanation = NeedReason(data.Explanation, "Explanation", true) },
            _ => common
        };
    }

    private sealed record Change(long? Assignee = null, DateTime? Deadline = null, string? AssignmentReason = null,
        string? DeadlineReason = null, RepairPriority? Priority = null, string? Reason = null,
        string? Subject = null, string? Description = null, long? CategoryId = null, string? CategoryNotes = null,
        WaitingReason? WaitingReason = null, string? Explanation = null, long? Actual = null,
        string? ActingReason = null, string? DifferenceReason = null);

    internal sealed record Acting(RepairOption Assigned, RepairOption Actual, bool Delegated, string? Reason, string? Difference)
    {
        public object Details => new
        {
            assigned_id = Assigned.Id, assigned_name = Assigned.Name, actual_id = Actual.Id, actual_name = Actual.Name,
            delegated = Delegated, acting_reason = Reason, difference_reason = Difference
        };
    }
}

public sealed record RepairWorkflowReceipt(long Id, bool Changed, bool Replay = false);
