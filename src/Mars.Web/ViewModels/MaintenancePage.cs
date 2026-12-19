using System.Globalization;
using Mars.Data.Model;
using Mars.Web.EquipmentRegistry;
using Mars.Web.MaintenanceRegistry;
using Microsoft.Extensions.Primitives;

namespace Mars.Web.ViewModels;

public sealed record MaintenanceFilter
{
    internal static readonly string[] Names =
        ["month", "view", "day", "period", "siteId", "equipmentId", "assigneeId", "status", "q", "page", "size", "sort", "history"];
    internal static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    public string Month { get; init; } = "";
    public string View { get; init; } = "calendar";
    public string Period { get; init; } = "";
    public DateOnly? Day { get; init; }
    public long? SiteId { get; init; }
    public long? EquipmentId { get; init; }
    public long? AssigneeId { get; init; }
    public MaintenanceStatus[] Statuses { get; init; } = [];
    public string? Search { get; init; }
    public int Page { get; init; } = 1;
    public int Size { get; init; } = 25;
    public string Sort { get; init; } = "start";
    public bool History { get; init; }
    public DateOnly Start { get; init; }
    public DateOnly End => new(Start.Year, Start.Month, DateTime.DaysInMonth(Start.Year, Start.Month));
    public string MonthTitle => Russian.TextInfo.ToTitleCase(Start.ToString("MMMM yyyy", Russian));
    public bool IsCalendar => View == "calendar";

    public static MaintenanceFilter Parse(IEnumerable<KeyValuePair<string, StringValues>> fields, DateOnly today)
    {
        var query = fields.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        string? Value(string name)
        {
            if (!query.TryGetValue(name, out var raw)) return null;
            if (raw.Count != 1) throw Invalid(name);
            return raw[0] is { Length: > 0 } text ? text : null;
        }
        long? Id(string key, bool allowZero = false)
        {
            var raw = Value(key);
            if (raw is null) return null;
            return long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id >= (allowZero ? 0 : 1)
                ? id : throw Invalid(key);
        }

        var month = Value("month") ?? MonthKey(today);
        if (!TryDate(month + "-01", out var start)) throw Invalid("month");
        var mode = Value("view") ?? "calendar";
        if (mode is not ("calendar" or "list")) throw Invalid("view");
        var period = Value("period") ?? "";
        if (period.Length > 0 && (period != "all" || mode != "list")) throw Invalid("period");
        var history = Value("history");
        if (history is not null && (history != "1" || mode != "list")) throw Invalid("history");

        DateOnly? day = null;
        if (Value("day") is { } rawDay)
        {
            if (!TryDate(rawDay, out var date) || date.Year != start.Year || date.Month != start.Month ||
                period == "all") throw Invalid("day");
            day = date;
        }
        var status = query.TryGetValue("status", out var values) ? values : StringValues.Empty;
        if (status.Count > 4) throw Invalid("status");
        var statuses = status.Select(value =>
            Enum.TryParse<MaintenanceStatus>(value, out var parsed) && parsed.ToString() == value
                ? parsed : throw Invalid("status")).Distinct().ToArray();
        var search = Value("q")?.Trim();
        if (search?.EnumerateRunes().Count() > 100 || search?.Any(char.IsControl) == true) throw Invalid("q");
        var size = Id("size") ?? 25;
        if (size is not (10 or 25 or 50)) throw Invalid("size");
        var page = Id("page") ?? 1;
        if (page > int.MaxValue / 50) throw Invalid("page");
        var sort = Value("sort") ?? "start";
        if (sort is not ("start" or "newest" or "title")) throw Invalid("sort");
        return new()
        {
            Month = month, Start = start, View = mode, Day = day, Period = period,
            SiteId = Id("siteId"), EquipmentId = Id("equipmentId"), AssigneeId = Id("assigneeId", true),
            Statuses = statuses, Search = search, Page = (int)page, Size = (int)size, Sort = sort, History = history != null
        };
    }

    public static bool TryDate(string? value, out DateOnly date)
    {
        date = default;
        return value is { Length: 10 } && DateOnly.TryParseExact(value, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out date);
    }

    public static string MonthKey(DateOnly date) => date.ToString("yyyy-MM", CultureInfo.InvariantCulture);
    public static string DayKey(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    public static EquipmentProblem Invalid(string field) => new(field switch
    {
        "month" => "Укажите один месяц в формате ГГГГ-ММ.",
        "day" => "Выберите день из указанного месяца.",
        "q" => "Введите до 100 символов для поиска.",
        _ => "Укажите допустимое значение фильтра."
    }, field);
}
