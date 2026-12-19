using Mars.Data.Model;
using Microsoft.EntityFrameworkCore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace Mars.Data.Tests;

[TestClass]
public sealed class RepairModelTests
{
    [TestMethod(DisplayName = "Для заявки нужно выбрать оборудование, которое затем нельзя удалить")]
    public void RepairRequiresEquipment()
    {
        using var db = CreateContext();
        var repair = db.Model.FindEntityType(typeof(RepairRequest))!;
        var link = repair.GetForeignKeys().Single(key => key.PrincipalEntityType.ClrType == typeof(Equipment));

        Assert.IsTrue(link.IsRequired);
        Assert.AreEqual(DeleteBehavior.Restrict, link.DeleteBehavior);
    }

    [TestMethod(DisplayName = "При сохранении заявки учитывается версия записи")]
    public void RepairUsesVersionCheck()
    {
        using var db = CreateContext();
        var repair = db.Model.FindEntityType(typeof(RepairRequest))!;
        var version = repair.FindProperty(nameof(RepairRequest.Version))!;

        Assert.IsTrue(version.IsConcurrencyToken);
        Assert.AreEqual("xmin", version.GetColumnName());
    }

    private static MarsDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<MarsDbContext>().UseNpgsql().Options;
        return new MarsDbContext(options);
    }
}
