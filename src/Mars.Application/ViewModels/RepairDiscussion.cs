namespace Mars.Application.ViewModels;

public sealed record RepairResultView(long Id, int Episode, DateTime Occurred, string? Actor, string? Actual,
    string? Assigned, string? Cause, string? Work, string? Outcome, string? Condition, string? Category,
    string? Recommendations, string? Decision, string? Reviewer, DateTime? Reviewed, string? Notes,
    IReadOnlyList<RepairFile> Files)
{
    public string? ActingReason { get; init; }
    public string? DifferenceReason { get; init; }
    public IReadOnlyList<string> Participants { get; init; } = [];
}

public sealed record RepairDiscussionPage(RepairCommentPage Comments, RepairResultView? Result,
    IReadOnlyList<RepairResultAction> Actions, bool CanComment, bool Participant, bool CanModerate,
    IReadOnlyList<RepairCandidate> OtherOpen, int ResultPage, int ResultPages)
{
    public RepairResultAction? Panel { get; init; }
    public RepairResultInput? ResultInput { get; init; }
    public RepairCommentInput CommentInput { get; init; } = new() { CommandId = Guid.NewGuid() };
    public IReadOnlyList<RepairOption> People { get; init; } = [];
    public IReadOnlyList<RepairCopyOption> Documents { get; init; } = [];
    public bool Coordinator { get; init; }
    public bool Waiting { get; init; }
    public string Tab { get; init; } = "comments";
    public long? BeforeComment { get; init; }
    public long? AfterComment { get; init; }
    public int ReturnResultPage { get; init; }
}

public sealed record RepairCopyOption(Guid Id, string Name, string? Revision, long Size);
