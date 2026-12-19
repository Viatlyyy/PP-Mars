using Mars.Library;
using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Mars.Application.Notifications;

internal sealed record NotificationParent(long SiteId, long? RepairAuthor, long? MaintenanceCreator, long? Assignee,
    RepairStatus? RepairStatus, bool Voided)
{
    internal static async Task<NotificationParent?> ReadAsync(MarsDbContext db, long? repairId, long? taskId,
        CancellationToken ct)
    {
        if (repairId is { } repair)
            return await db.RepairRequests.AsNoTracking().Where(row => row.Id == repair)
                .Select(row => new NotificationParent(row.SiteId, row.AuthorId, null, row.AssigneeId, row.Status, false))
                .SingleOrDefaultAsync(ct);
        if (taskId is { } task)
            return await db.MaintenanceTasks.AsNoTracking().Where(row => row.Id == task)
                .Select(row => new NotificationParent(row.SiteId, null, row.CreatedById, row.AssigneeId, null, row.VoidedAt != null))
                .SingleOrDefaultAsync(ct);
        return null;
    }
}

internal static class NotificationRecipients
{
    internal const string AccountTables = """
        FROM mars.users u
        JOIN mars.user_roles membership ON membership.user_id = u.id
        JOIN mars.roles role ON role.id = membership.role_id
        """;

    internal const string CurrentAccess = """
        WHERE u.is_active AND NOT u.two_factor_enabled AND nullif(u.security_stamp, '') IS NOT NULL
          AND role.name IN ('Administrator','Manager','SiteMaster','RepairCoordinator','Technician')
          AND NOT EXISTS (SELECT FROM mars.user_roles other WHERE other.user_id = u.id AND other.role_id <> role.id)
          AND (role.name = 'Administrator' OR EXISTS (
               SELECT FROM mars.user_sites access JOIN mars.sites site ON site.id = access.site_id AND site.is_active
               WHERE access.user_id = u.id AND access.site_id = parent.site_id))
          AND (role.name <> 'Technician' OR u.id = parent.assignee_id OR u.id = parent.author_id)
        """;

    internal static Task<long[]> ResolveAsync(MarsDbContext db, NotificationParent parent, long[] candidates,
        bool includeCoordinators, long? except, CancellationToken ct)
    {
        if (parent.Voided || candidates.Length == 0 && !includeCoordinators)
            return Task.FromResult(Array.Empty<long>());
        const string statement = "SELECT u.id AS \"Value\" " + AccountTables + " " + """
            CROSS JOIN (SELECT @site AS site_id, @assignee AS assignee_id, @author AS author_id) parent
            """ + " " + CurrentAccess + " " + """
            AND u.id IS DISTINCT FROM @except
            AND (u.id = ANY(@candidates) OR @coordinators AND role.name = 'RepairCoordinator')
            ORDER BY u.id
            """;
        return db.Database.SqlQueryRaw<long>(statement,
            new NpgsqlParameter("site", parent.SiteId), NullableId("assignee", parent.Assignee),
            NullableId("author", parent.RepairAuthor), NullableId("except", except),
            new NpgsqlParameter("candidates", candidates), new NpgsqlParameter("coordinators", includeCoordinators))
            .ToArrayAsync(ct);
    }

    private static NpgsqlParameter NullableId(string name, long? id) =>
        new(name, NpgsqlDbType.Bigint) { Value = id.HasValue ? id.Value : DBNull.Value };
}
