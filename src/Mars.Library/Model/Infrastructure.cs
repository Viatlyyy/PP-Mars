using System.Text.Json;

namespace Mars.Library.Model;

public enum FileState { Temporary, Ready, Hidden }

public static class WorkEventKind
{
    public const string Created = "Created";
    public const string StatusChanged = "StatusChanged";
    public const string EpisodeStarted = "EpisodeStarted";
    public const string EpisodeFinished = "EpisodeFinished";
    public const string Participant = "Participant";
    public const string WaitingStarted = "WaitingStarted";
    public const string WaitingFinished = "WaitingFinished";
    public const string ResultSubmitted = "ResultSubmitted";
    public const string Acceptance = "Acceptance";
    public const string Comment = "Comment";
    public const string CommentHidden = "CommentHidden";
    public const string DeadlineSet = "DeadlineSet";
    public const string DeadlineClosed = "DeadlineClosed";
    public const string Command = "Command";
    public const string NotificationRequested = "NotificationRequested";
    public const string NotificationDispatched = "NotificationDispatched";
    public const string NotificationQuarantined = "NotificationQuarantined";
}

public sealed class WorkEvent
{
    public long Id { get; set; }
    public long? EquipmentId { get; set; }
    public long? RepairRequestId { get; set; }
    public long? MaintenanceTaskId { get; set; }
    public int? EpisodeOrdinal { get; set; }
    public long? RelatedEventId { get; set; }
    public required string Kind { get; set; }
    public long? ActorId { get; set; }
    public string? ActorName { get; set; }
    public long? SubjectUserId { get; set; }
    public DateTime OccurredAt { get; set; }
    public Guid CorrelationId { get; set; }
    public JsonElement? PreviousValues { get; set; }
    public JsonElement? NewValues { get; set; }
    public JsonElement? Details { get; set; }
    public string? Reason { get; set; }
    public string? OperationName { get; set; }
    public Guid? ClientKey { get; set; }
    public byte[]? PayloadHash { get; set; }
}

public sealed class Attachment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string OriginalName { get; set; }
    public long SizeBytes { get; set; }
    public required string MediaType { get; set; }
    public required byte[] Sha256 { get; set; }
    public long UploadedById { get; set; }
    public DateTime UploadedAt { get; set; }
    public FileState State { get; set; } = FileState.Ready;
    public long? HiddenById { get; set; }
    public DateTime? HiddenAt { get; set; }
    public string? HiddenReason { get; set; }
    public long? RepairRequestId { get; set; }
    public long? MaintenanceTaskId { get; set; }
    public long? WorkEventId { get; set; }
    public long? EquipmentSourceId { get; set; }
    public long? EquipmentId { get; set; }
    public EquipmentDocumentKind? DocumentKind { get; set; }
    public string? DocumentTitle { get; set; }
    public string? DocumentRevision { get; set; }
    public DateTime? ReplacedAt { get; set; }
    public long? ConfirmationSourceId { get; set; }
}

public sealed class AuditEvent
{
    public long Id { get; set; }
    public required string ObjectType { get; set; }
    public string? ObjectId { get; set; }
    public required string Action { get; set; }
    public long? ActorId { get; set; }
    public string? ActorName { get; set; }
    public required string Outcome { get; set; }
    public Guid CorrelationId { get; set; }
    public DateTime OccurredAt { get; set; }
    public JsonElement? Details { get; set; }
}

public sealed class Notification
{
    public long Id { get; set; }
    public long RecipientId { get; set; }
    public required string EventKey { get; set; }
    public required string Kind { get; set; }
    public long? RepairRequestId { get; set; }
    public long? MaintenanceTaskId { get; set; }
    public required string Message { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ReadAt { get; set; }
}
