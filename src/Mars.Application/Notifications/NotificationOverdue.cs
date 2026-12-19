using Mars.Library;
using Mars.Application.Auth;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Notifications;

public sealed class NotificationOverdue(MarsDbContext db, AccountTransactions transactions, TimeProvider time,
    NotificationOverdueScan scan, ILogger<NotificationOverdue> log)
{
    private const string RepairParents = """
        SELECT r.id, r.site_id, r.assignee_id, r.author_id,
            'v1:repair:' || r.id::text || ':deadline:' || r.deadline_revision::text AS event_key, false AS legacy
        FROM mars.repair_requests r
        WHERE r.status IN ('New','InProgress','Waiting') AND r.deadline_at < @at AND r.deadline_revision > 0
        """;

    private const string MaintenanceParents = """
        SELECT m.id, m.site_id, m.assignee_id, NULL::bigint AS author_id,
            'v1:maintenance:' || m.id::text || ':plan:' || CASE WHEN plan.effective_end = m.planned_end_at THEN plan.id::text
                ELSE 'legacy:' || to_char(m.planned_end_at AT TIME ZONE 'UTC', 'YYYYMMDD"T"HH24MISS.US"Z"') END AS event_key,
            plan.effective_end IS DISTINCT FROM m.planned_end_at AS legacy
        FROM mars.maintenance_tasks m
        LEFT JOIN LATERAL (
            SELECT event.id, max(ends.effective_end) FILTER (WHERE ends.next) AS effective_end
            FROM mars.work_events event
            CROSS JOIN LATERAL (
                SELECT changes.next,
                    CASE WHEN change_data.end_at ~ '^[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]T' AND
                        change_data.end_at ~ '(Z|[+-][0-9][0-9](:[0-9][0-9])?)$' AND
                        pg_input_is_valid(change_data.end_at, 'timestamp with time zone')
                        THEN change_data.end_at::timestamptz
                    WHEN change_data.start_at ~ '^[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]T' AND
                        change_data.start_at ~ '(Z|[+-][0-9][0-9](:[0-9][0-9])?)$' AND
                        pg_input_is_valid(change_data.start_at, 'timestamp with time zone') AND
                        length(change_data.minutes) BETWEEN 1 AND 5 AND change_data.minutes ~ '^[0-9]+$'
                        THEN change_data.start_at::timestamptz + make_interval(mins => change_data.minutes::int)
                    END AS effective_end
                FROM (VALUES (true, event.new_values), (false, event.previous_values)) changes(next, facts)
                CROSS JOIN LATERAL (
                    SELECT facts ->> 'planned_end_at' AS end_at, facts ->> 'planned_start_at' AS start_at,
                        facts ->> 'planned_minutes' AS minutes
                ) change_data
            ) ends
            WHERE event.maintenance_task_id = m.id AND event.kind IN ('Created','PlanChanged')
            GROUP BY event.id, event.kind, event.occurred_at
            HAVING count(ends.effective_end) FILTER (WHERE ends.next) = 1 AND
                (event.kind = 'Created' OR (count(ends.effective_end) FILTER (WHERE NOT ends.next) = 1 AND
                    min(ends.effective_end) <> max(ends.effective_end)))
            ORDER BY (event.kind = 'PlanChanged') DESC, event.occurred_at DESC, event.id DESC
            LIMIT 1
        ) plan ON true
        WHERE m.voided_at IS NULL AND m.status IN ('Scheduled','InProgress') AND m.planned_end_at < @at
        """;

    private const string PendingRecipient = "SELECT u.id " + NotificationRecipients.AccountTables + " " +
        NotificationRecipients.CurrentAccess + " " + """
        AND (role.name = 'RepairCoordinator' OR u.id = parent.assignee_id)
        AND NOT EXISTS (SELECT FROM mars.notifications n WHERE n.recipient_id = u.id AND n.event_key = parent.event_key)
        """;

    internal async Task<int> RunAsync(int size, CancellationToken ct)
    {
        if (!scan.TryEnter()) return 0;
        try
        {
            var maintenanceFirst = scan.MaintenanceFirst;
            scan.MaintenanceFirst = !maintenanceFirst;
            var at = time.GetUtcNow().UtcDateTime;
            var inserted = await ScanAsync(maintenanceFirst, size, at, ct);
            return inserted + await ScanAsync(!maintenanceFirst, size, at, ct);
        }
        finally
        {
            scan.Exit();
        }
    }

    private async Task<int> ScanAsync(bool maintenance, int size, DateTime at, CancellationToken ct)
    {
        var cursor = maintenance ? scan.Maintenance : scan.Repairs;
        if (cursor.After == 0)
        {
            var table = maintenance ? "mars.maintenance_tasks" : "mars.repair_requests";
            var highWater = "SELECT coalesce(max(id), 0) AS \"Value\" FROM " + table;
            cursor.Through = await db.Database.SqlQueryRaw<long>(highWater).SingleAsync(ct);
        }

        var parents = maintenance ? MaintenanceParents : RepairParents;
        var statement = "SELECT parent.id AS \"Value\" FROM (" + parents + ") parent " +
            "WHERE parent.id > @after AND parent.id <= @through AND EXISTS (" +
            PendingRecipient + ") ORDER BY parent.id LIMIT @size";
        var ids = await db.Database.SqlQueryRaw<long>(statement, new NpgsqlParameter("at", at),
            new NpgsqlParameter("after", cursor.After), new NpgsqlParameter("through", cursor.Through),
            new NpgsqlParameter("size", size)).ToArrayAsync(ct);

        var inserted = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            cursor.After = id;
            try
            {
                inserted += await transactions.RunAsync(() => CreateAsync(maintenance, id, ct), ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error.GetBaseException() is NpgsqlException failure)
            {
                log.LogWarning("Overdue scan deferred for {ObjectType} {ObjectId} ({SqlState})",
                    maintenance ? "Maintenance" : "Repair", id, failure.SqlState);
            }
        }
        if (ids.Length < size || cursor.After == cursor.Through)
            cursor.After = 0;
        return inserted;
    }

    private async Task<int> CreateAsync(bool maintenance, long id, CancellationToken ct)
    {
        if (!await NotificationDelivery.LockWorkerAsync(db, ct)) return 0;
        await NotificationDelivery.LockParentAsync(db, maintenance ? null : id, maintenance ? id : null, ct);
        var parents = maintenance ? MaintenanceParents : RepairParents;
        var detectedAt = time.GetUtcNow().UtcDateTime;
        var statement = """
            SELECT parent.event_key AS "EventKey", wanted.id AS "RecipientId", parent.legacy AS "Legacy" FROM (
            """ + parents + ") parent CROSS JOIN LATERAL (" + PendingRecipient + ") wanted WHERE parent.id = @id";
        var matches = await db.Database.SqlQueryRaw<OverdueRecipient>(statement,
            new NpgsqlParameter("at", detectedAt), new NpgsqlParameter("id", id)).ToArrayAsync(ct);
        if (matches.Length == 0) return 0;
        if (matches[0].Legacy)
            log.LogInformation("Legacy plan revision derived from stored planned end for maintenance {TaskId}", id);
        return await NotificationDelivery.InsertAsync(db, matches.Select(match => match.RecipientId).ToArray(), matches[0].EventKey,
            maintenance ? NotificationKind.MaintenanceOverdue : NotificationKind.RepairOverdue,
            maintenance ? null : id, maintenance ? id : null, detectedAt, ct);
    }

    private sealed class OverdueRecipient
    {
        public required string EventKey { get; set; }
        public long RecipientId { get; set; }
        public bool Legacy { get; set; }
    }
}

public sealed class NotificationOverdueScan
{
    private int running;

    internal Cursor Repairs { get; } = new();
    internal Cursor Maintenance { get; } = new();
    internal bool MaintenanceFirst { get; set; }

    internal bool TryEnter() => Interlocked.CompareExchange(ref running, 1, 0) == 0;

    internal void Exit() => Volatile.Write(ref running, 0);

    internal sealed class Cursor
    {
        internal long After { get; set; }
        internal long Through { get; set; }
    }
}
