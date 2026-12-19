using System.Collections.Immutable;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Reports;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Mars.Tests;

[TestClass]
public sealed class ReportCsvTests
{
    private static readonly DateTime At = new(2026, 12, 18, 9, 0, 0, DateTimeKind.Utc);

    [TestMethod(DisplayName = "Одна закрытая заявка из двух даёт 50 % выполнения")]
    public void HalfOfRepairsAreDone()
    {
        var closed = Row(1, "Ремонт привода", RepairStatus.Closed);
        var open = Row(2, "Замена насоса", RepairStatus.New);

        var result = ReportCounts.Measure([closed, open], At);

        Assert.AreEqual(1, result.Open);
        Assert.AreEqual(1, result.Done);
        Assert.AreEqual(50m, result.DoneShare);
    }

    [TestMethod(DisplayName = "Ожидание детали не отменяет просрочку, закрытая заявка в неё не входит")]
    public void OnlyOpenRepairsCanBeOverdue()
    {
        var yesterday = At.AddDays(-1);
        var waiting = Row(1, "Ожидание насоса", RepairStatus.Waiting, yesterday);
        var closed = Row(2, "Замена ремня", RepairStatus.Closed, yesterday);

        Assert.IsTrue(waiting.Overdue(At));
        Assert.IsFalse(closed.Overdue(At));
    }

    [TestMethod(DisplayName = "В CSV можно выгрузить 10 000 заявок, но нельзя 10 001")]
    public void CsvRespectsRowLimit()
    {
        var rows = Enumerable.Range(1, 10_000).Select(id => Row(id, "Техническая заявка")).ToImmutableArray();
        Assert.IsNotEmpty(ReportCsv.Encode(Snapshot(rows)).Content);
        Assert.ThrowsExactly<EquipmentProblem>(() => ReportCsv.Encode(Snapshot(rows.Add(Row(10_001, "За пределом")))));
    }

    private static RepairReportRow Row(int id, string subject, RepairStatus status = RepairStatus.New,
        DateTime? deadline = null) =>
        new(id, 1, "Станок", "ШЛ-0214", 1, "Цех № 1", subject, At.AddDays(-2), null,
            $"МР-{id}", status, RepairPriority.Medium, deadline, "OTHER", "Прочее",
            status == RepairStatus.Closed ? At.AddDays(-1) : null, false, 0);

    private static ReportSnapshot Snapshot(ImmutableArray<RepairReportRow> rows)
    {
        var filter = new ReportFilter(ReportKind.Repairs, new(2026, 12, 1), new(2026, 12, 31), [], null);
        return ReportSnapshot.Create(Guid.NewGuid(), 1, "scope", "stamp", filter, At, [.. rows], [], null);
    }
}
