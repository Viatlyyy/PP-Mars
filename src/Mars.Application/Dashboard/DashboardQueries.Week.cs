using Mars.Application.Auth;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Dashboard;

public sealed partial class DashboardQueries
{
    private IQueryable<string> Week(AccountAccess account, DateTime at)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(at, EquipmentText.Moscow));
        var first = today.AddDays(-6);
        var start = RepairDates.StartUtc(first);
        var scope = account.Sites.Select(site => site.Id).ToArray();
        var technician = account.Role == Mars.Library.Model.WorkRoles.Technician;
        return db.Database.SqlQuery<string>($"""
            SELECT jsonb_agg(jsonb_build_object('Date', day.value, 'Created', coalesce(created.total, 0),
                'Completed', coalesce(completed.total, 0)) ORDER BY day.value)::text AS "Value"
            FROM (SELECT {first}::date + offsets.i AS value FROM generate_series(0, 6) offsets(i)) day
            LEFT JOIN (
                SELECT (r.created_at AT TIME ZONE 'Europe/Moscow')::date AS local_day, count(*) AS total
                FROM mars.repair_requests r
                WHERE r.created_at BETWEEN {start} AND {at}
                    AND ({account.IsGlobal} OR r.site_id = ANY({scope}))
                    AND (NOT {technician} OR r.author_id = {account.Id} OR r.assignee_id = {account.Id})
                GROUP BY 1
            ) created ON created.local_day = day.value
            LEFT JOIN (
                WITH transitions AS MATERIALIZED (
                    SELECT e.id, e.repair_request_id, e.episode_ordinal, e.occurred_at
                    FROM mars.work_events e JOIN mars.repair_requests r ON r.id = e.repair_request_id
                    WHERE e.kind = 'StatusChanged' AND e.new_values->>'status' = 'Completed'
                        AND e.previous_values->>'status' IN ('InProgress', 'Waiting') AND e.occurred_at BETWEEN {start} AND {at}
                        AND ({account.IsGlobal} OR r.site_id = ANY({scope}))
                        AND (NOT {technician} OR r.author_id = {account.Id} OR r.assignee_id = {account.Id})
                ), verified AS (
                    SELECT DISTINCT ON (e.repair_request_id, e.episode_ordinal) e.occurred_at
                    FROM transitions e
                    WHERE EXISTS (
                        SELECT FROM mars.work_events result
                        JOIN mars.work_events finish ON finish.repair_request_id = result.repair_request_id
                            AND finish.kind = 'EpisodeFinished' AND finish.episode_ordinal = result.episode_ordinal
                            AND finish.occurred_at = result.occurred_at AND finish.new_values->>'outcome' = 'Submitted'
                        JOIN mars.work_events start ON start.repair_request_id = result.repair_request_id
                            AND start.kind = 'EpisodeStarted' AND start.episode_ordinal = result.episode_ordinal
                            AND start.occurred_at <= result.occurred_at
                        WHERE result.repair_request_id = e.repair_request_id AND result.kind = 'ResultSubmitted'
                            AND result.episode_ordinal = e.episode_ordinal AND result.occurred_at <= e.occurred_at
                    )
                    ORDER BY e.repair_request_id, e.episode_ordinal, e.occurred_at, e.id
                )
                SELECT (occurred_at AT TIME ZONE 'Europe/Moscow')::date AS local_day, count(*) AS total
                FROM verified GROUP BY 1
            ) completed ON completed.local_day = day.value
            """);
    }
}
