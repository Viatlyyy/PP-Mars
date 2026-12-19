namespace Mars.Application.ViewModels;

public sealed class MaintenancePlanInput
{
    public Guid CommandId { get; set; }
    public uint? Version { get; set; }
    public uint? EquipmentVersion { get; set; }
    public bool AdjustInProgress { get; set; }
    public long? EquipmentId { get; set; }
    public string? EquipmentSearch { get; set; }
    public string? Title { get; set; }
    public string? PlannedStart { get; set; }
    public string? PlannedEnd { get; set; }
    public int? PlannedMinutes { get; set; } = 60;
    public long? AssigneeId { get; set; }
    public long? TemplateId { get; set; }
    public string? TemplateProof { get; set; }
    public List<string> Items { get; set; } = [];
    public string? Notes { get; set; }
    public string? PlanReason { get; set; }
    public string? AssignmentReason { get; set; }
    public string? OverlapToken { get; set; }
    public string? OverlapReason { get; set; }
    public bool ConfirmDuplicateItems { get; set; }
    public bool ConfirmReplaceItems { get; set; }
}

public sealed record MaintenancePlanMachine(long Id, string Name, string InventoryNumber, string Site);
public sealed record MaintenancePlanChoice(long Id, string Name);
public sealed record MaintenanceOverlapRow(long Id, DateTime StartAt, DateTime EndAt, bool SameEquipment, bool SameAssignee);
public sealed record MaintenanceOverlapWarning(string Token, IReadOnlyList<MaintenanceOverlapRow> Rows, bool HasRestricted);
public sealed record MaintenancePlanPage(MaintenancePlanInput Input, string ReturnUrl, long? TaskId, long? RelatedTaskId,
    bool InProgress, bool Corrective, IReadOnlyList<MaintenancePlanMachine> Machines, IReadOnlyList<MaintenancePlanChoice> People,
    IReadOnlyList<MaintenancePlanChoice> Templates, MaintenanceOverlapWarning? Warning = null, string? Message = null);

public sealed class MaintenanceTemplateInput
{
    public Guid CommandId { get; set; }
    public long? SiteId { get; set; }
    public string? VersionProof { get; set; }
    public string? Name { get; set; }
    public string? EquipmentType { get; set; }
    public List<string> Items { get; set; } = [];
    public bool ConfirmDuplicateItems { get; set; }
    public string? ArchiveReason { get; set; }
}

public sealed record MaintenanceTemplateRow(long Id, string Name, string? EquipmentType, string Site, bool IsActive);
public sealed record MaintenanceTemplatePage(IReadOnlyList<MaintenanceTemplateRow> Rows, IReadOnlyList<MaintenancePlanChoice> Sites,
    long? SiteId, string? Search, bool Archived, int Page, int Total, string ReturnUrl);
public sealed record MaintenanceTemplateEditPage(MaintenanceTemplateInput Input, IReadOnlyList<MaintenancePlanChoice> Sites,
    long? Id, bool IsActive, string ReturnUrl);
