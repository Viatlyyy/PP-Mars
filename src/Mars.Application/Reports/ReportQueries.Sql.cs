using Mars.Library.Model;

namespace Mars.Application.Reports;

public sealed partial class ReportQueries
{
    private static FormattableString RepairSql(DateTime? at, DateTime start, DateTime end, bool all,
        long[] sites, long machine, bool global, long[] scope) => $"""
        WITH bounds AS (
            SELECT coalesce({at}::timestamptz, statement_timestamp()) AS at, {start}::timestamptz AS starts
        ), selected AS MATERIALIZED (
            SELECT r.id, r.number, r.equipment_id, r.equipment_name, r.inventory_number, r.site_id,
                r.subject, r.created_at, r.status, r.priority, r.deadline_at, r.reopen_count,
                r.fault_category_id, site.name AS site_name, assignee.full_name AS assignee,
                coalesce(c.code, 'UNDEFINED') AS category_code, coalesce(c.name, 'Не определена') AS category_name
            FROM mars.repair_requests r
            CROSS JOIN bounds b
            JOIN mars.sites site ON site.id = r.site_id
            LEFT JOIN mars.users assignee ON assignee.id = r.assignee_id
            LEFT JOIN mars.fault_categories c ON c.id = r.fault_category_id
                AND r.category_confirmed_by_id IS NOT NULL AND c.code <> 'UNDEFINED'
            WHERE r.created_at >= b.starts AND r.created_at < {end} AND r.created_at <= b.at
                AND ({all} OR r.site_id = ANY({sites})) AND ({machine} = 0 OR r.equipment_id = {machine})
        ), relevant AS (
            SELECT DISTINCT equipment_id, fault_category_id FROM selected
            WHERE category_code NOT IN ('UNDEFINED', 'OTHER') AND status <> 'Cancelled'
        ), predecessor AS MATERIALIZED (
            SELECT p.id, p.equipment_id, p.fault_category_id, p.created_at
            FROM mars.repair_requests p JOIN relevant r
                ON p.equipment_id = r.equipment_id AND p.fault_category_id = r.fault_category_id
            WHERE p.status = 'Closed' AND p.category_confirmed_by_id IS NOT NULL
              AND ({global} OR p.site_id = ANY({scope}))
        ), result_targets AS (
            SELECT id, status, created_at FROM selected WHERE status IN ('Closed', 'Completed')
            UNION
            SELECT id, 'Closed', created_at FROM predecessor
        ), valid_results AS MATERIALIZED (
            SELECT target.id, result.occurred_at AS result_at
            FROM result_targets target CROSS JOIN bounds b
            JOIN LATERAL (
                SELECT e.episode_ordinal, e.occurred_at FROM mars.work_events e
                WHERE e.repair_request_id = target.id AND e.kind = 'EpisodeStarted'
                ORDER BY e.episode_ordinal DESC, e.id DESC LIMIT 1
            ) episode ON episode.occurred_at BETWEEN target.created_at AND b.at
            JOIN mars.work_events result ON result.repair_request_id = target.id AND result.kind = 'ResultSubmitted'
                AND result.episode_ordinal = episode.episode_ordinal AND result.occurred_at BETWEEN episode.occurred_at AND b.at
            JOIN mars.work_events finish ON finish.repair_request_id = target.id AND finish.kind = 'EpisodeFinished'
                AND finish.episode_ordinal = result.episode_ordinal AND finish.occurred_at = result.occurred_at
                AND finish.new_values->>'outcome' = 'Submitted'
            LEFT JOIN mars.work_events decision ON decision.repair_request_id = target.id AND decision.kind = 'Acceptance'
                AND decision.episode_ordinal = result.episode_ordinal
            WHERE (target.status = 'Closed' AND decision.related_event_id = result.id
                    AND decision.new_values->>'decision' = 'Accepted' AND decision.occurred_at BETWEEN result.occurred_at AND b.at)
                OR (target.status = 'Completed' AND decision.id IS NULL)
        ), timeline AS (
            SELECT r.id, r.equipment_id, r.fault_category_id, r.created_at AS instant, 0 AS result
            FROM selected r WHERE r.status <> 'Cancelled' AND r.category_code NOT IN ('UNDEFINED', 'OTHER')
            UNION ALL
            SELECT p.id, p.equipment_id, p.fault_category_id, v.result_at, 1
            FROM predecessor p JOIN valid_results v ON v.id = p.id AND v.result_at >= p.created_at
        ), prior AS (
            SELECT id, result, max(instant) FILTER (WHERE result = 1) OVER (
                PARTITION BY equipment_id, fault_category_id
                ORDER BY instant, result, id ROWS UNBOUNDED PRECEDING
            ) AS closest
            FROM timeline
        )
        SELECT b.at AS "At", s.id AS "Id", s.equipment_id AS "EquipmentId", s.equipment_name AS "Equipment",
            s.inventory_number AS "Inventory", s.site_id AS "SiteId", s.site_name AS "Site", s.subject AS "Subject",
            s.created_at AS "Date", s.assignee AS "Assignee", s.number AS "Number", s.status AS "Status", s.priority AS "Priority",
            s.deadline_at AS "Deadline", s.category_code AS "CategoryCode", s.category_name AS "Category",
            CASE WHEN v.result_at >= s.created_at THEN v.result_at END AS "ResultAt", c.id IS NOT NULL AS "Repeated",
            s.reopen_count AS "ReopenCount", NULL::timestamptz AS "StartedAt", NULL::timestamptz AS "FinishedAt",
            NULL::timestamptz AS "VoidedAt", NULL::text AS "VoidReason"
        FROM bounds b LEFT JOIN selected s ON true
        LEFT JOIN valid_results v ON v.id = s.id
        LEFT JOIN prior c ON c.id = s.id AND c.result = 0 AND c.closest >= s.created_at - interval '720 hours'
        ORDER BY s.created_at DESC, s.id DESC
        """;

    private static FormattableString MaintenanceSql(DateTime? at, DateTime start, DateTime end, bool all,
        long[] sites, long machine) => $"""
        WITH moment AS (SELECT coalesce({at}::timestamptz, statement_timestamp()) AS at)
        SELECT b.at AS "At", m.id AS "Id", m.equipment_id AS "EquipmentId",
            coalesce(creation.equipment, 'Оборудование №' || m.equipment_id) AS "Equipment",
            creation.inventory AS "Inventory", m.site_id AS "SiteId", s.name AS "Site", m.title AS "Subject",
            m.planned_start_at AS "Date", u.full_name AS "Assignee", NULL::text AS "Number", m.status AS "Status",
            NULL::text AS "Priority", m.planned_end_at AS "Deadline", NULL::text AS "CategoryCode",
            NULL::text AS "Category", NULL::timestamptz AS "ResultAt", false AS "Repeated", 0 AS "ReopenCount",
            m.started_at AS "StartedAt", m.finished_at AS "FinishedAt", m.voided_at AS "VoidedAt", m.void_reason AS "VoidReason"
        FROM moment b LEFT JOIN mars.maintenance_tasks m ON m.planned_start_at >= {start} AND m.planned_start_at < {end}
            AND m.created_at <= b.at AND ({all} OR m.site_id = ANY({sites})) AND ({machine} = 0 OR m.equipment_id = {machine})
        LEFT JOIN mars.sites s ON s.id = m.site_id
        LEFT JOIN mars.users u ON u.id = m.assignee_id
        LEFT JOIN LATERAL (
            SELECT e.new_values->>'equipment_name' AS equipment, e.new_values->>'inventory_number' AS inventory
            FROM mars.work_events e WHERE e.maintenance_task_id = m.id AND e.kind = 'Created'
            ORDER BY e.occurred_at, e.id LIMIT 1
        ) creation ON true
        ORDER BY m.planned_start_at DESC, m.id DESC
        """;

    private static FormattableString RepairMachines(bool all, long[] sites, long id, string pattern, int skip, int take) => $"""
        SELECT options.id AS "Id", options.label AS "Label", options.inventory AS "Inventory"
        FROM (
            SELECT DISTINCT ON (r.equipment_id) r.equipment_id AS id, r.equipment_name AS label, r.inventory_number AS inventory
            FROM mars.repair_requests r
            WHERE ({all} OR r.site_id = ANY({sites})) AND ({id} = 0 OR r.equipment_id = {id}) AND
                  (r.equipment_name COLLATE pg_catalog."und-x-icu" ILIKE {pattern} ESCAPE E'\\' OR
                   r.inventory_number COLLATE pg_catalog."und-x-icu" ILIKE {pattern} ESCAPE E'\\')
            ORDER BY r.equipment_id, r.created_at DESC, r.id DESC
        ) options ORDER BY options.label, options.inventory, options.id LIMIT {take} OFFSET {skip}
        """;

    private static FormattableString MaintenanceMachines(bool all, long[] sites, long id, string pattern, int skip, int take) => $"""
        SELECT options.id AS "Id", options.label AS "Label", options.inventory AS "Inventory"
        FROM (
            SELECT DISTINCT ON (m.equipment_id) m.equipment_id AS id,
                coalesce(creation.label, 'Оборудование №' || m.equipment_id) AS label, creation.inventory
            FROM mars.maintenance_tasks m
            LEFT JOIN LATERAL (
                SELECT e.new_values->>'equipment_name' AS label, e.new_values->>'inventory_number' AS inventory
                FROM mars.work_events e WHERE e.maintenance_task_id = m.id AND e.kind = 'Created'
                ORDER BY e.occurred_at, e.id LIMIT 1
            ) creation ON true
            WHERE ({all} OR m.site_id = ANY({sites})) AND ({id} = 0 OR m.equipment_id = {id}) AND
                (coalesce(creation.label, 'Оборудование №' || m.equipment_id) COLLATE pg_catalog."und-x-icu"
                    ILIKE {pattern} ESCAPE E'\\' OR creation.inventory COLLATE pg_catalog."und-x-icu" ILIKE {pattern} ESCAPE E'\\')
            ORDER BY m.equipment_id, m.created_at DESC, m.id DESC
        ) options ORDER BY options.label, options.inventory, options.id LIMIT {take} OFFSET {skip}
        """;

    private sealed class ReportProjection
    {
        public DateTime At { get; set; }
        public long? Id { get; set; }
        public long? EquipmentId { get; set; }
        public string? Equipment { get; set; }
        public string? Inventory { get; set; }
        public long? SiteId { get; set; }
        public string? Site { get; set; }
        public string? Subject { get; set; }
        public DateTime? Date { get; set; }
        public string? Assignee { get; set; }
        public string? Number { get; set; }
        public string? Status { get; set; }
        public string? Priority { get; set; }
        public DateTime? Deadline { get; set; }
        public string? CategoryCode { get; set; }
        public string? Category { get; set; }
        public DateTime? ResultAt { get; set; }
        public bool Repeated { get; set; }
        public int? ReopenCount { get; set; }
        public DateTime? StartedAt { get; set; }
        public DateTime? FinishedAt { get; set; }
        public DateTime? VoidedAt { get; set; }
        public string? VoidReason { get; set; }

        public ReportRow Project(long id, ReportKind kind) => kind == ReportKind.Repairs
            ? new RepairReportRow(id, EquipmentId!.Value, Equipment!, Inventory, SiteId!.Value, Site!, Subject!, Date!.Value,
                Assignee, Number!, Enum.Parse<RepairStatus>(Status!), Enum.Parse<RepairPriority>(Priority!), Deadline,
                CategoryCode!, Category!, ResultAt, Repeated, ReopenCount!.Value)
            : new MaintenanceReportRow(id, EquipmentId!.Value, Equipment!, Inventory, SiteId!.Value, Site!, Subject!, Date!.Value,
                Assignee, Enum.Parse<MaintenanceStatus>(Status!), Deadline!.Value, StartedAt, FinishedAt, VoidedAt, VoidReason);
    }
}
