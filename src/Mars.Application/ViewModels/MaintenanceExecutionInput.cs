namespace Mars.Application.ViewModels;

public sealed class MaintenanceExecutionInput
{
    public Guid CommandId { get; set; }
    public uint? Version { get; set; }
    public string? ReturnUrl { get; set; }
    public int HistoryPage { get; set; } = 1;
    public int FilePage { get; set; } = 1;
    public long? BeforeComment { get; set; }
    public long? AfterComment { get; set; }
    public int? Position { get; set; }
    public string? Outcome { get; set; }
    public string? Explanation { get; set; }
    public string? Reason { get; set; }
    public long? RepairRequestId { get; set; }
    public bool ConfirmSharedIssue { get; set; }
    public string? SharedIssueExplanation { get; set; }
    public bool Confirm { get; set; }
    public string? CompletionNotes { get; set; }
    public long? ActualAssigneeId { get; set; }
    public string? ActingReason { get; set; }
    public string? DifferenceReason { get; set; }
    public List<IFormFile> Files { get; set; } = [];
}
