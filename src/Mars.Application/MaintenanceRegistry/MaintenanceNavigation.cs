using System.Globalization;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;

namespace Mars.Application.MaintenanceRegistry;

public static class MaintenanceNavigation
{
    public static string Base(HttpContext context) => context.Request.PathBase.ToUriComponent() + "/maintenance";

    public static string Index(HttpContext context, MaintenanceFilter filter) =>
        QueryHelpers.AddQueryString(Base(context), IndexFields(filter));

    internal static List<KeyValuePair<string, string?>> IndexFields(MaintenanceFilter filter)
    {
        var query = new List<KeyValuePair<string, string?>>
        {
            new("month", filter.Month)
        };
        if (filter.View != "calendar") query.Add(new("view", filter.View));
        if (filter.Period.Length > 0) query.Add(new("period", filter.Period));
        if (filter.Day is { } day) query.Add(new("day", MaintenanceFilter.DayKey(day)));
        if (filter.SiteId is { } site) query.Add(new("siteId", Number(site)));
        if (filter.EquipmentId is { } equipment) query.Add(new("equipmentId", Number(equipment)));
        if (filter.AssigneeId is { } assignee) query.Add(new("assigneeId", Number(assignee)));
        foreach (var status in filter.Statuses) query.Add(new("status", status.ToString()));
        if (!string.IsNullOrEmpty(filter.Search)) query.Add(new("q", filter.Search));
        if (filter.Page != 1) query.Add(new("page", Number(filter.Page)));
        if (filter.Size != 25) query.Add(new("size", Number(filter.Size)));
        if (filter.Sort != "start") query.Add(new("sort", filter.Sort));
        if (filter.History) query.Add(new("history", "1"));
        return query;
    }

    public static string Detail(HttpContext context, long id, string? returnUrl = null, bool preview = false)
    {
        var location = Base(context) + "/" + Number(id);
        if (!string.IsNullOrEmpty(returnUrl)) location = QueryHelpers.AddQueryString(location, "returnUrl", SafeReturn(context, returnUrl));
        if (preview) location = QueryHelpers.AddQueryString(location, "preview", "1");
        return location;
    }

    public static string SafeReturn(HttpContext context, string? value)
    {
        if (TryReturn(context, value, MaintenanceQueries.MoscowDate(
            (context.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow()), out var filter))
            return value!.Contains('?') ? Index(context, filter) : Base(context);
        return EquipmentReturn(context, value) ??
            Mars.Application.Reports.ReportsNavigation.Return(context, value) ??
            Mars.Application.Dashboard.DashboardNavigation.Overview(value, context.Request.PathBase) ?? Base(context);
    }

    public static string? TaskReturn(HttpContext context, string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1800 || Unsafe(value)) return null;
        var path = value.Split('?', 2);
        var prefix = Base(context) + "/";
        if (!path[0].StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(path[0].AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || path[0] != prefix + Number(id)) return null;
        if (path.Length == 1) return path[0];

        var query = QueryHelpers.ParseQuery(path[1]);
        var output = new Dictionary<string, string?>();
        foreach (var (key, values) in query)
        {
            if (values.Count != 1 || values[0] is not { } text || Unsafe(text)) return null;
            if (key == "returnUrl")
            {
                var origin = SafeReturn(context, text);
                if (origin == Base(context) && text != origin) return null;
                output[key] = origin;
            }
            else if (key is "historyPage" or "filePage" or "beforeComment" or "afterComment" &&
                long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var cursor) && cursor > 0)
                output[key] = Number(cursor);
            else
                return null;
        }
        if (output.ContainsKey("beforeComment") && output.ContainsKey("afterComment")) return null;
        return QueryHelpers.AddQueryString(path[0], output);
    }

    private static string? EquipmentReturn(HttpContext context, string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 1200 || Unsafe(value)) return null;
        var parts = value.Split('?', 2);
        var prefix = context.Request.PathBase.ToUriComponent() + "/equipment/";
        if (!parts[0].StartsWith(prefix, StringComparison.Ordinal) ||
            !long.TryParse(parts[0].AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
            id <= 0 || parts[0] != prefix + Number(id)) return null;
        if (parts.Length == 1) return parts[0];

        var query = QueryHelpers.ParseQuery(parts[1]);
        foreach (var (key, values) in query)
        {
            if (values.Count != 1 || values[0] is not { } text || Unsafe(text)) return null;
            var valid = key switch
            {
                "tab" => text is "repairs" or "maintenance" or "documents" or "history" or "sources",
                "from" or "to" => MaintenanceFilter.TryDate(text, out _),
                "maintenanceStatus" => Enum.TryParse<Mars.Library.Model.MaintenanceStatus>(text, out var status) && status.ToString() == text,
                "repairStatus" => Enum.TryParse<Mars.Library.Model.RepairStatus>(text, out var repair) && repair.ToString() == text,
                "page" => long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var page) && page is >= 1 and <= int.MaxValue / 50,
                "older" => text == "true",
                _ => false
            };
            if (!valid) return null;
        }
        return QueryHelpers.AddQueryString(parts[0], query);
    }

    public static bool TryReturn(HttpContext context, string? value, DateOnly today, out MaintenanceFilter filter)
    {
        filter = MaintenanceFilter.Parse([], today);
        if (string.IsNullOrEmpty(value) || value.Length > 1800 || Unsafe(value)) return false;
        var parts = value.Split('?', 2);
        if (parts[0] != Base(context)) return false;
        if (parts.Length == 1) return true;
        var query = QueryHelpers.ParseQuery(parts[1]);
        if (query.Any(x => !MaintenanceFilter.Names.Contains(x.Key, StringComparer.Ordinal) ||
            x.Value.Any(text => text is not null && Unsafe(text)))) return false;
        try
        {
            filter = MaintenanceFilter.Parse(query, today);
            return true;
        }
        catch (EquipmentRegistry.EquipmentProblem)
        {
            return false;
        }
    }

    private static bool Unsafe(string text) => text.Contains('#') || text.Contains('\\') || text.Any(char.IsControl);
    private static string Number(long number) => number.ToString(CultureInfo.InvariantCulture);
}
