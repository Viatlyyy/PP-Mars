using Mars.Web.ViewModels;

namespace Mars.Web.MaintenanceRegistry;

public sealed class MaintenanceQueries
{
    internal static DateOnly MoscowDate(DateTimeOffset utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, EquipmentText.Moscow).DateTime);
}
