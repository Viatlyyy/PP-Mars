using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Mars.Library;
using Mars.Library.Model;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Auth;

public sealed record AccessibleSite(long Id, string Name);

public sealed record AccountAccess(
    long Id, string FullName, string? Stamp, bool MustChangePassword, string Role, AccessibleSite[] Sites)
{
    public bool IsGlobal => Role == WorkRoles.Administrator;
    public bool Includes(long? siteId) => IsGlobal || Sites.Any(site => site.Id == siteId);
    public string RoleName => Role switch
    {
        WorkRoles.SiteMaster => "Мастер участка",
        WorkRoles.RepairCoordinator => "Ответственный за ремонт",
        WorkRoles.Technician => "Исполнитель",
        WorkRoles.Manager => "Руководитель",
        WorkRoles.Administrator => "Администратор",
        _ => throw new InvalidOperationException("Unknown role.")
    };

    public string ScopeFingerprint()
    {
        var scope = Role + ":" + string.Join(",", Sites.Select(site => site.Id.ToString(CultureInfo.InvariantCulture)));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
    }

    public ClaimsPrincipal Principal() => new(new ClaimsIdentity(
        [new(ClaimTypes.NameIdentifier, Id.ToString(CultureInfo.InvariantCulture)),
         new(ClaimTypes.Name, FullName), new(ClaimTypes.Role, Role)],
        IdentityConstants.ApplicationScheme));
}

public sealed class CurrentAccount
{
    public AccountAccess? Value { get; internal set; }
}

public sealed class AccountAccessReader(MarsDbContext db)
{
    public async Task<AccountAccess?> ReadAsync(long id, CancellationToken cancellation)
    {
        var account = await db.Users.AsNoTracking().Where(user => user.Id == id && user.IsActive && !user.TwoFactorEnabled)
            .Select(user => new
            {
                user.Id, user.FullName, user.SecurityStamp, user.MustChangePassword,
                Roles = (from membership in db.UserRoles
                         join role in db.Roles on membership.RoleId equals role.Id
                         where membership.UserId == user.Id
                         select role.Name).ToArray(),
                Sites = (from membership in db.UserSites
                         join site in db.Sites on membership.SiteId equals site.Id
                         where membership.UserId == user.Id && site.IsActive
                         orderby site.Id
                         select new AccessibleSite(site.Id, site.Name)).ToArray()
            })
            .SingleOrDefaultAsync(cancellation);

        if (account is not { Roles: [var role], SecurityStamp: { Length: > 0 } } ||
            role is not (WorkRoles.Administrator or WorkRoles.SiteMaster or WorkRoles.RepairCoordinator or
                WorkRoles.Technician or WorkRoles.Manager) ||
            (role != WorkRoles.Administrator && account.Sites.Length == 0))
            return null;

        return new(account.Id, account.FullName, account.SecurityStamp, account.MustChangePassword, role,
            role == WorkRoles.Administrator ? [] : account.Sites);
    }
}

public static class MarsPolicies
{
    public const string ManageAccounts = nameof(ManageAccounts);
    public const string CreateRepairRequest = nameof(CreateRepairRequest);
    public const string ReadReports = nameof(ReadReports);

    public static void Configure(AuthorizationOptions options)
    {
        options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
        options.AddPolicy(ManageAccounts, policy => policy.RequireRole(WorkRoles.Administrator));
        options.AddPolicy(CreateRepairRequest, policy => policy.RequireRole(
            WorkRoles.SiteMaster, WorkRoles.RepairCoordinator, WorkRoles.Technician));
        options.AddPolicy(ReadReports, policy => policy.RequireRole(
            WorkRoles.RepairCoordinator, WorkRoles.Manager, WorkRoles.Administrator));
    }
}

public static class ResourceAccess
{
    public static bool ReadEquipment(this AccountAccess account, Equipment equipment) =>
        account.Includes(equipment.SiteId);

    public static bool ReadRepair(this AccountAccess account, RepairRequest repair) =>
        account.Includes(repair.SiteId) &&
        (account.Role != WorkRoles.Technician ||
         repair.AuthorId == account.Id || repair.AssigneeId == account.Id);

    public static bool ReadMaintenance(this AccountAccess account, MaintenanceTask task) =>
        account.Includes(task.SiteId) &&
        (account.Role != WorkRoles.Technician || task.AssigneeId == account.Id);

    public static bool MayPerformRepair(this AccountAccess account, RepairRequest repair) =>
        account.Includes(repair.SiteId) &&
        (account.Role == WorkRoles.RepairCoordinator ||
         (account.Role == WorkRoles.Technician && repair.AssigneeId == account.Id));
}
