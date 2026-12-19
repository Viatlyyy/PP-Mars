using System.Globalization;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed record MaintenanceAttachmentView(Guid Id, string OriginalName, string MediaType,
    long SizeBytes, DateTime UploadedAt);
public sealed record MaintenanceCommentView(long Id, DateTime OccurredAt, long? ActorId, string? ActorName,
    string? Text, long? RelatedEventId, bool Hidden, IReadOnlyList<MaintenanceAttachmentView> Files);
public sealed record MaintenanceHistoryChange(string Label, string? Previous, string? Current);
public sealed record MaintenanceHistoryView(long Id, string Kind, DateTime OccurredAt, string? ActorName,
    string? Reason, IReadOnlyList<MaintenanceHistoryChange> Changes);
public sealed record MaintenanceDiscussionView(IReadOnlyList<MaintenanceCommentView> Comments,
    IReadOnlyList<MaintenanceAttachmentView> Files, IReadOnlyList<MaintenanceHistoryView> History,
    long? OlderComment, long? NewerComment, int HistoryPage, int HistoryPages, int FilePage, int FilePages);

public sealed class MaintenanceDiscussion(MarsDbContext db)
{
    private const int CommentPageSize = 25;
    private const int HistoryPageSize = 10;
    private const int FilePageSize = 25;

    public async Task<MaintenanceDiscussionView> ReadAsync(long taskId, AccountAccess account, long? beforeComment,
        long? afterComment, int historyPage, CancellationToken ct, int filePage = 1)
    {
        if (!await db.VisibleMaintenance(account, includeVoided: true).AnyAsync(task => task.Id == taskId, ct))
            throw EquipmentTransactions.Missing();

        var comments = MaintenanceFiles.Comments(db, taskId);
        var hidden = MaintenanceFiles.HiddenComments(db, taskId);
        var range = comments;
        if ((beforeComment ?? afterComment) is { } cursor)
        {
            var anchor = await comments.Where(entry => entry.Id == cursor)
                .Select(entry => new { entry.Id, entry.OccurredAt }).SingleOrDefaultAsync(ct)
                ?? throw EquipmentTransactions.Missing();
            range = beforeComment is not null
                ? range.Where(row => row.OccurredAt < anchor.OccurredAt || row.OccurredAt == anchor.OccurredAt && row.Id < anchor.Id)
                : range.Where(row => row.OccurredAt > anchor.OccurredAt || row.OccurredAt == anchor.OccurredAt && row.Id > anchor.Id);
        }
        var ordered = afterComment is not null
            ? range.OrderBy(row => row.OccurredAt).ThenBy(row => row.Id)
            : range.OrderByDescending(row => row.OccurredAt).ThenByDescending(row => row.Id);
        var notes = await ordered.Take(CommentPageSize).Select(row => new
        {
            row.Id, row.OccurredAt, row.ActorId, row.ActorName, row.RelatedEventId,
            Hidden = hidden.Any(entry => entry.RelatedEventId == row.Id),
            Data = hidden.Any(entry => entry.RelatedEventId == row.Id) ? null : row.NewValues
        }).ToArrayAsync(ct);
        if (afterComment is not null)
            Array.Reverse(notes);

        var older = notes.LastOrDefault();
        var newer = notes.FirstOrDefault();
        var hasOlder = older is not null && await comments.AnyAsync(row => row.OccurredAt < older.OccurredAt ||
            row.OccurredAt == older.OccurredAt && row.Id < older.Id, ct);
        var hasNewer = newer is not null && await comments.AnyAsync(row => row.OccurredAt > newer.OccurredAt ||
            row.OccurredAt == newer.OccurredAt && row.Id > newer.Id, ct);
        var noteIds = notes.Where(note => !note.Hidden).Select(note => note.Id).ToArray();
        var ready = db.Attachments.AsNoTracking().Where(file => file.State == FileState.Ready);
        var noteFiles = noteIds.Length == 0 ? [] : await ready.Where(file => file.WorkEventId != null &&
                noteIds.Contains(file.WorkEventId.Value) && !hidden.Any(entry => entry.RelatedEventId == file.WorkEventId))
            .OrderBy(file => file.UploadedAt).ThenBy(file => file.Id)
            .Select(file => new
            {
                Parent = file.WorkEventId!.Value,
                File = new MaintenanceAttachmentView(file.Id, file.OriginalName, file.MediaType, file.SizeBytes, file.UploadedAt)
            }).ToArrayAsync(ct);
        var byComment = noteFiles.ToLookup(row => row.Parent, row => row.File);

        var directFiles = ready.Where(file => file.MaintenanceTaskId == taskId);
        var filePages = Math.Max(1, (int)Math.Ceiling(await directFiles.CountAsync(ct) / (double)FilePageSize));
        filePage = Math.Clamp(filePage, 1, filePages);
        var files = await directFiles.OrderByDescending(file => file.UploadedAt).ThenByDescending(file => file.Id)
            .Skip((filePage - 1) * FilePageSize).Take(FilePageSize)
            .Select(file => new MaintenanceAttachmentView(file.Id, file.OriginalName, file.MediaType, file.SizeBytes, file.UploadedAt))
            .ToArrayAsync(ct);

        var entries = db.WorkEvents.AsNoTracking().Where(row => row.MaintenanceTaskId == taskId &&
            row.Kind != WorkEventKind.Comment && row.Kind != WorkEventKind.NotificationRequested &&
            row.Kind != WorkEventKind.NotificationDispatched && row.Kind != WorkEventKind.NotificationQuarantined);
        var historyPages = Math.Max(1, (int)Math.Ceiling(await entries.CountAsync(ct) / (double)HistoryPageSize));
        historyPage = Math.Clamp(historyPage, 1, historyPages);
        var history = await entries.OrderByDescending(row => row.OccurredAt).ThenByDescending(row => row.Id)
            .Skip((historyPage - 1) * HistoryPageSize).Take(HistoryPageSize)
            .Select(row => new { row.Id, row.Kind, row.OccurredAt, row.ActorName, row.Reason, row.PreviousValues, row.NewValues })
            .ToArrayAsync(ct);
        var repairIds = history.SelectMany(row => new[] { RepairId(row.PreviousValues), RepairId(row.NewValues) })
            .OfType<long>().Distinct().ToArray();
        var repairs = repairIds.Length == 0 ? new Dictionary<long, string>() :
            await db.VisibleRepairs(account).Where(repair => repairIds.Contains(repair.Id))
                .ToDictionaryAsync(repair => repair.Id, repair => repair.Number, ct);

        return new(notes.Select(note => new MaintenanceCommentView(note.Id, note.OccurredAt,
                note.Hidden ? null : note.ActorId, note.Hidden ? null : note.ActorName, Text(note.Data, "body"),
                note.Hidden ? null : note.RelatedEventId, note.Hidden, byComment[note.Id].ToArray())).ToArray(),
            files, history.Select(row => new MaintenanceHistoryView(row.Id, row.Kind, row.OccurredAt, row.ActorName,
                row.Reason, Changes(row.PreviousValues, row.NewValues, repairs))).ToArray(),
            hasOlder ? older!.Id : null, hasNewer ? newer!.Id : null,
            historyPage, historyPages, filePage, filePages);
    }

    private static IReadOnlyList<MaintenanceHistoryChange> Changes(JsonElement? previous, JsonElement? current,
        IReadOnlyDictionary<long, string> repairs)
    {
        return Fields.Select(field => new MaintenanceHistoryChange(field.Label,
                Format(previous, field.Key, repairs), Format(current, field.Key, repairs)))
            .Where(item => item.Previous is not null || item.Current is not null).ToArray();
    }

    private static readonly (string Key, string Label)[] Fields =
    [
        ("title", "Название"), ("status", "Статус"), ("planned_start_at", "Плановое начало"),
        ("planned_minutes", "Длительность, мин"), ("planned_end_at", "Плановое окончание"),
        ("started_at", "Фактическое начало"), ("finished_at", "Фактическое окончание"),
        ("assignee_name", "Назначенный исполнитель"), ("actual_actor_name", "Фактический исполнитель"),
        ("acting_reason", "Причина выполнения"), ("notes", "Примечание"), ("completion_notes", "Итог работ"),
        ("position", "Пункт"), ("description", "Работа"), ("outcome", "Отметка"),
        ("explanation", "Пояснение"), ("marked_at", "Время отметки"), ("marked_by_name", "Автор отметки"),
        ("repair_request_id", "Ремонтная заявка"), ("file_count", "Файлов добавлено"),
        ("voided_at", "Время отметки об ошибке"), ("checklist", "Чек-лист"), ("template_id", "Шаблон №")
    ];

    private static string? Format(JsonElement? data, string key, IReadOnlyDictionary<long, string> repairs)
    {
        if (data is not { ValueKind: JsonValueKind.Object } json || !json.TryGetProperty(key, out var value))
            return null;
        if (key == "repair_request_id")
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id)
                ? repairs.GetValueOrDefault(id, "Связанная заявка") : null;
        if (key == "checklist" && value.ValueKind == JsonValueKind.Array)
            return string.Join(" · ", value.EnumerateArray().Take(30)
                .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : Text(item, "description")));
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetRawText();
        if (value.ValueKind != JsonValueKind.String)
            return null;
        if (key.EndsWith("_at", StringComparison.Ordinal) && value.TryGetDateTimeOffset(out var at))
            return TimeZoneInfo.ConvertTime(at, EquipmentText.Moscow).ToString("dd.MM.yyyy, HH:mm", CultureInfo.InvariantCulture);
        return (key, value.GetString()) switch
        {
            ("status", "Scheduled") => "Запланировано",
            ("status", "InProgress") => "Выполняется",
            ("status", "Completed") => "Завершено",
            ("status", "Cancelled") => "Отменено",
            ("outcome", "Done") => "Выполнено",
            ("outcome", "NotApplicable") => "Не применимо",
            ("outcome", "Issue") => "Проблема",
            (_, var text) => text
        };
    }

    private static long? RepairId(JsonElement? data) =>
        data is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("repair_request_id", out var value) &&
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var id) ? id : null;

    private static string? Text(JsonElement? data, string key) =>
        data is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
