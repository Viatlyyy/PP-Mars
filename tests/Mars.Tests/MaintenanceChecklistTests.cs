using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Mars.Tests;

[TestClass]
public sealed class MaintenanceChecklistTests
{
    [TestMethod(DisplayName = "Чек-лист ТО не может быть пустым")]
    public void EmptyChecklistIsRejected()
    {
        var error = Assert.ThrowsExactly<EquipmentProblem>(() => MaintenanceChecklist.New([], false));

        Assert.AreEqual("Items", error.Field);
    }

    [TestMethod(DisplayName = "Повтор пункта ТО требует подтверждения")]
    public void DuplicateRequiresConfirmation()
    {
        Assert.ThrowsExactly<EquipmentProblem>(() => MaintenanceChecklist.New(["  Осмотр ", "осмотр"], false));
        var entries = MaintenanceChecklist.New(["  Осмотр ", "Осмотр"], true);
        CollectionAssert.AreEqual(new[] { 1, 2 }, entries.Select(item => item.Position).ToArray());
        Assert.AreEqual("Осмотр", entries[0].Description);
    }
}
