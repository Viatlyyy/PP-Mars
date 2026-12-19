namespace Mars.Library.Model;

public enum RepairStatus { New, InProgress, Waiting, Completed, Closed, Cancelled }
public enum RepairPriority { Medium, Low, High }
public enum EpisodeOutcome { Submitted, Cancelled }
public enum ParticipantBasis { Assigned, ActualAssignee, ActingCoordinator }
public enum WaitingReason { Parts, ExternalWork, Approval, EquipmentAccess, Other }
public enum RepairOutcome { Resolved, NotConfirmed }
public enum AcceptanceDecision { Accepted, Returned }

public sealed class RepairRequest
{
    public long Id { get; set; }
    public string Number { get; private set; } = null!;
    public long EquipmentId { get; set; }
    public long SiteId { get; set; }
    public required string EquipmentName { get; set; }
    public required string InventoryNumber { get; set; }
    public long AuthorId { get; set; }
    public required string Subject { get; set; }
    public required string Description { get; set; }
    public RepairPriority Priority { get; set; }
    public RepairStatus Status { get; set; }
    public long? FaultCategoryId { get; set; }
    public long? CategoryConfirmedById { get; set; }
    public string? CategoryNotes { get; set; }
    public long? AssigneeId { get; set; }
    public DateTime? DeadlineAt { get; set; }
    public int DeadlineRevision { get; private set; }
    public long? RelatedRequestId { get; set; }
    public string? DistinctFaultReason { get; set; }
    public int ReopenCount { get; private set; }
    public DateTime CreatedAt { get; set; }
    public uint Version { get; private set; }
    public ICollection<WorkEvent> Events { get; } = [];
}
