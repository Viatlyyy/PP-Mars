using Mars.Library.Model;

namespace Mars.Application.ViewModels;

public sealed class EquipmentDocumentUploadInput
{
    public uint? Version { get; set; }
    public Guid CommandId { get; set; }
    public List<EquipmentDocumentInput> Documents { get; set; } = [];
}

public sealed class EquipmentDocumentInput
{
    public EquipmentDocumentKind? Kind { get; set; }
    public string? Title { get; set; }
    public string? Revision { get; set; }
    public Guid? ReplaceId { get; set; }
    public IFormFile? File { get; set; }
    public bool PhotoConfirmed { get; set; }
    public string? PhotoTitle { get; set; }
    public string? PhotoUrl { get; set; }
    public string? PhotoLocator { get; set; }
    public string? PhotoNotes { get; set; }
    public IFormFile? PhotoEvidenceFile { get; set; }

    internal bool HasPhotoConfirmation => PhotoConfirmed || PhotoEvidenceFile is not null ||
        !string.IsNullOrWhiteSpace(PhotoTitle) || !string.IsNullOrWhiteSpace(PhotoUrl) ||
        !string.IsNullOrWhiteSpace(PhotoLocator) || !string.IsNullOrWhiteSpace(PhotoNotes);
}

public sealed class EquipmentDocumentHideInput
{
    public uint? Version { get; set; }
    public string? Reason { get; set; }
}
