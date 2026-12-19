using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

internal static class RepairAccess
{
    public static bool CanCreate(AccountAccess account) =>
        account.Role is WorkRoles.SiteMaster or WorkRoles.RepairCoordinator or WorkRoles.Technician;

    public static IQueryable<RepairRequest> VisibleRepairs(this MarsDbContext db, AccountAccess account)
    {
        var siteIds = account.Sites.Select(site => site.Id).ToArray();
        var technician = account.Role == WorkRoles.Technician;
        return db.RepairRequests.AsNoTracking().Where(row => (account.IsGlobal || siteIds.Contains(row.SiteId)) &&
            (!technician || row.AuthorId == account.Id || row.AssigneeId == account.Id));
    }

    public static bool CanHide(AccountAccess account, RepairRequest repair, Attachment attachment) =>
        CanCreate(account) && account.ReadRepair(repair) && repair.AuthorId == account.Id &&
        repair.Status == RepairStatus.New && repair.AssigneeId == null && attachment.UploadedById == account.Id;

    public static EquipmentRegistry.EquipmentProblem Missing() =>
        new("Запись не найдена или недоступна.", status: StatusCodes.Status404NotFound);
}
