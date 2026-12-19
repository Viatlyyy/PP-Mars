using System.Globalization;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Mars.Application.Reports;

public enum ReportEquipmentOrder { Total, Name }

public sealed record ReportPage(ReportFilter Filter, IReadOnlyList<AccessibleSite> Sites, string? EquipmentLabel,
    string? Token = null, ReportSnapshot? Snapshot = null, string? Error = null, string? ErrorField = null,
    int EquipmentPage = 1, int EquipmentSize = 10, IFormCollection? Submitted = null,
    ReportEquipmentOrder EquipmentOrder = ReportEquipmentOrder.Total);

public sealed record ReportDetails(string Token, ReportSnapshot Snapshot, ReportSelection Selection,
    IReadOnlyList<ReportDetailRow> Rows, int Total);

public sealed record ReportDetailRow(ReportRow Frozen, string? CurrentStatus, DateTime? CurrentDeadline,
    string? CurrentCategory, bool Changed);

public sealed record ReportSelection(string Metric, long? EquipmentId, string? Category, DateOnly? Week, int Page, int Size)
{
    public static ReportSelection Parse(IQueryCollection input)
    {
        if (input.Keys.Any(field => field is not ("metric" or "equipmentId" or "category" or "week" or "page" or "size")))
            throw ReportFilter.Invalid("", "Некорректная подвыборка отчёта.");
        var metric = ReportFilter.Single(input, "metric") ?? "all";
        if (metric is not ("all" or "done" or "open" or "cancelled" or "overdue" or "awaiting" or "repeated" or
            "reopened" or "scheduled" or "in-progress" or "voided"))
            throw ReportFilter.Invalid("metric", "Неизвестный показатель отчёта.");
        var equipment = ReportFilter.Single(input, "equipmentId");
        var category = ReportFilter.Single(input, "category");
        if (category is not null && (category.Length > 40 || category.Any(character =>
                !char.IsLetterOrDigit(character) && character != '_' && character != '-')))
            throw ReportFilter.Invalid("category", "Некорректный код категории.");
        return new(metric, equipment is null ? null : ReportFilter.Identifier(equipment, "equipmentId"), category,
            input.ContainsKey("week") ? ReportFilter.Date(input.ToDictionary(pair => pair.Key, pair => pair.Value), "week") : null,
            Positive(input, "page", 1, int.MaxValue / 50), PageSize(input, "size", 25));
    }

    public static int Positive(IQueryCollection input, string key, int fallback, int maximum)
    {
        var raw = ReportFilter.Single(input, key);
        return raw is null && !input.ContainsKey(key) ? fallback :
            int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= maximum
                ? value : throw ReportFilter.Invalid(key, "Укажите допустимое значение страницы.");
    }

    public static int PageSize(IQueryCollection input, string key, int fallback)
    {
        var size = Positive(input, key, fallback, 50);
        return size is 10 or 25 or 50 ? size : throw ReportFilter.Invalid(key, "Выберите 10, 25 или 50 строк.");
    }

    internal static int LastPage(int count, int size) =>
        1 + (Math.Max(1, count) - 1) / size;

    public IEnumerable<KeyValuePair<string, string?>> Parameters()
    {
        if (Metric != "all") yield return new("metric", Metric);
        if (EquipmentId is { } id) yield return new("equipmentId", id.ToString(CultureInfo.InvariantCulture));
        if (Category is not null) yield return new("category", Category);
        if (Week is { } week) yield return new("week", ReportFilter.Key(week));
        if (Page != 1) yield return new("page", Page.ToString(CultureInfo.InvariantCulture));
        if (Size != 25) yield return new("size", Size.ToString(CultureInfo.InvariantCulture));
    }

    public bool Matches(ReportSnapshot report, ReportRow row)
    {
        if (EquipmentId is not null && row.EquipmentId != EquipmentId) return false;
        if (Category is not null && (row is not RepairReportRow categorized || categorized.CategoryCode != Category))
            return false;
        if (Week is { } from)
        {
            var week = report.Weeks.FirstOrDefault(group => group.From == from);
            if (week is null || row.Date < RepairDates.StartUtc(week.From) || row.Date >= RepairDates.EndUtc(week.To))
                return false;
        }
        if (row is RepairReportRow repair)
        {
            return Metric switch
            {
                "all" => true,
                "done" => repair.Done,
                "open" => repair.Open,
                "overdue" => repair.Overdue(report.At),
                "cancelled" => repair.Status == RepairStatus.Cancelled,
                "awaiting" => repair.Status == RepairStatus.Completed,
                "repeated" => repair.Repeated,
                "reopened" => repair.ReopenCount > 0,
                _ => false
            };
        }
        var task = (MaintenanceReportRow)row;
        if (task.VoidedAt is not null) return Metric == "voided";
        return Metric switch
        {
            "all" => true,
            "done" => task.Status == MaintenanceStatus.Completed,
            "open" => task.Status is MaintenanceStatus.Scheduled or MaintenanceStatus.InProgress,
            "overdue" => task.Overdue(report.At),
            "cancelled" => task.Status == MaintenanceStatus.Cancelled,
            "scheduled" => task.Status == MaintenanceStatus.Scheduled,
            "in-progress" => task.Status == MaintenanceStatus.InProgress,
            _ => false
        };
    }
}

public static class ReportsNavigation
{
    internal static string Root(PathString pathBase) => pathBase.ToUriComponent() + "/reports";

    internal static string With(string path, IEnumerable<KeyValuePair<string, string?>> parameters)
    {
        var values = parameters.ToArray();
        return values.Length == 0 ? path : QueryHelpers.AddQueryString(path, values);
    }

    public static string? Return(HttpContext context, string? value)
    {
        if (value is not { Length: <= 1200 } || value.Contains('#') || value.Contains('\\') || value.Any(char.IsControl))
            return null;
        var parts = value.Split('?', 2);
        var root = Root(context.Request.PathBase);
        var prefix = root + "/";
        if (!parts[0].StartsWith(prefix, StringComparison.Ordinal)) return null;
        var path = parts[0][prefix.Length..].Split('/');
        if (path.Length != 2 || path[1] != "details" || !ReportSnapshotStore.ValidToken(path[0])) return null;
        var pairs = parts.Length == 2 ? QueryHelpers.ParseQuery(parts[1]) : new Dictionary<string, StringValues>();
        try
        {
            var selection = ReportSelection.Parse(new QueryCollection(pairs));
            return With(prefix + path[0] + "/details", selection.Parameters());
        }
        catch (EquipmentProblem)
        {
            return null;
        }
    }
}
