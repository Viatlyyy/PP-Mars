using System.Collections.Immutable;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;

namespace Mars.Application.Reports;

public abstract record ReportRow(long Id, long EquipmentId, string Equipment, string? Inventory, long SiteId,
    string Site, string Subject, DateTime Date, string? Assignee)
{
    public abstract string Number { get; }
    public abstract string StatusLabel { get; }
}

public sealed record RepairReportRow(long Id, long EquipmentId, string Equipment, string? Inventory, long SiteId,
    string Site, string Subject, DateTime Date, string? Assignee, string RequestNumber, RepairStatus Status,
    RepairPriority Priority, DateTime? Deadline, string CategoryCode, string Category, DateTime? ResultAt,
    bool Repeated, int ReopenCount) : ReportRow(Id, EquipmentId, Equipment, Inventory, SiteId, Site, Subject, Date, Assignee)
{
    public override string Number => RequestNumber;
    public override string StatusLabel => EquipmentText.Repair(Status);
    public bool Done => Status is RepairStatus.Completed or RepairStatus.Closed;
    public bool Open => Status is RepairStatus.New or RepairStatus.InProgress or RepairStatus.Waiting;
    public bool Overdue(DateTime at) => Open && Deadline < at;
}

public sealed record MaintenanceReportRow(long Id, long EquipmentId, string Equipment, string? Inventory, long SiteId,
    string Site, string Subject, DateTime Date, string? Assignee, MaintenanceStatus Status, DateTime Deadline,
    DateTime? StartedAt, DateTime? FinishedAt, DateTime? VoidedAt, string? VoidReason)
    : ReportRow(Id, EquipmentId, Equipment, Inventory, SiteId, Site, Subject, Date, Assignee)
{
    public override string Number => $"ТО №{Id}";
    public override string StatusLabel => EquipmentText.Maintenance(Status);
    public bool Overdue(DateTime at) => VoidedAt is null &&
        Status is MaintenanceStatus.Scheduled or MaintenanceStatus.InProgress && Deadline < at;
}

public sealed record ReportCounts(int Total, int Done, int Open, int Cancelled, int Overdue, int Awaiting,
    int Repeated, int Reopened, int Scheduled, int InProgress, int Voided, int MissingResult)
{
    public decimal? DoneShare => Total == 0 ? null : Math.Round(100m * Done / Total, 1, MidpointRounding.AwayFromZero);

    public static ReportCounts Measure(IEnumerable<ReportRow> rows, DateTime at)
    {
        int total = 0, done = 0, open = 0, cancelled = 0, overdue = 0, awaiting = 0, repeated = 0,
            reopened = 0, scheduled = 0, inProgress = 0, voided = 0, missing = 0;
        foreach (var item in rows)
        {
            if (item is RepairReportRow repair)
            {
                total++;
                if (repair.Done) done++;
                if (repair.Open) open++;
                if (repair.Status == RepairStatus.Cancelled) cancelled++;
                if (repair.Status == RepairStatus.Completed) awaiting++;
                if (repair.Overdue(at)) overdue++;
                if (repair.Repeated) repeated++;
                if (repair.ReopenCount > 0) reopened++;
                if (repair.Done && repair.ResultAt is null) missing++;
            }
            else if (item is MaintenanceReportRow task)
            {
                if (task.VoidedAt is not null) { voided++; continue; }
                total++;
                if (task.Status == MaintenanceStatus.Completed) done++;
                if (task.Status == MaintenanceStatus.Cancelled) cancelled++;
                if (task.Status == MaintenanceStatus.Scheduled) { scheduled++; open++; }
                if (task.Status == MaintenanceStatus.InProgress) { inProgress++; open++; }
                if (task.Overdue(at)) overdue++;
            }
        }
        return new(total, done, open, cancelled, overdue, awaiting, repeated, reopened, scheduled, inProgress, voided, missing);
    }
}

public sealed record ReportEquipmentGroup(long EquipmentId, string Label, string? Inventory, ReportCounts Counts);
public sealed record ReportWeek(DateOnly From, DateOnly To, int Total, int Done);
public sealed record ReportCategory(string Code, string Label, int Total, int Repeated);

public sealed record ReportSnapshot(Guid AuditId, long OwnerId, string Scope, string? Stamp, ReportFilter Filter,
    DateTime At, ImmutableArray<ReportRow> Rows, ImmutableArray<string> SiteLabels, string? EquipmentLabel,
    ReportCounts Counts, ImmutableArray<ReportEquipmentGroup> Equipment, ImmutableArray<ReportWeek> Weeks,
    ImmutableArray<ReportCategory> Categories, long EstimateBytes)
{
    public const int Format = 1;
    public int Version { get; init; } = Format;
    public DateTime Expires => At.AddMinutes(30);

    public IEnumerable<ReportEquipmentGroup> OrderedEquipment(ReportEquipmentOrder order) =>
        order == ReportEquipmentOrder.Name
            ? Equipment.OrderBy(group => group.Label, EquipmentNameComparer).ThenBy(group => group.EquipmentId)
            : Equipment;

    private static readonly StringComparer EquipmentNameComparer =
        StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("ru-RU"), ignoreCase: true);

    public static ReportSnapshot Create(Guid auditId, long owner, string scope, string? stamp, ReportFilter filter, DateTime at,
        ImmutableArray<ReportRow> rows, ImmutableArray<string> sites, string? machine)
    {
        var counts = ReportCounts.Measure(rows, at);
        var groups = rows.GroupBy(row => row.EquipmentId).Select(group =>
        {
            var label = group.MaxBy(row => (row.Date, row.Id))!;
            return new ReportEquipmentGroup(group.Key, label.Equipment, label.Inventory, ReportCounts.Measure(group, at));
        }).OrderByDescending(group => group.Counts.Total).ThenBy(group => group.EquipmentId).ToImmutableArray();
        var weeks = filter.Kind == ReportKind.Repairs ? WeeksFor(filter, rows.OfType<RepairReportRow>()) : [];
        var categories = rows.OfType<RepairReportRow>().GroupBy(row => row.CategoryCode).Select(group =>
            new ReportCategory(group.Key, group.First().Category, group.Count(), group.Count(row => row.Repeated)))
            .OrderByDescending(group => group.Total).ThenBy(group => group.Code, StringComparer.Ordinal).ToImmutableArray();
        var estimate = 4096L + rows.Sum(EstimateRow) + groups.Length * 160L + weeks.Length * 40L + categories.Length * 96L +
            sites.Sum(label => 32L + label.Length * 2L) + (machine?.Length ?? 0) * 2L;
        return new(auditId, owner, scope, stamp, filter, at, rows, sites, machine, counts, groups, weeks, categories, estimate);
    }

    public static long EstimateRow(ReportRow row) =>
        384L + 2L * (row.Equipment.Length + (row.Inventory?.Length ?? 0) + row.Site.Length + row.Subject.Length +
            (row.Assignee?.Length ?? 0) + (row is RepairReportRow repair
                ? repair.RequestNumber.Length + repair.Category.Length + repair.CategoryCode.Length
                : ((MaintenanceReportRow)row).VoidReason?.Length ?? 0));

    private static ImmutableArray<ReportWeek> WeeksFor(ReportFilter filter, IEnumerable<RepairReportRow> repairs)
    {
        static int Monday(DateOnly day) => day.DayNumber - ((int)day.DayOfWeek + 6) % 7;
        var days = repairs.GroupBy(row => Monday(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(row.Date, EquipmentText.Moscow))))
            .ToDictionary(group => group.Key, group => (Total: group.Count(), Done: group.Count(row => row.Done)));
        var groups = ImmutableArray.CreateBuilder<ReportWeek>();
        var end = filter.To.DayNumber;
        for (var start = Monday(filter.From); start <= end; start += 7)
        {
            var times = days.GetValueOrDefault(start);
            groups.Add(new(DateOnly.FromDayNumber(Math.Max(start, filter.From.DayNumber)),
                DateOnly.FromDayNumber(Math.Min(start + 6, end)), times.Total, times.Done));
        }
        return groups.ToImmutable();
    }
}
