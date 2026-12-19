using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

internal static class RepairWorkflowRules
{
    public static bool IsCoordinator(AccountAccess account) => account.Role == WorkRoles.RepairCoordinator;

    internal static bool Author(AccountAccess account, RepairRequest repair) =>
        account.Role is WorkRoles.SiteMaster or WorkRoles.Technician && repair.AuthorId == account.Id;

    internal static bool Worker(AccountAccess account, RepairRequest repair) =>
        IsCoordinator(account) || account.Role == WorkRoles.Technician && repair.AssigneeId == account.Id;

    public static bool CanReplay(AccountAccess account, RepairRequest repair, RepairAction action) =>
        account.ReadRepair(repair) && action switch
        {
            RepairAction.Start or RepairAction.Wait or RepairAction.Resume => Worker(account, repair),
            RepairAction.Description or RepairAction.Cancel => IsCoordinator(account) || Author(account, repair),
            _ => IsCoordinator(account)
        };

    public static bool CanApply(AccountAccess account, RepairRequest repair, RepairAction action, bool hasEpisode)
    {
        if (!CanReplay(account, repair, action)) return false;
        var newRequest = repair.Status == RepairStatus.New;
        return action switch
        {
            RepairAction.Description => newRequest && !hasEpisode && repair.ReopenCount == 0 &&
                (IsCoordinator(account) || repair.AssigneeId is null),
            RepairAction.Cancel => IsCoordinator(account) ? Active(repair) || repair.Status == RepairStatus.Completed : newRequest && repair.AssigneeId is null,
            RepairAction.Start => newRequest,
            RepairAction.Wait => repair.Status == RepairStatus.InProgress,
            RepairAction.Resume => repair.Status == RepairStatus.Waiting,
            _ => Active(repair)
        };
    }

    public static bool Active(RepairRequest repair) => EquipmentQueries.DueRepairs.Contains(repair.Status);

    public static IQueryable<Employee> EligiblePeople(MarsDbContext db, long site) =>
        db.Users.AsNoTracking().Where(employee => employee.IsActive && !employee.TwoFactorEnabled &&
            db.UserSites.Any(link => link.UserId == employee.Id && link.SiteId == site) &&
            db.Sites.Any(area => area.Id == site && area.IsActive) &&
            db.UserRoles.Count(link => link.UserId == employee.Id) == 1 &&
            (from link in db.UserRoles
             join role in db.Roles on link.RoleId equals role.Id
             where link.UserId == employee.Id && (role.Name == WorkRoles.Technician || role.Name == WorkRoles.RepairCoordinator)
             select link).Any());

    public static IQueryable<WorkEvent> Events(MarsDbContext db, long id) =>
        db.WorkEvents.AsNoTracking().Where(item => item.RepairRequestId == id);
}
