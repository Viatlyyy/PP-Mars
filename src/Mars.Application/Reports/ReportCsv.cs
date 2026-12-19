using System.Globalization;
using System.Text;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;

namespace Mars.Application.Reports;

public static class ReportCsv
{
    public const int Limit = 10_000;

    public static (byte[] Content, string Name) Encode(ReportSnapshot report)
    {
        if (report.Rows.Length > Limit)
            throw ReportFilter.Invalid("", "CSV содержит не более 10 000 строк. Сузьте период или фильтры и сформируйте отчёт заново.");
        var result = new StringBuilder(1024);
        var repairs = report.Filter.Kind == ReportKind.Repairs;
        var type = repairs ? "Ремонтные заявки" : "Техническое обслуживание";
        var at = Moment(report.At);
        var from = ReportFilter.Key(report.Filter.From);
        var to = ReportFilter.Key(report.Filter.To);
        var site = report.SiteLabels.IsEmpty ? "Все доступные" : string.Join(", ", report.SiteLabels);
        var equipment = report.EquipmentLabel ?? "Всё доступное";
        Write(result, ["Тип", "Снимок", "С", "По", "Фильтр участков", "Фильтр оборудования",
            "Номер", "Оборудование", "Инвентарный номер", "Участок", "Тема",
            repairs ? "Создано" : "Плановое начало", "Статус", "Назначенный исполнитель", "Срок", "Просрочено",
            ..(repairs ? new[] { "Приоритет", "Код категории", "Категория", "Момент результата", "Повторная неисправность",
                "Повторные открытия" }
                : new[] { "Фактическое начало", "Фактическое окончание", "Ошибочная запись", "Отмечена ошибочной", "Причина" })]);
        foreach (var row in report.Rows)
        {
            var common = new[] { type, at, from, to, site, equipment, row.Number, row.Equipment, row.Inventory,
                row.Site, row.Subject, Moment(row.Date), row.StatusLabel, row.Assignee };
            if (row is RepairReportRow repair)
                Write(result, [..common, Moment(repair.Deadline), Flag(repair.Overdue(report.At)), RepairText.Priority(repair.Priority),
                    repair.CategoryCode, repair.Category, Moment(repair.ResultAt), Flag(repair.Repeated),
                    repair.ReopenCount.ToString(CultureInfo.InvariantCulture)]);
            else
            {
                var task = (MaintenanceReportRow)row;
                Write(result, [..common, Moment(task.Deadline), Flag(task.Overdue(report.At)), Moment(task.StartedAt),
                    Moment(task.FinishedAt), Flag(task.VoidedAt is not null), Moment(task.VoidedAt), task.VoidReason]);
            }
        }
        var output = Encoding.UTF8.GetBytes(result.ToString());
        var bytes = new byte[output.Length + 3];
        bytes[0] = 0xef;
        bytes[1] = 0xbb;
        bytes[2] = 0xbf;
        output.CopyTo(bytes, 3);
        var suffix = Local(report.At).ToString("yyyyMMdd'T'HHmmsszzz", CultureInfo.InvariantCulture).Replace(":", "", StringComparison.Ordinal);
        return (bytes, $"mars-{(repairs ? "repairs" : "maintenance")}_{from}_{to}_{suffix}.csv");
    }

    private static void Write(StringBuilder output, IReadOnlyList<string?> fields)
    {
        for (var index = 0; index < fields.Count; index++)
        {
            if (index != 0) output.Append(';');
            var field = fields[index] ?? "";
            output.Append('"');
            if (DangerousPrefix(field) || field.Length > 1 && field[0] == '0' && field.All(char.IsAsciiDigit)) output.Append('\'');
            foreach (var character in field)
            {
                if (character == '"') output.Append('"');
                output.Append(character is '\r' or '\n' or '\t' || !char.IsControl(character) ? character : '\ufffd');
            }
            output.Append('"');
        }
        output.Append("\r\n");
    }

    private static bool DangerousPrefix(string value)
    {
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value is '=' or '+' or '-' or '@' or '\r' or '\n' or '\t') return true;
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
                continue;
            return false;
        }
        return false;
    }

    private static string Flag(bool value) => value ? "Да" : "Нет";
    private static DateTimeOffset Local(DateTime utc) => TimeZoneInfo.ConvertTime(new DateTimeOffset(utc), EquipmentText.Moscow);
    private static string Moment(DateTime? at) => at is { } utc ? Local(utc).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffffzzz",
        CultureInfo.InvariantCulture) : "";
}
