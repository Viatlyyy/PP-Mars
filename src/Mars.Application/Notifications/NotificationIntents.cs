using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Notifications;

internal static class NotificationIntents
{
    internal static async Task CaptureAsync(MarsDbContext db, long actorId, CancellationToken ct)
    {
        var candidates = db.ChangeTracker.Entries<WorkEvent>().Select(entry => entry.Entity)
            .Where(entry => entry.ActorId == actorId && NotificationProtocol.Classify(entry).HasValue).ToArray();
        if (candidates.Length == 0)
            return;

        await db.SaveChangesAsync(ct);
        var ids = candidates.Select(entry => entry.Id).ToArray();
        var sources = await db.WorkEvents.FromSql($"""
            SELECT event.* FROM mars.work_events event
            WHERE event.id = ANY({ids}) AND event.db_transaction = pg_current_xact_id()::text
            """).AsNoTracking().OrderBy(row => row.Id).ToArrayAsync(ct);
        foreach (var source in sources)
        {
            var kind = NotificationProtocol.Classify(source);
            var parent = await NotificationParent.ReadAsync(db, source.RepairRequestId, source.MaintenanceTaskId, ct);
            if (kind is null || parent is null || parent.Voided)
                continue;

            var (people, coordinators) = await CandidatesAsync(db, source, parent, kind.Value, ct);
            var recipients = await NotificationRecipients.ResolveAsync(db, parent, people, coordinators, source.ActorId, ct);
            if (recipients.Length == 0)
                continue;

            db.WorkEvents.Add(new WorkEvent
            {
                Kind = WorkEventKind.NotificationRequested, RepairRequestId = source.RepairRequestId,
                MaintenanceTaskId = source.MaintenanceTaskId, RelatedEventId = source.Id, ActorId = source.ActorId,
                ActorName = source.ActorName, OccurredAt = source.OccurredAt, CorrelationId = source.CorrelationId,
                NewValues = JsonSerializer.SerializeToElement(new IntentData(1, source.Id, kind.ToString()!,
                    NotificationProtocol.SourceKey(source), recipients, source.OccurredAt), NotificationProtocol.Json)
            });
        }
    }

    private static async Task<(long[] People, bool Coordinators)> CandidatesAsync(MarsDbContext db, WorkEvent source,
        NotificationParent parent, NotificationKind kind, CancellationToken ct)
    {
        switch (kind)
        {
            case NotificationKind.RepairCreated:
                return ([], true);
            case NotificationKind.RepairAssigned:
            case NotificationKind.MaintenanceAssigned:
                return (Ids(NotificationProtocol.Number(source.NewValues, "assignee_id"),
                    NotificationProtocol.Number(source.PreviousValues, "assignee_id")), false);
            case NotificationKind.RepairDeadlineChanged:
            case NotificationKind.MaintenancePlanChanged:
                return (Ids(parent.Assignee), false);
            case NotificationKind.RepairResultSubmitted:
                return parent.RepairStatus == RepairStatus.Completed ? (Ids(parent.RepairAuthor), false) : ([], false);
            case NotificationKind.RepairReturned:
                var previous = await db.WorkEvents.AsNoTracking().Where(row => row.Id == source.RelatedEventId &&
                        row.RepairRequestId == source.RepairRequestId && row.Kind == WorkEventKind.ResultSubmitted)
                    .Select(row => new { row.SubjectUserId, row.Details }).SingleOrDefaultAsync(ct);
                return (Ids(previous?.SubjectUserId ?? NotificationProtocol.Number(previous?.Details, "assigned_id")), true);
            case NotificationKind.RepairComment:
                var events = db.WorkEvents.AsNoTracking().Where(row => row.RepairRequestId == source.RepairRequestId);
                var episode = parent.RepairStatus is RepairStatus.InProgress or RepairStatus.Waiting or RepairStatus.Completed
                    ? await events.Where(row => row.Kind == WorkEventKind.EpisodeStarted).MaxAsync(row => row.EpisodeOrdinal, ct) : null;
                var participants = episode.HasValue
                    ? await events.Where(row => row.Kind == WorkEventKind.Participant && row.EpisodeOrdinal == episode &&
                            row.SubjectUserId != null).Select(row => row.SubjectUserId!.Value).ToArrayAsync(ct) : [];
                return ([.. Ids(parent.Assignee, parent.RepairAuthor), .. participants], true);
            case NotificationKind.MaintenanceComment:
                return (Ids(parent.Assignee, parent.MaintenanceCreator), true);
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private static long[] Ids(params long?[] values) => values.OfType<long>().ToArray();
}
