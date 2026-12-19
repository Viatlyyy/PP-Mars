using System.Globalization;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;

namespace Mars.Application.ViewModels;

public sealed class DashboardQuery
{
    public string? Month { get; set; }
    public DateOnly From { get; private set; }
    public DateOnly To { get; private set; }
    public DateTime StartUtc { get; private set; }
    public DateTime EndUtc { get; private set; }
    public string MonthLabel => From.ToString("MMMM yyyy", CultureInfo.GetCultureInfo("ru-RU"));

    public void Normalize(DateTimeOffset at)
    {
        if (string.IsNullOrEmpty(Month))
            Month = TimeZoneInfo.ConvertTime(at, EquipmentText.Moscow).ToString("yyyy-MM", CultureInfo.InvariantCulture);
        if (Month.Length != 7 || Month[4] != '-' || Month.Where((_, index) => index != 4).Any(c => c is < '0' or > '9') ||
            !DateOnly.TryParseExact(Month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var from))
            throw new EquipmentProblem("Укажите период в формате ГГГГ-ММ от 0001-01 до 9999-12.", "Month");
        From = from;
        To = new(from.Year, from.Month, DateTime.DaysInMonth(from.Year, from.Month));
        StartUtc = RepairDates.StartUtc(From);
        EndUtc = RepairDates.EndUtc(To);
    }
}

internal static class RepairDates
{
    public static DateTime StartUtc(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), EquipmentText.Moscow);

    public static DateTime EndUtc(DateOnly date) => date == DateOnly.MaxValue
        ? StartUtc(date).AddDays(1) : StartUtc(date.AddDays(1));
}

public sealed record DashboardCounts(int New, int InProgress, int Overdue, int Completed, int Total);
public sealed record DashboardRow(long Id, string Number, string Subject, long EquipmentId, string EquipmentName,
    string InventoryNumber, string Site, RepairPriority Priority, RepairStatus Status, string? Assignee,
    DateTime CreatedAt, DateTime? DeadlineAt, DateTime? ResultAt, int Rank, bool IsOverdue, bool IsUnassigned,
    bool IsHighPriority, bool CanReadEquipment);
public sealed record DashboardPage(DashboardQuery Query, DateTimeOffset AtUtc, DashboardCounts Counts,
    IReadOnlyList<DashboardRow> Attention, IReadOnlyList<DashboardRow> Acceptance, bool CanCreate, bool CanAccept)
{
    public IReadOnlyList<DashboardMaintenanceRow> Maintenance { get; init; } = [];
    public bool CanPlanMaintenance { get; init; }
    public IReadOnlyList<DashboardDay> Week { get; init; } = [];
}

public sealed record DashboardMaintenanceRow(long Id, string Title, string? EquipmentName, string? InventoryNumber,
    long EquipmentId, string? Assignee, DateTime PlannedStartAt, MaintenanceStatus Status, bool IsOverdue);

public sealed record DashboardDay(DateOnly Date, long Created, long Completed);
