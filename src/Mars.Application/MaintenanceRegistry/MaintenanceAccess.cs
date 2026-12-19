using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

internal static class MaintenanceAccess
{
    internal static readonly MaintenanceStatus[] OpenStatuses =
        [MaintenanceStatus.Scheduled, MaintenanceStatus.InProgress];

    public static IQueryable<MaintenanceTask> VisibleMaintenance(this MarsDbContext db, AccountAccess account,
        bool includeVoided = false)
    {
        var siteIds = account.Sites.Select(site => site.Id).ToArray();
        var technician = account.Role == WorkRoles.Technician;
        return db.MaintenanceTasks.AsNoTracking().Where(task =>
            (includeVoided || task.VoidedAt == null) &&
            (account.IsGlobal || siteIds.Contains(task.SiteId)) &&
            (!technician || task.AssigneeId == account.Id));
    }

    public static bool CanPlan(AccountAccess account) => account.Role == WorkRoles.RepairCoordinator;

    public static bool CanExecute(AccountAccess account, MaintenanceTask task) =>
        account.ReadMaintenance(task) &&
        (CanPlan(account) || account.Role == WorkRoles.Technician && task.AssigneeId == account.Id);

    public static bool CanVoid(AccountAccess account) => account.Role == WorkRoles.Administrator;
}
