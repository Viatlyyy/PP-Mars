using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed record MaintenanceRepairOption(long Id, string Number, string Subject, RepairStatus Status);
public sealed record MaintenanceRepairOptions(IReadOnlyList<MaintenanceRepairOption> Items, int Page, bool HasNext,
    MaintenanceRepairOption? Candidate = null);

public static class MaintenanceIssueRepairs
{
    public static Task<Dictionary<long, MaintenanceRepairOption>> VisibleLinksAsync(MarsDbContext db,
        AccountAccess account, long equipmentId, long[] repairIds, CancellationToken ct) =>
        repairIds.Length == 0 ? Task.FromResult(new Dictionary<long, MaintenanceRepairOption>()) :
            Project(db.VisibleRepairs(account).Where(repair => repair.EquipmentId == equipmentId && repairIds.Contains(repair.Id)))
                .ToDictionaryAsync(repair => repair.Id, ct);

    internal static async Task<HashSet<long>> LockEligibleAsync(MarsDbContext db, AccountAccess account,
        MaintenanceTask task, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var visible = await db.VisibleRepairs(account).Where(row => row.EquipmentId == task.EquipmentId &&
            ids.Contains(row.Id)).Select(row => row.Id).ToArrayAsync(ct);
        if (visible.Length == 0) return [];
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM mars.repair_requests WHERE id = ANY({visible}) ORDER BY id FOR SHARE", ct);
        var eligible = await Eligible(db, account, task).Where(row => visible.Contains(row.Id))
            .Select(row => row.Id).ToArrayAsync(ct);
        return eligible.ToHashSet();
    }

    internal static IQueryable<RepairRequest> Eligible(MarsDbContext db, AccountAccess account, MaintenanceTask task)
    {
        var candidates = db.VisibleRepairs(account).Where(row => row.EquipmentId == task.EquipmentId);
        if (task.StartedAt is not { } started)
            return candidates.Where(_ => false);
        var events = db.WorkEvents.AsNoTracking();
        return candidates.Where(row => row.Status == RepairStatus.New || row.Status == RepairStatus.InProgress ||
            row.Status == RepairStatus.Waiting || (row.Status == RepairStatus.Completed || row.Status == RepairStatus.Closed) &&
            events.Any(result => result.RepairRequestId == row.Id && result.Kind == WorkEventKind.ResultSubmitted &&
                result.EpisodeOrdinal != null && result.OccurredAt >= started &&
                events.Any(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted &&
                    start.EpisodeOrdinal == result.EpisodeOrdinal && start.OccurredAt <= result.OccurredAt) &&
                !events.Any(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted &&
                    start.EpisodeOrdinal > result.EpisodeOrdinal) &&
                events.Count(item => item.RepairRequestId == row.Id && item.EpisodeOrdinal == result.EpisodeOrdinal &&
                    item.Kind == WorkEventKind.ResultSubmitted) == 1 &&
                events.Count(item => item.RepairRequestId == row.Id && item.EpisodeOrdinal == result.EpisodeOrdinal &&
                    item.Kind == WorkEventKind.EpisodeFinished) == 1 &&
                events.Any(finish => finish.RepairRequestId == row.Id && finish.EpisodeOrdinal == result.EpisodeOrdinal &&
                    finish.Kind == WorkEventKind.EpisodeFinished && finish.OccurredAt == result.OccurredAt &&
                    EF.Functions.JsonContains(finish.NewValues!, "{\"outcome\":\"Submitted\"}")) &&
                (row.Status == RepairStatus.Completed
                    ? !events.Any(decision => decision.RepairRequestId == row.Id &&
                        decision.EpisodeOrdinal == result.EpisodeOrdinal && decision.Kind == WorkEventKind.Acceptance)
                    : events.Count(decision => decision.RepairRequestId == row.Id &&
                          decision.EpisodeOrdinal == result.EpisodeOrdinal && decision.Kind == WorkEventKind.Acceptance) == 1 &&
                      events.Any(decision => decision.RepairRequestId == row.Id && decision.EpisodeOrdinal == result.EpisodeOrdinal &&
                          decision.Kind == WorkEventKind.Acceptance && decision.RelatedEventId == result.Id &&
                          decision.OccurredAt >= result.OccurredAt &&
                          EF.Functions.JsonContains(decision.NewValues!, "{\"decision\":\"Accepted\"}")))));
    }

    internal static IQueryable<MaintenanceRepairOption> Project(IQueryable<RepairRequest> source) =>
        source.Select(row => new MaintenanceRepairOption(row.Id, row.Number, row.Subject, row.Status));
}
