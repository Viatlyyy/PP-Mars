using Mars.Library.Model;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace Mars.Application.ViewModels;

public enum RepairResultAction { Submit, Accept, Return, Reopen }

public sealed class RepairResultInput : RepairStartInput
{
    public long? ResultEventId { get; set; }
    public string? Cause { get; set; }
    public string? WorkPerformed { get; set; }
    public string? Recommendations { get; set; }
    public RepairOutcome? Outcome { get; set; }
    public EquipmentCondition? ObservedCondition { get; set; }
    public string? WaitingExplanation { get; set; }
    public string? Notes { get; set; }
    public string? Reason { get; set; }
    public List<IFormFile> Files { get; set; } = [];
    public Guid[] CopyDocumentIds { get; set; } = [];
    public bool ConfirmDocumentCopies { get; set; }

    [BindNever]
    public IReadOnlyList<RepairDocumentCopy> Copies { get; set; } = [];
}

public sealed record RepairDocumentCopy(Guid SourceId, string SourceName, string? Revision, Guid CopyId);
