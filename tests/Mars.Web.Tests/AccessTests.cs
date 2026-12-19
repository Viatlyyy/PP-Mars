using System.ComponentModel.DataAnnotations;
using Mars.Data.Model;
using Mars.Web.Auth;
using Mars.Web.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[assembly: DoNotParallelize]

namespace Mars.Web.Tests;

[TestClass]
public sealed class AccessTests
{
    [TestMethod(DisplayName = "Лишние пробелы по краям логина удаляются")]
    public void LoginIsTrimmed()
    {
        var form = new LoginInput { Login = "  master  " };

        Assert.AreEqual("master", form.Login);
    }

    [TestMethod(DisplayName = "Форма входа отклоняет пустой пароль")]
    public void PasswordIsRequired()
    {
        var form = new LoginInput { Login = "master", Password = "" };
        var errors = new List<ValidationResult>();

        Validator.TryValidateObject(form, new ValidationContext(form), errors, true);

        Assert.IsTrue(errors.Any(error => error.MemberNames.Contains(nameof(form.Password))));
    }

    [TestMethod(DisplayName = "Мастер видит оборудование только своего участка")]
    public void MasterSeesOwnSiteOnly()
    {
        var master = new AccountAccess(1, "Мастер", null, false, WorkRoles.SiteMaster, [new(1, "Цех № 1")]);
        var own = new Equipment { Name = "Станок", SiteId = 1 };
        var other = new Equipment { Name = "Печь", SiteId = 2 };

        Assert.IsTrue(master.ReadEquipment(own));
        Assert.IsFalse(master.ReadEquipment(other));
    }

    [TestMethod(DisplayName = "После переназначения прежний исполнитель не может выполнять ремонт")]
    public void ReassignmentChangesWhoCanRepair()
    {
        var worker = new AccountAccess(2, "Исполнитель", null, false, WorkRoles.Technician, [new(1, "Цех № 1")]);
        var repair = new RepairRequest
        {
            SiteId = 1, AuthorId = 1, AssigneeId = 2,
            EquipmentName = "Станок", InventoryNumber = "ШЛ-0214",
            Subject = "Шум привода", Description = "При запуске слышен стук в приводе."
        };

        Assert.IsTrue(worker.MayPerformRepair(repair));
        repair.AssigneeId = 3;
        Assert.IsFalse(worker.MayPerformRepair(repair));
    }
}
