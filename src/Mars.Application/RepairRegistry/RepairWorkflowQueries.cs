using System.Globalization;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

public sealed class RepairWorkflowQueries(MarsDbContext db, EquipmentProof proof, TimeProvider clock)
{
    private static readonly string[] HistoryKinds =
    [
        WorkEventKind.Created, RepairCommands.AttachmentHidden, RepairWorkflowCommands.Assignment,
        RepairWorkflowCommands.Deadline, RepairWorkflowCommands.Category, RepairWorkflowCommands.Priority,
        RepairWorkflowCommands.Description, WorkEventKind.StatusChanged, WorkEventKind.EpisodeStarted,
        WorkEventKind.EpisodeFinished, WorkEventKind.WaitingStarted, WorkEventKind.WaitingFinished,
        WorkEventKind.DeadlineSet, WorkEventKind.DeadlineClosed, WorkEventKind.ResultSubmitted,
        WorkEventKind.Acceptance, WorkEventKind.CommentHidden
    ];

    public async Task<RepairWorkflowState> StateAsync(AccountAccess actor, RepairRequest repair,
        FaultCategory? category, string tab, int episodePage, int waitPage, CancellationToken ct)
    {
        var log = RepairWorkflowRules.Events(db, repair.Id);
        var starts = log.Where(item => item.Kind == WorkEventKind.EpisodeStarted);
        var latest = await starts.MaxAsync(item => item.EpisodeOrdinal, ct);
        var actions = Enum.GetValues<RepairAction>().Where(action =>
            RepairWorkflowRules.CanApply(actor, repair, action, latest.HasValue)).ToArray();
        var now = clock.GetUtcNow().UtcDateTime;
        var blockers = actions.Contains(RepairAction.Start)
            ? await StartBlockersAsync(repair, category, now, ct) : [];
        RepairAction? primary = actions.Contains(RepairAction.Start) && blockers.Count == 0 ? RepairAction.Start :
            actions.Contains(RepairAction.Resume) ? RepairAction.Resume :
            actions.Contains(RepairAction.Wait) ? RepairAction.Wait : null;

        RepairWaitPeriod? open = null;
        if (repair.Status == RepairStatus.Waiting && latest is { } active)
        {
            var period = await log.Where(item => item.EpisodeOrdinal == active && item.Kind == WorkEventKind.WaitingStarted &&
                !log.Any(end => end.Kind == WorkEventKind.WaitingFinished && end.RelatedEventId == item.Id))
                .Select(item => new { item.Id, item.NewValues, item.OccurredAt }).SingleOrDefaultAsync(ct);
            if (period != null)
                open = WaitPeriod(period.Id, period.NewValues, period.OccurredAt, null, now);
        }

        var pages = 1;
        episodePage = Math.Max(1, episodePage);
        waitPage = Math.Max(1, waitPage);
        RepairEpisode? selected = null;
        if (tab == "episodes" && latest != null)
        {
            pages = Math.Max(1, await starts.CountAsync(ct));
            episodePage = Math.Clamp(episodePage, 1, pages);
            var episode = await starts.OrderByDescending(item => item.EpisodeOrdinal).Skip(episodePage - 1).Take(1)
                .Select(item => new { item.EpisodeOrdinal, item.OccurredAt, item.NewValues, item.Details,
                    item.SubjectUserId, item.ActorId, item.ActorName }).SingleAsync(ct);
            var items = log.Where(item => item.EpisodeOrdinal == episode.EpisodeOrdinal);
            var finish = await items.Where(item => item.Kind == WorkEventKind.EpisodeFinished)
                .Select(item => new { item.OccurredAt, item.NewValues }).SingleOrDefaultAsync(ct);
            var people = await items.Where(item => item.Kind == WorkEventKind.Participant)
                .OrderBy(item => item.OccurredAt).ThenBy(item => item.Id)
                .Select(item => new
                {
                    item.SubjectUserId, item.NewValues, Name = db.Users.Where(person => person.Id == item.SubjectUserId)
                        .Select(person => person.FullName).FirstOrDefault()
                }).ToArrayAsync(ct);
            var waits = items.Where(item => item.Kind == WorkEventKind.WaitingStarted);
            const int waitPageSize = 10;
            var waitPages = Math.Max(1, (int)Math.Ceiling(await waits.CountAsync(ct) / (double)waitPageSize));
            waitPage = Math.Min(waitPage, waitPages);
            var periods = await waits.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
                .Skip((waitPage - 1) * waitPageSize).Take(waitPageSize)
                .Select(item => new
                {
                    item.Id, item.NewValues, item.OccurredAt,
                    Closed = items.Where(end => end.Kind == WorkEventKind.WaitingFinished && end.RelatedEventId == item.Id)
                        .Select(end => (DateTime?)end.OccurredAt).FirstOrDefault()
                }).ToArrayAsync(ct);
            var assignments = await items.Where(item => item.Kind == RepairWorkflowCommands.Assignment)
                .OrderBy(item => item.OccurredAt).ThenBy(item => item.Id)
                .Select(item => new { item.SubjectUserId, item.NewValues }).ToListAsync(ct);
            assignments.Insert(0, new { SubjectUserId = Id(episode.NewValues, "assignee_id"), episode.NewValues });

            var participantNames = new Dictionary<long, string>();
            SaveName(Id(episode.NewValues, "assignee_id"), Text(episode.NewValues, "name"));
            SaveName(episode.SubjectUserId, Text(episode.Details, "actual_name"));
            SaveName(episode.ActorId, episode.ActorName);
            foreach (var assignment in assignments.Skip(1))
                SaveName(assignment.SubjectUserId, Text(assignment.NewValues, "name"));

            selected = new(episode.EpisodeOrdinal!.Value, episode.OccurredAt, finish?.OccurredAt,
                Text(finish?.NewValues, "outcome"),
                people.Select(person => Text(person.NewValues, "name") ??
                    (person.SubjectUserId is { } id ? participantNames.GetValueOrDefault(id) : null) ??
                    person.Name ?? "Сотрудник").ToArray(),
                periods.Select(period => WaitPeriod(period.Id, period.NewValues, period.OccurredAt, period.Closed, now)).ToArray(),
                waitPages)
            {
                Assignments = assignments.Select(item => Text(item.NewValues, "name")).OfType<string>().ToArray()
            };

            void SaveName(long? id, string? name)
            {
                if (id is { } knownId && name is { Length: > 0 })
                    participantNames.TryAdd(knownId, name);
            }
        }

        var confirmer = repair.CategoryConfirmedById == null ? null :
            await db.Users.Where(user => user.Id == repair.CategoryConfirmedById).Select(user => user.FullName).SingleOrDefaultAsync(ct);
        return new(actions, primary, blockers, latest, open, repair.CategoryNotes,
            category?.IsActive == false, selected, episodePage, pages, tab) { CategoryConfirmer = confirmer, CategoryCode = category?.Code, WaitPage = waitPage };
    }

    public async Task<(RepairHistory[] Rows, int Page, int Pages)> HistoryAsync(long id, int page, CancellationToken ct, long? anchor = null)
    {
        var log = RepairWorkflowRules.Events(db, id);
        if (anchor is { } boundary) log = log.Where(item => item.Id <= boundary);
        var shown = log.Where(item => HistoryKinds.Contains(item.Kind) &&
            (!(item.Kind == WorkEventKind.DeadlineSet || item.Kind == WorkEventKind.DeadlineClosed) ||
             !log.Any(change => EF.Property<string>(change, "DbTransaction") == EF.Property<string>(item, "DbTransaction") &&
                 (change.Kind == RepairWorkflowCommands.Deadline ||
                  item.Kind == WorkEventKind.DeadlineClosed && change.Kind == WorkEventKind.StatusChanged &&
                      change.NewValues != null && (EF.Functions.JsonContains(change.NewValues, "{\"status\":\"Cancelled\"}") ||
                          EF.Functions.JsonContains(change.NewValues, "{\"status\":\"Completed\"}"))))));
        var pages = Math.Max(1, (int)Math.Ceiling(await shown.CountAsync(ct) / 10d));
        page = Math.Clamp(page, 1, pages);
        var entries = await shown.OrderByDescending(item => item.OccurredAt).ThenByDescending(item => item.Id)
            .Skip((page - 1) * 10).Take(10)
            .Select(item => new
            {
                item.Kind, Actor = item.ActorName ?? db.Users.Where(person => person.Id == item.ActorId)
                    .Select(person => person.FullName).FirstOrDefault(),
                item.OccurredAt, item.Reason, item.NewValues, item.PreviousValues, item.Details, item.EpisodeOrdinal,
                Subject = db.Users.Where(person => person.Id == item.SubjectUserId).Select(person => person.FullName).FirstOrDefault(),
                PreviousDeadline = log.Where(end => end.Kind == WorkEventKind.DeadlineClosed &&
                        EF.Property<string>(end, "DbTransaction") == EF.Property<string>(item, "DbTransaction"))
                    .OrderByDescending(end => end.Id).Select(end => end.NewValues).FirstOrDefault()
            }).ToListAsync(ct);
        return (entries.Select(item => Describe(item.Kind, item.Actor, item.OccurredAt, item.Reason,
            item.NewValues, item.PreviousValues, item.Details, item.EpisodeOrdinal, item.Subject,
            item.PreviousDeadline)).ToArray(), page, pages);
    }

    internal Task<RepairOption[]> PeopleAsync(long site, CancellationToken ct) =>
        RepairWorkflowRules.EligiblePeople(db, site).OrderBy(person => person.FullName).ThenBy(person => person.Id)
            .Select(person => new RepairOption(person.Id, person.FullName)).ToArrayAsync(ct);

    internal async Task<(RepairOption[] Options, long? Other)> CategoryOptionsAsync(CancellationToken ct)
    {
        var options = await db.FaultCategories.AsNoTracking().Where(item => item.IsActive && item.Code != "UNDEFINED")
            .OrderBy(item => item.Name).ThenBy(item => item.Id).Select(item => new { item.Id, item.Name, item.Code }).ToArrayAsync(ct);
        return (options.Select(item => new RepairOption(item.Id, item.Name)).ToArray(),
            options.FirstOrDefault(item => item.Code == "OTHER")?.Id);
    }

    private async Task<IReadOnlyList<string>> StartBlockersAsync(RepairRequest repair, FaultCategory? category,
        DateTime now, CancellationToken ct)
    {
        var blockers = new List<string>();
        if (repair.AssigneeId is null || !await RepairWorkflowRules.EligiblePeople(db, repair.SiteId)
                .AnyAsync(person => person.Id == repair.AssigneeId, ct))
            blockers.Add("Назначьте действующего исполнителя.");
        if (repair.DeadlineAt is null || repair.DeadlineAt <= now)
            blockers.Add("Установите будущий срок.");
        if (repair.CategoryConfirmedById is null || category is not { IsActive: true } || category.Code == "UNDEFINED")
            blockers.Add("Подтвердите действующую категорию.");
        var machine = await db.Equipment.AsNoTracking().SingleOrDefaultAsync(row => row.Id == repair.EquipmentId &&
            row.SiteId == repair.SiteId && row.Mode == EquipmentMode.Working && !row.IsArchived, ct);
        if (machine == null) blockers.Add("Требуется рабочий паспорт в исходном участке.");
        else
        {
            try { await proof.EnsureAsync(machine, [], null, ct); }
            catch (EquipmentProblem) { blockers.Add("Подтвердите сведения рабочего паспорта."); }
        }
        return blockers;
    }

    private static RepairWaitPeriod WaitPeriod(long id, JsonElement? values, DateTime start, DateTime? end, DateTime now) =>
        new(id, Enum.TryParse<WaitingReason>(Text(values, "reason"), out var reason) && Enum.IsDefined(reason) ? reason : null,
            Text(values, "explanation"), start, end, (end ?? now) >= start ? (end ?? now) - start : TimeSpan.Zero);

    private static RepairHistory Describe(string kind, string? actor, DateTime occurred, string? reason,
        JsonElement? next, JsonElement? previous, JsonElement? details, int? episode, string? subject, JsonElement? closed)
    {
        var title = kind switch
        {
            WorkEventKind.Created => "Заявка создана",
            RepairCommands.AttachmentHidden => "Вложение скрыто",
            RepairWorkflowCommands.Assignment => Number(previous, "assignee_id") ? "Исполнитель переназначен" : "Назначен исполнитель",
            RepairWorkflowCommands.Deadline => Date(previous, "deadline_at") != null ? "Срок перенесён" : "Срок установлен",
            RepairWorkflowCommands.Category => "Категория подтверждена",
            RepairWorkflowCommands.Priority => "Приоритет изменён",
            RepairWorkflowCommands.Description => "Тема и описание уточнены",
            WorkEventKind.StatusChanged => Text(next, "status") == "Cancelled" ? "Заявка отменена" : "Статус изменён",
            WorkEventKind.EpisodeStarted => "Работа начата",
            WorkEventKind.EpisodeFinished => "Эпизод завершён",
            WorkEventKind.WaitingStarted => "Работа переведена в ожидание",
            WorkEventKind.WaitingFinished => "Ожидание завершено",
            WorkEventKind.DeadlineSet => "Зафиксирован срок",
            WorkEventKind.DeadlineClosed => "Ревизия срока закрыта",
            WorkEventKind.ResultSubmitted => "Результат передан на приёмку",
            WorkEventKind.Acceptance => Text(next, "decision") == "Accepted" ? "Ремонт принят" : "Заявка возвращена на доработку",
            WorkEventKind.CommentHidden => "Комментарий скрыт администратором",
            _ => "Событие заявки"
        };

        RepairHistoryChange Change(string label, string key) => new(label, Text(previous, key), Text(next, key));
        IReadOnlyList<RepairHistoryChange> changes = kind switch
        {
            RepairWorkflowCommands.Assignment => [new("Исполнитель", Text(previous, "name"), Text(next, "name") ?? subject)],
            RepairWorkflowCommands.Deadline => [new("Срок", Date(previous, "deadline_at"), Date(next, "deadline_at"))],
            RepairWorkflowCommands.Category => [new("Категория", CategoryName(previous), CategoryName(next)),
                Change("Подтвердил", "confirmed_by"), Change("Пояснение", "notes")],
            RepairWorkflowCommands.Priority => [new("Приоритет", PriorityName(previous), PriorityName(next))],
            RepairWorkflowCommands.Description => [Change("Тема", "subject"), Change("Описание", "description")],
            WorkEventKind.StatusChanged => [new("Статус", StatusName(previous), StatusName(next))],
            WorkEventKind.DeadlineSet or WorkEventKind.DeadlineClosed => [new("Срок", null, Date(next, "deadline_at"))],
            _ => []
        };
        var note = kind switch
        {
            WorkEventKind.WaitingStarted => RepairWorkflowText.Waiting(
                Enum.TryParse<WaitingReason>(Text(next, "reason"), out var waiting) ? waiting : null) +
                " · " + Text(next, "explanation"),
            WorkEventKind.WaitingFinished => Text(next, "explanation"),
            WorkEventKind.Acceptance => Text(next, "notes"),
            WorkEventKind.EpisodeFinished when Text(next, "outcome") == nameof(EpisodeOutcome.Cancelled) => "Эпизод отменён.",
            RepairWorkflowCommands.Deadline or WorkEventKind.StatusChanged
                when Value(closed, "was_overdue") is { ValueKind: JsonValueKind.True } => "Предыдущий срок был просрочен.",
            WorkEventKind.DeadlineClosed when Value(next, "was_overdue") is { ValueKind: JsonValueKind.True } => "Срок был просрочен.",
            _ => null
        };
        var actual = kind is WorkEventKind.EpisodeStarted or WorkEventKind.WaitingStarted or WorkEventKind.WaitingFinished or WorkEventKind.ResultSubmitted
            ? Text(details, "actual_name") ?? subject : null;
        return new(kind, actor, occurred, reason, kind == RepairCommands.AttachmentHidden ? Text(next, "name") : null)
        {
            Title = title, Episode = episode, Actual = actual, Changes = changes, Note = note,
            ActingReason = actual != null ? Text(details, "acting_reason") : null,
            DifferenceReason = actual != null ? Text(details, "difference_reason") : null
        };
    }

    private static string? CategoryName(JsonElement? json) => Text(json, "name") is { } name
        ? Text(json, "code") is { } code ? $"{name} ({code})" : name : null;
    private static string? PriorityName(JsonElement? json) =>
        Enum.TryParse<RepairPriority>(Text(json, "priority"), out var value) && Enum.IsDefined(value) ? RepairText.Priority(value) : null;
    private static string? StatusName(JsonElement? json) =>
        Enum.TryParse<RepairStatus>(Text(json, "status"), out var value) && Enum.IsDefined(value) ? EquipmentText.Repair(value) : null;
    private static string? Date(JsonElement? json, string key) =>
        DateTimeOffset.TryParse(Text(json, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
            ? EquipmentText.Moment(time.UtcDateTime) : null;
    private static long? Id(JsonElement? json, string key) =>
        Value(json, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var id) ? id : null;
    private static bool Number(JsonElement? json, string key) => Id(json, key).HasValue;
    private static string? Text(JsonElement? json, string key) =>
        Value(json, key) is { ValueKind: JsonValueKind.String } text ? text.GetString() : null;
    private static JsonElement? Value(JsonElement? json, string key) =>
        json is { ValueKind: JsonValueKind.Object } obj && obj.TryGetProperty(key, out var value) ? value : null;
}
