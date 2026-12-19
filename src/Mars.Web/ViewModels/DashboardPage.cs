namespace Mars.Web.ViewModels;

internal static class RepairDates
{
    public static DateTime StartUtc(DateOnly date) =>
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), EquipmentText.Moscow);

    public static DateTime EndUtc(DateOnly date) => date == DateOnly.MaxValue
        ? StartUtc(date).AddDays(1) : StartUtc(date.AddDays(1));
}
