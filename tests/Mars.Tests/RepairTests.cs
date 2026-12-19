using Mars.Library.Model;
using Mars.Application.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Mars.Tests;

[TestClass]
public sealed class RepairTests
{
    [TestMethod(DisplayName = "В фильтре заявок остаются только выбранные статусы без повторов")]
    public void RepeatedStatusesAreRemoved()
    {
        var query = new RepairQuery
        {
            Status = [RepairStatus.New, RepairStatus.Waiting, RepairStatus.New]
        };

        query.Normalize();

        CollectionAssert.AreEqual(new[] { RepairStatus.New, RepairStatus.Waiting }, query.Status);
    }
}
