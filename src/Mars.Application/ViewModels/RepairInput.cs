using System.Globalization;
using Mars.Library.Model;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.ViewModels;

public sealed class RepairQuery
{
    public string? Q { get; set; }
    public string Tab { get; set; } = "all";
    public string Mine { get; set; } = "both";
    public string? Focus { get; set; }
    public string? Overview { get; set; }
    public RepairStatus[] Status { get; set; } = [];
    public RepairPriority? Priority { get; set; }
    public long? SiteId { get; set; }
    public long? AssigneeId { get; set; }
    public long? EquipmentId { get; set; }
    public DateOnly? From { get; set; }
    public DateOnly? To { get; set; }
    public bool Unscheduled { get; set; }
    public string? Sort { get; set; }
    public int Size { get; set; } = 10;
    public int Page { get; set; } = 1;

    public void Normalize()
    {
        if (!string.IsNullOrEmpty(Focus) && Focus is not ("attention" or "acceptance"))
            throw new Mars.Application.EquipmentRegistry.EquipmentProblem("Неизвестный фильтр рабочей очереди.", "Focus", 400);
        if (string.IsNullOrEmpty(Focus)) Focus = null;
        Q = string.Concat((Q ?? "").Trim().EnumerateRunes().Take(100));
        Tab = Tab is "mine" or "late" ? Tab : "all";
        Mine = Mine is "author" or "assignee" ? Mine : "both";
        Status = Status.Where(Enum.IsDefined).Distinct().ToArray();
        Sort = Sort is "number" or "number-desc" or "created" or "created-desc" or "deadline" or "deadline-desc" or
            "priority" or "priority-desc" or "status" or "status-desc" ? Sort : Focus ?? "created-desc";
        Size = Size is 25 or 50 ? Size : 10;
        Page = Math.Max(1, Page);
    }

    public bool IsFiltered => !string.IsNullOrEmpty(Focus) || Tab != "all" || !string.IsNullOrEmpty(Q) || Status.Length > 0 || Priority != null ||
        SiteId != null || AssigneeId != null || EquipmentId != null || From != null || To != null || Unscheduled;

    public string Url(string path, int? page = null, string? tab = null, string? sort = null)
    {
        var parameters = new List<KeyValuePair<string, string?>>();
        void Add(string name, object? value) => parameters.Add(new(name, Convert.ToString(value, CultureInfo.InvariantCulture)));
        if ((tab ?? Tab) != "all") Add("tab", tab ?? Tab);
        if (Mine != "both") Add("mine", Mine);
        if (!string.IsNullOrEmpty(Focus)) Add("focus", Focus);
        if (!string.IsNullOrEmpty(Overview)) Add("overview", Overview);
        if (!string.IsNullOrEmpty(Q)) Add("q", Q);
        foreach (var status in Status) Add("status", status);
        if (Priority != null) Add("priority", Priority);
        if (SiteId != null) Add("siteId", SiteId);
        if (AssigneeId != null) Add("assigneeId", AssigneeId);
        if (EquipmentId != null) Add("equipmentId", EquipmentId);
        if (From is { } from) Add("from", from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (To is { } to) Add("to", to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (Unscheduled) Add("unscheduled", "true");
        if ((sort ?? Sort) is { Length: > 0 } selectedSort && selectedSort != (Focus ?? "created-desc"))
            Add("sort", selectedSort);
        if (Size != 10) Add("size", Size);
        if ((page ?? Page) > 1) Add("page", page ?? Page);
        return QueryHelpers.AddQueryString(path, parameters);
    }
}

public sealed class RepairCreateInput
{
    public long? EquipmentId { get; set; }
    public string? EquipmentProof { get; set; }
    public string? Subject { get; set; }
    public string? Description { get; set; }
    public RepairPriority? Priority { get; set; }
    public long? CategoryId { get; set; }
    public bool DistinctFault { get; set; }
    public string? DistinctReason { get; set; }
    public long? RelatedRequestId { get; set; }
    public string? DuplicateProof { get; set; }
    public Guid CommandId { get; set; }
    public string? ReturnUrl { get; set; }
    public string? MaintenanceOrigin { get; set; }
    public List<IFormFile> Files { get; set; } = [];
}

public sealed class RepairHideInput
{
    public uint? Version { get; set; }
    public string? Reason { get; set; }
    public string? ReturnUrl { get; set; }
}

public sealed record RepairOption(long Id, string Name);
public sealed record RepairEquipment(long Id, string Name, string Inventory, string Site, string? Location,
    uint Version, long SiteId, Guid? Photo);
public sealed record RepairCandidate(long Id, string Number, string Subject, RepairStatus Status, bool Similar);
public sealed record RepairSelection(RepairEquipment? Machine, string? EquipmentProof, string? DuplicateProof,
    IReadOnlyList<RepairCandidate> Candidates)
{
    public bool Similar => DuplicateProof != null;
}

public sealed record RepairCreatePage(RepairCreateInput Input, RepairSelection Selection, IReadOnlyList<RepairOption> Machines,
    IReadOnlyList<RepairOption> Categories, long ActorId, string Back);

public sealed record RepairRow(long Id, string Number, string Subject, long EquipmentId, string EquipmentName,
    string InventoryNumber, string Site, RepairPriority Priority, RepairStatus Status, string? Assignee,
    DateTime? DeadlineAt, DateTime CreatedAt, bool Late, bool Passport)
{
    public string? AssignedName { get; init; }
    public bool HasSubmittedResult { get; init; }
}

public sealed record RepairListPage(RepairQuery Query, int Total, IReadOnlyList<RepairRow> Rows, bool CanCreate,
    IReadOnlyList<RepairOption> Sites, IReadOnlyList<RepairOption> Assignees, IReadOnlyList<RepairOption> Machines, bool Valid)
{
    public int Pages => Math.Max(1, (int)Math.Ceiling((double)Total / Query.Size));
}

public sealed record RepairFile(Guid Id, string Name, string MediaType, long Size, bool CanHide);
public sealed record RepairHistoryChange(string Label, string? Before, string? After);
public sealed record RepairHistory(string Kind, string? Actor, DateTime Occurred, string? Reason, string? FileName)
{
    public string? Title { get; init; }
    public int? Episode { get; init; }
    public string? Actual { get; init; }
    public IReadOnlyList<RepairHistoryChange> Changes { get; init; } = [];
    public string? ActingReason { get; init; }
    public string? DifferenceReason { get; init; }
    public string? Note { get; init; }
}
public sealed record RepairDetailPage(RepairRow Row, uint Version, string Description, string Author, string? Category,
    bool Confirmed, IReadOnlyList<RepairFile> Files, IReadOnlyList<RepairHistory> History, int HistoryPage,
    int HistoryPages, string Back, RepairCandidate? Related, string? DistinctReason)
{
    public required RepairWorkflowState Workflow { get; init; }
    public RepairWorkflowForm? Form { get; init; }
    public RepairDiscussionPage? Discussion { get; init; }
    public long HistoryAnchor { get; init; }
}

public static class RepairText
{
    public static string Priority(RepairPriority priority) => priority switch
    {
        RepairPriority.Low => "Низкий", RepairPriority.High => "Высокий", _ => "Средний"
    };

    public static string Date(DateTime? date) => date is null ? "Не установлен" : EquipmentText.Moment(date);
    public static string FileSize(long size) => size >= 1048576
        ? $"{size / 1048576d:0.##} МиБ" : $"{Math.Max(1, (int)Math.Ceiling(size / 1024d))} КиБ";
}
