using System.Collections.Immutable;
using System.Globalization;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.Extensions.Primitives;

namespace Mars.Application.Reports;

public enum ReportKind { Repairs, Maintenance }

public sealed record ReportFilter(ReportKind Kind, DateOnly From, DateOnly To, ImmutableArray<long> SiteIds,
    long? EquipmentId)
{
    internal static readonly string[] Fields = ["kind", "from", "to", "siteId", "equipmentId"];

    public DateTime StartUtc => RepairDates.StartUtc(From);
    public DateTime EndUtc => RepairDates.StartUtc(To.AddDays(1));

    public static ReportFilter Default(DateTimeOffset now)
    {
        var local = TimeZoneInfo.ConvertTime(now, EquipmentText.Moscow);
        return new(ReportKind.Repairs, new(local.Year, local.Month, 1),
            new(local.Year, local.Month, DateTime.DaysInMonth(local.Year, local.Month)), [], null);
    }

    public static ReportFilter Parse(IEnumerable<KeyValuePair<string, StringValues>> values, DateTimeOffset now,
        bool requireDates = true)
    {
        var input = values.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        var defaults = Default(now);
        var from = Date(input, "from", requireDates ? null : defaults.From);
        var to = Date(input, "to", requireDates ? null : defaults.To);
        if (from > to || to == DateOnly.MaxValue || to.DayNumber - from.DayNumber >= 366)
            throw Invalid("to", "Укажите период от 1 до 366 календарных дней, без переполнения даты окончания.");

        var kind = Single(input, "kind") switch
        {
            null or "repairs" => ReportKind.Repairs,
            "maintenance" => ReportKind.Maintenance,
            _ => throw Invalid("kind", "Выберите вид отчёта.")
        };
        ImmutableArray<long> sites = [];
        if (input.TryGetValue("siteId", out var selections) && !(selections.Count == 1 && string.IsNullOrEmpty(selections[0])))
        {
            if (selections.Count > 64)
                throw Invalid("siteId", "Выберите не более 64 участков.");
            sites = selections.Select(value => Identifier(value, "siteId")).Order().ToImmutableArray();
            if (sites.Distinct().Count() != sites.Length)
                throw Invalid("siteId", "Один и тот же участок указан несколько раз.");
        }
        var selectedEquipment = Single(input, "equipmentId");
        return new(kind, from, to, sites, selectedEquipment is null ? null : Identifier(selectedEquipment, "equipmentId"));
    }

    public IEnumerable<KeyValuePair<string, string?>> Parameters()
    {
        yield return new("kind", Kind == ReportKind.Repairs ? "repairs" : "maintenance");
        yield return new("from", Key(From));
        yield return new("to", Key(To));
        foreach (var site in SiteIds) yield return new("siteId", site.ToString(CultureInfo.InvariantCulture));
        if (EquipmentId is { } equipment) yield return new("equipmentId", equipment.ToString(CultureInfo.InvariantCulture));
    }

    internal static string? Single(IQueryCollection source, string key) =>
        source.TryGetValue(key, out var raw) ? ReadSingle(raw, key) : null;

    internal static string? Single(IReadOnlyDictionary<string, StringValues> source, string key)
    {
        return source.TryGetValue(key, out var raw) ? ReadSingle(raw, key) : null;
    }

    private static string? ReadSingle(StringValues raw, string key)
    {
        if (raw.Count != 1 || raw[0]?.Length > 120 || raw[0]?.Any(char.IsControl) == true)
            throw Invalid(key, "Укажите одно корректное значение.");
        return string.IsNullOrEmpty(raw[0]) ? null : raw[0];
    }

    internal static long Identifier(string? value, string field) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : throw Invalid(field, "Укажите допустимое значение фильтра.");

    internal static DateOnly Date(IReadOnlyDictionary<string, StringValues> input, string field, DateOnly? fallback = null)
    {
        var raw = Single(input, field);
        if (raw is null && fallback is { } date && !input.ContainsKey(field)) return date;
        return raw is { Length: 10 } && DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var valid) && raw == Key(valid) ? valid
            : throw Invalid(field, "Укажите дату в формате ГГГГ-ММ-ДД.");
    }

    internal static string Key(DateOnly value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    internal static EquipmentProblem Invalid(string field, string message) => new(message, field);

    public static bool CanRead(AccountAccess account) => account.Role is
        WorkRoles.RepairCoordinator or WorkRoles.Manager or WorkRoles.Administrator;
}
