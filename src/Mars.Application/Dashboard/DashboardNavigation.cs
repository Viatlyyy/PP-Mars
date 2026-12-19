using System.Globalization;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Dashboard;

public static class DashboardNavigation
{
    public static string? Overview(string? value, PathString pathBase)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 256 || value.Contains('#') || value.Contains('\\') ||
            value.Any(char.IsControl)) return null;
        var parts = value.Split('?', 2);
        var root = pathBase.ToUriComponent() + "/";
        if (parts[0] != root && parts[0] != pathBase.ToUriComponent() + "/home/index") return null;
        if (parts.Length == 1 || parts[1].Length == 0) return root;
        var query = QueryHelpers.ParseQuery(parts[1]);
        if (query.Count != 1 || !query.TryGetValue("month", out var month) || month.Count != 1) return null;
        var text = month[0];
        if (string.IsNullOrEmpty(text)) return root;
        if (text.Length != 7 || text[4] != '-' ||
            text.Where((_, i) => i != 4).Any(c => c is < '0' or > '9') ||
            !DateOnly.TryParseExact(text + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return null;
        return QueryHelpers.AddQueryString(root, "month", text);
    }
}
