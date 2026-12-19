using System.Globalization;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;

namespace Mars.Application.MaintenanceRegistry;

internal static class MaintenancePlanningRules
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss.FFFFFF"];

    internal static DateTime ParseMoscow(string? text, string field)
    {
        if (!DateTime.TryParseExact(text, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local) ||
            EquipmentText.Moscow.IsInvalidTime(local) || EquipmentText.Moscow.IsAmbiguousTime(local))
            throw InvalidDate(field);
        var utc = TimeZoneInfo.ConvertTimeToUtc(local, EquipmentText.Moscow);
        if (TimeZoneInfo.ConvertTimeFromUtc(utc, EquipmentText.Moscow) != local)
            throw InvalidDate(field);
        return utc;
    }

    internal static string MoscowInput(DateTime utc)
    {
        var local = TimeZoneInfo.ConvertTimeFromUtc(utc, EquipmentText.Moscow);
        var format = local.Ticks % TimeSpan.TicksPerMinute == 0 ? DateFormats[0] : DateFormats[2];
        return local.ToString(format, CultureInfo.InvariantCulture);
    }

    internal static DateTime End(DateTime start, int minutes, string field)
    {
        if (minutes is < 15 or > 1440)
            throw InvalidDuration(field);
        try
        {
            var end = start.AddMinutes(minutes);
            _ = end.Add(EquipmentText.Moscow.GetUtcOffset(end));
            return end;
        }
        catch (ArgumentOutOfRangeException)
        {
            throw InvalidDate(field);
        }
    }

    internal static int Duration(DateTime start, DateTime end)
    {
        var elapsed = end - start;
        if (elapsed.Ticks % TimeSpan.TicksPerMinute != 0 || elapsed.TotalMinutes is < 15 or > 1440)
            throw InvalidDuration("PlannedEnd");
        return (int)elapsed.TotalMinutes;
    }

    internal static bool IsOpen(MaintenanceTask task) =>
        task.VoidedAt is null && task.Status is MaintenanceStatus.Scheduled or MaintenanceStatus.InProgress;

    internal static bool CanFollow(MaintenanceTask task) =>
        task.VoidedAt is not null || task.Status is MaintenanceStatus.Completed or MaintenanceStatus.Cancelled;

    internal static EquipmentProblem InvalidDate(string field) =>
        new("Укажите допустимую дату и время по Москве.", field);

    internal static EquipmentProblem InvalidDuration(string field) =>
        new("Плановая длительность должна составлять от 15 до 1440 целых минут.", field);

    internal static EquipmentProblem PastStart() =>
        new("Плановое начало уже прошло. Укажите актуальное время.", "PlannedStart");

    internal static string? Reason(string? reason, string field, bool required = false) =>
        EquipmentProof.Text(reason, 1, 2000, field, required);

    internal static string Pattern(string query) =>
        "%" + query.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
}
