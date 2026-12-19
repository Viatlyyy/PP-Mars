using System.Text.Json;
using Mars.Library.Model;

namespace Mars.Application.Notifications;

internal enum NotificationKind
{
    RepairCreated, RepairAssigned, RepairDeadlineChanged, RepairResultSubmitted, RepairReturned, RepairComment,
    MaintenanceAssigned, MaintenancePlanChanged, MaintenanceComment, RepairOverdue, MaintenanceOverdue
}

internal static class NotificationProtocol
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal static readonly string[] RepairKinds = Enum.GetNames<NotificationKind>()
        .Where(kind => kind.StartsWith("Repair", StringComparison.Ordinal)).ToArray();
    internal static readonly string[] MaintenanceKinds = Enum.GetNames<NotificationKind>()
        .Where(kind => kind.StartsWith("Maintenance", StringComparison.Ordinal)).ToArray();

    internal static string Message(NotificationKind kind) => kind switch
    {
        NotificationKind.RepairCreated => "Поступила новая заявка",
        NotificationKind.RepairAssigned => "Изменено назначение по заявке",
        NotificationKind.RepairDeadlineChanged => "Изменён срок заявки",
        NotificationKind.RepairResultSubmitted => "Передан результат ремонта",
        NotificationKind.RepairReturned => "Заявка возвращена на доработку",
        NotificationKind.RepairComment or NotificationKind.MaintenanceComment => "Добавлен комментарий",
        NotificationKind.MaintenanceAssigned => "Изменено назначение на ТО",
        NotificationKind.MaintenancePlanChanged => "Изменён план ТО",
        NotificationKind.RepairOverdue => "Истёк срок выполнения заявки",
        NotificationKind.MaintenanceOverdue => "Истёк срок выполнения ТО",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static string SourceKey(WorkEvent source) => FormattableString.Invariant(
        $"v1:{(source.RepairRequestId.HasValue ? "repair" : "maintenance")}:event:{source.Id}");

    internal static NotificationKind? Classify(WorkEvent source) => source switch
    {
        { RepairRequestId: not null } => source.Kind switch
        {
            WorkEventKind.Created => NotificationKind.RepairCreated,
            "AssignmentChanged" when ChangedAssignee(source) => NotificationKind.RepairAssigned,
            "DeadlineChanged" when source.NewValues is { } deadline &&
                Field(deadline, "deadline_at").ValueKind == JsonValueKind.String &&
                Number(deadline, "revision") is { } revision && revision > 0 &&
                revision != Number(source.PreviousValues, "revision") => NotificationKind.RepairDeadlineChanged,
            WorkEventKind.ResultSubmitted => NotificationKind.RepairResultSubmitted,
            WorkEventKind.Acceptance when Field(source.NewValues, "decision") is { ValueKind: JsonValueKind.String } decision &&
                decision.ValueEquals("Returned") => NotificationKind.RepairReturned,
            WorkEventKind.Comment => NotificationKind.RepairComment,
            _ => null
        },
        { MaintenanceTaskId: not null } => source.Kind switch
        {
            WorkEventKind.Created when Number(source.NewValues, "assignee_id").HasValue => NotificationKind.MaintenanceAssigned,
            "AssignmentChanged" when ChangedAssignee(source, allowRemoval: true) => NotificationKind.MaintenanceAssigned,
            "PlanChanged" => NotificationKind.MaintenancePlanChanged,
            WorkEventKind.Comment => NotificationKind.MaintenanceComment,
            _ => null
        },
        _ => null
    };

    private static bool ChangedAssignee(WorkEvent source, bool allowRemoval = false) =>
        TryReadAssignee(source.PreviousValues, out var previous) && TryReadAssignee(source.NewValues, out var next) &&
        previous != next && (next.HasValue || allowRemoval);

    private static bool TryReadAssignee(JsonElement? values, out long? assignee)
    {
        var field = Field(values, "assignee_id");
        assignee = PositiveNumber(field);
        return assignee.HasValue || field.ValueKind == JsonValueKind.Null;
    }

    internal static JsonElement Field(JsonElement? values, string name) =>
        values is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty(name, out var value) ? value : default;

    internal static long? Number(JsonElement? values, string name) => PositiveNumber(Field(values, name));

    private static long? PositiveNumber(JsonElement element) =>
        element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number) && number > 0 ? number : null;

    internal static bool IsComment(NotificationKind kind) => kind is NotificationKind.RepairComment or NotificationKind.MaintenanceComment;

    internal static bool TryDecode(WorkEvent intent, WorkEvent source, out IntentData data, out NotificationKind kind)
    {
        data = null!;
        kind = default;
        if (intent.NewValues is not { } json || Classify(source) is not { } classified ||
            source.Id != intent.RelatedEventId || source.RepairRequestId != intent.RepairRequestId ||
            source.MaintenanceTaskId != intent.MaintenanceTaskId || source.ActorId != intent.ActorId ||
            source.CorrelationId != intent.CorrelationId || source.OccurredAt > intent.OccurredAt)
            return false;

        try
        {
            var decoded = json.Deserialize<IntentData>(Json);
            if (decoded is not { Version: 1, RecipientIds: { Length: > 0 } ids } ||
                decoded.SourceEventId != source.Id || decoded.NotificationKind != classified.ToString() ||
                decoded.EventKey != SourceKey(source) || decoded.EventAt.Kind != DateTimeKind.Utc ||
                decoded.EventAt != source.OccurredAt || ids.Any(id => id <= 0 || id == source.ActorId) ||
                !ids.SequenceEqual(ids.Distinct().Order()))
                return false;
            data = decoded;
            kind = classified;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

internal sealed record IntentData(int Version, long SourceEventId, string NotificationKind, string EventKey,
    long[] RecipientIds, DateTime EventAt);
