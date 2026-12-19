using Mars.Library;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Notifications;

public sealed record NotificationItem(long Id, string Kind, string Message, string Href, DateTime CreatedAt, DateTime? ReadAt);
public sealed record NotificationSummary(long UnreadCount, IReadOnlyList<NotificationItem> Items);

public sealed class NotificationInbox(MarsDbContext db, EquipmentTransactions transactions)
{
    private const string Visible = """
        WITH visible AS (
            SELECT n.id, n.kind, n.repair_request_id, n.maintenance_task_id, n.created_at, n.read_at
            FROM mars.notifications n
            LEFT JOIN mars.repair_requests r ON r.id = n.repair_request_id
            LEFT JOIN mars.maintenance_tasks m ON m.id = n.maintenance_task_id
            WHERE n.recipient_id = @recipient
              AND ((r.id IS NOT NULL AND n.kind = ANY(@repair_kinds)
                    AND (@global OR r.site_id = ANY(@sites))
                    AND (NOT @technician OR r.author_id = @recipient OR r.assignee_id = @recipient))
                OR (m.id IS NOT NULL AND m.voided_at IS NULL AND n.kind = ANY(@maintenance_kinds)
                    AND (@global OR m.site_id = ANY(@sites))
                    AND (NOT @technician OR m.assignee_id = @recipient)))
              AND (n.kind NOT IN ('RepairComment', 'MaintenanceComment') OR EXISTS (
                    SELECT FROM mars.work_events source
                    WHERE source.kind = 'Comment'
                      AND ((source.repair_request_id = r.id AND r.id IS NOT NULL
                            AND n.event_key = 'v1:repair:event:' || source.id::text)
                        OR (source.maintenance_task_id = m.id AND m.id IS NOT NULL
                            AND n.event_key = 'v1:maintenance:event:' || source.id::text))
                      AND NOT EXISTS (
                          SELECT FROM mars.work_events hidden
                          WHERE hidden.related_event_id = source.id AND hidden.kind = 'CommentHidden'
                            AND (hidden.repair_request_id = source.repair_request_id
                                 OR hidden.maintenance_task_id = source.maintenance_task_id))
              ))
        )
        """;

    public Task<NotificationSummary> ReadAsync(EquipmentActor actor, CancellationToken ct, PathString pathBase = default) =>
        transactions.RunAsync(actor, fresh => ReadAsync(fresh.Account, pathBase.ToUriComponent(), ct), ct, write: false);

    public Task<long> MarkAsync(EquipmentActor actor, long? id, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            if (id is { } single)
            {
                var args = Parameters(fresh.Account).Append(new NpgsqlParameter("id", single)).ToArray();
                var exists = (await db.Database.SqlQueryRaw<bool>(Visible + """
                    , target AS (SELECT id FROM visible WHERE id = @id)
                    , marked AS (
                        UPDATE mars.notifications n SET read_at = greatest(n.created_at, statement_timestamp())
                        FROM target WHERE n.id = target.id AND n.read_at IS NULL RETURNING n.id
                    )
                    SELECT EXISTS (SELECT FROM target) AS "Value"
                    """, args).ToArrayAsync(ct)).Single();
                if (!exists) throw EquipmentTransactions.Missing();
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync(Visible + """
                    UPDATE mars.notifications n SET read_at = greatest(n.created_at, statement_timestamp())
                    FROM visible WHERE n.id = visible.id AND visible.read_at IS NULL AND n.read_at IS NULL
                    """, Parameters(fresh.Account), ct);
            }

            return (await db.Database.SqlQueryRaw<long>(Visible + """
                SELECT count(*) AS "Value" FROM visible WHERE read_at IS NULL
                """, Parameters(fresh.Account)).ToArrayAsync(ct)).Single();
        }, ct, write: false);

    private async Task<NotificationSummary> ReadAsync(AccountAccess account, string basePath, CancellationToken ct)
    {
        var feed = await db.Database.SqlQueryRaw<InboxRow>(Visible + """
            , recent AS (
                SELECT * FROM visible ORDER BY created_at DESC, id DESC LIMIT 20
            ), unread AS (
                SELECT count(*) AS total FROM visible WHERE read_at IS NULL
            )
            SELECT unread.total AS "UnreadCount", recent.id AS "Id", recent.kind AS "Kind",
                recent.repair_request_id AS "RepairId", recent.maintenance_task_id AS "TaskId",
                recent.created_at AS "CreatedAt", recent.read_at AS "ReadAt"
            FROM unread LEFT JOIN recent ON true ORDER BY recent.created_at DESC, recent.id DESC
            """, Parameters(account)).ToArrayAsync(ct);
        var items = feed.Where(row => row.Id.HasValue).Select(row => new NotificationItem(row.Id!.Value, row.Kind!,
            NotificationProtocol.Message(Enum.Parse<NotificationKind>(row.Kind!)),
            row.RepairId.HasValue ? FormattableString.Invariant($"{basePath}/requests/{row.RepairId}") :
                FormattableString.Invariant($"{basePath}/maintenance/{row.TaskId}"), row.CreatedAt!.Value, row.ReadAt)).ToArray();
        return new(feed[0].UnreadCount, items);
    }

    private static object[] Parameters(AccountAccess account) =>
    [
        new NpgsqlParameter("recipient", account.Id), new NpgsqlParameter("global", account.IsGlobal),
        new NpgsqlParameter("technician", account.Role == Mars.Library.Model.WorkRoles.Technician),
        new NpgsqlParameter("sites", account.Sites.Select(site => site.Id).ToArray()),
        new NpgsqlParameter("repair_kinds", NotificationProtocol.RepairKinds),
        new NpgsqlParameter("maintenance_kinds", NotificationProtocol.MaintenanceKinds)
    ];

    private sealed class InboxRow
    {
        public long UnreadCount { get; set; }
        public long? Id { get; set; }
        public string? Kind { get; set; }
        public long? RepairId { get; set; }
        public long? TaskId { get; set; }
        public DateTime? CreatedAt { get; set; }
        public DateTime? ReadAt { get; set; }
    }
}
