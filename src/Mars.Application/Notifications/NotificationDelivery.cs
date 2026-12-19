using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Notifications;

public sealed record NotificationBatchResult(int PendingSample, TimeSpan? OldestPendingAge, int Dispatched,
    int SkippedRecipients, int Quarantined, int Failed, int OverdueCreated);

public sealed class NotificationDelivery(MarsDbContext db, AccountTransactions transactions, NotificationOverdue overdue,
    NotificationBackoff backoff, TimeProvider time, ILogger<NotificationDelivery> log)
{
    private IQueryable<WorkEvent> Pending() => db.WorkEvents.AsNoTracking().Where(intent =>
        intent.Kind == WorkEventKind.NotificationRequested && !db.WorkEvents.Any(marker =>
            marker.RelatedEventId == intent.Id && (marker.Kind == WorkEventKind.NotificationDispatched ||
                marker.Kind == WorkEventKind.NotificationQuarantined)));

    internal async Task<(long Count, TimeSpan? OldestAge)> ReadBacklogAsync(CancellationToken ct)
    {
        var backlog = await Pending().GroupBy(_ => 1)
            .Select(group => new { Count = group.LongCount(), Oldest = group.Min(row => row.OccurredAt) })
            .SingleOrDefaultAsync(ct);
        return backlog == null ? (0L, null) : (backlog.Count, Age(backlog.Oldest));
    }

    public async Task<NotificationBatchResult> RunOneBatchAsync(int batchSize, CancellationToken ct)
    {
        var size = Math.Clamp(batchSize, 1, 100);
        var deferred = backoff.DeferredIds();
        var pending = await Pending().Where(row => !deferred.Contains(row.Id)).OrderBy(row => row.Id).Take(size)
            .Select(row => new { row.Id, row.CorrelationId, row.OccurredAt }).ToArrayAsync(ct);
        var processed = 0;
        var skipped = 0;
        var quarantined = 0;
        var failures = 0;
        foreach (var candidate in pending)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await transactions.RunAsync(() => DeliverAsync(candidate.Id, ct), ct);
                if (result?.QuarantineCode is { } code)
                {
                    quarantined++;
                    log.LogError("Notification intent {IntentId}, correlation {Correlation}, quarantined ({Code})",
                        candidate.Id, candidate.CorrelationId, code);
                }
                else if (result != null) processed++;
                skipped += result?.Skipped ?? 0;
            }
            catch (Exception error) when (!ct.IsCancellationRequested && error.GetBaseException() is NpgsqlException)
            {
                failures++;
                backoff.Defer(candidate.Id);
                var sqlState = (error.GetBaseException() as NpgsqlException)?.SqlState;
                log.LogWarning("Notification intent {IntentId}, correlation {Correlation}, deferred ({SqlState})",
                    candidate.Id, candidate.CorrelationId, sqlState);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        var overdueCreated = await overdue.RunAsync(size, ct);
        var age = pending.Length == 0 ? (TimeSpan?)null : Age(pending[0].OccurredAt);
        return new(pending.Length, age, processed, skipped, quarantined, failures, overdueCreated);
    }

    private TimeSpan Age(DateTime occurredAt) =>
        TimeSpan.FromTicks(Math.Max(0, (time.GetUtcNow().UtcDateTime - occurredAt).Ticks));

    private async Task<DeliveryResult?> DeliverAsync(long id, CancellationToken ct)
    {
        if (!await LockWorkerAsync(db, ct)) return null;
        var intent = await Pending().SingleOrDefaultAsync(row => row.Id == id, ct);
        if (intent == null) return null;
        await LockParentAsync(db, intent.RepairRequestId, intent.MaintenanceTaskId, ct);
        var source = await db.WorkEvents.AsNoTracking().SingleOrDefaultAsync(row => row.Id == intent.RelatedEventId, ct);
        if (source == null || !NotificationProtocol.TryDecode(intent, source, out var data, out var kind))
            return Quarantine(intent, "invalid_intent");

        var parent = await NotificationParent.ReadAsync(db, intent.RepairRequestId, intent.MaintenanceTaskId, ct);
        var hidden = NotificationProtocol.IsComment(kind) && await db.WorkEvents.AsNoTracking().AnyAsync(row =>
            row.Kind == WorkEventKind.CommentHidden && row.RelatedEventId == source.Id, ct);
        var recipients = parent == null || hidden ? [] : await NotificationRecipients.ResolveAsync(db, parent,
            data.RecipientIds, includeCoordinators: false, except: null, ct);
        var hasCollision = recipients.Length > 0 && await db.Notifications.AsNoTracking().AnyAsync(row =>
            recipients.Contains(row.RecipientId) && row.EventKey == data.EventKey &&
            (row.RepairRequestId != source.RepairRequestId || row.MaintenanceTaskId != source.MaintenanceTaskId ||
                row.Kind != data.NotificationKind), ct);
        if (hasCollision) return Quarantine(intent, "inconsistent_event_key");

        var inserted = await InsertAsync(db, recipients, data.EventKey, kind, source.RepairRequestId,
            source.MaintenanceTaskId, data.EventAt, ct);
        var skipped = data.RecipientIds.Length - recipients.Length;
        AddMarker(intent, WorkEventKind.NotificationDispatched,
            new { version = 1, inserted, duplicates = recipients.Length - inserted, skipped });
        return new(null, skipped);
    }

    private DeliveryResult Quarantine(WorkEvent intent, string code)
    {
        AddMarker(intent, WorkEventKind.NotificationQuarantined, new { version = 1, code });
        return new(code, 0);
    }

    private void AddMarker(WorkEvent intent, string kind, object details)
    {
        var now = time.GetUtcNow().UtcDateTime;
        db.WorkEvents.Add(new WorkEvent
        {
            Kind = kind, RepairRequestId = intent.RepairRequestId, MaintenanceTaskId = intent.MaintenanceTaskId,
            EquipmentId = intent.EquipmentId, RelatedEventId = intent.Id, CorrelationId = intent.CorrelationId,
            OccurredAt = now >= intent.OccurredAt ? now : intent.OccurredAt,
            NewValues = JsonSerializer.SerializeToElement(details)
        });
    }

    internal static async Task<bool> LockWorkerAsync(MarsDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '2s'", ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared(9969, 5)", ct);
        return await db.Database.SqlQueryRaw<bool>("SELECT pg_try_advisory_xact_lock(9969, 10) AS \"Value\"").SingleAsync(ct);
    }

    internal static Task LockParentAsync(MarsDbContext db, long? repairId, long? taskId, CancellationToken ct) =>
        repairId is { } repair
            ? db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.repair_requests WHERE id = {repair} FOR NO KEY UPDATE NOWAIT", ct)
            : taskId is { } task
                ? db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.maintenance_tasks WHERE id = {task} FOR NO KEY UPDATE NOWAIT", ct)
                : Task.CompletedTask;

    internal static Task<int> InsertAsync(MarsDbContext db, long[] recipients, string eventKey, NotificationKind kind,
        long? repairId, long? taskId, DateTime at, CancellationToken ct) => recipients.Length == 0 ? Task.FromResult(0) :
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO mars.notifications(recipient_id, event_key, kind, repair_request_id, maintenance_task_id, message, created_at)
            SELECT person, {eventKey}, {kind.ToString()}, {repairId}, {taskId}, {NotificationProtocol.Message(kind)}, {at}
            FROM unnest({recipients}) AS recipient(person)
            ON CONFLICT (recipient_id, event_key) DO NOTHING
            """, ct);

    private sealed record DeliveryResult(string? QuarantineCode, int Skipped);
}
