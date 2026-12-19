namespace Mars.Application.ViewModels;

public sealed class RepairCommentInput
{
    public Guid CommandId { get; set; }
    public string? Body { get; set; }
    public long? RelatedEventId { get; set; }
    public List<IFormFile> Files { get; set; } = [];
}

public sealed class RepairModerationInput
{
    public Guid CommandId { get; set; }
    public string? Reason { get; set; }
}

public sealed record RepairCommentRow(long Id, string? Author, DateTime Occurred, string? Body,
    bool Hidden, long? RelatedId, bool OriginalHidden, bool CanCorrect, bool CanModerate,
    IReadOnlyList<RepairFile> Files);

public sealed record RepairCommentPage(IReadOnlyList<RepairCommentRow> Rows, long? Older, long? Newer);
