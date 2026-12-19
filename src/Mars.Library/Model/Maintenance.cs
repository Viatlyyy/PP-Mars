using System.Text.Json;

namespace Mars.Library.Model;

public enum MaintenanceStatus { Scheduled, InProgress, Completed, Cancelled }
public enum MaintenanceItemOutcome { Done, NotApplicable, Issue }

public sealed class MaintenanceTemplate
{
    public long Id { get; set; }
    public long SiteId { get; set; }
    public required string Name { get; set; }
    public string? EquipmentType { get; set; }
    public bool IsActive { get; set; } = true;
    public JsonElement Checklist { get; set; } = JsonSerializer.SerializeToElement(Array.Empty<object>());
}

public sealed class MaintenanceTask
{
    public long Id { get; set; }
    public long EquipmentId { get; set; }
    public long SiteId { get; set; }
    public long? TemplateId { get; set; }
    public long? RelatedTaskId { get; set; }
    public required string Title { get; set; }
    public MaintenanceStatus Status { get; set; }
    public DateTime PlannedStartAt { get; set; }
    public int PlannedMinutes { get; set; } = 60;
    public DateTime PlannedEndAt { get; private set; }
    public long CreatedById { get; set; }
    public DateTime CreatedAt { get; set; }
    public long? AssigneeId { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Notes { get; set; }
    public string? CompletionNotes { get; set; }
    public DateTime? VoidedAt { get; set; }
    public long? VoidedById { get; set; }
    public string? VoidReason { get; set; }
    public uint Version { get; private set; }
    public required JsonElement Checklist { get; set; }
}
