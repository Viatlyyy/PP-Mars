using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

internal static class RepairFocus
{
    public static bool CanAccept(AccountAccess account) => account.Role is
        WorkRoles.SiteMaster or WorkRoles.RepairCoordinator or WorkRoles.Technician;

    public static IQueryable<RepairRequest> Attention(IQueryable<RepairRequest> rows, DateTime at)
    {
        var old = at > DateTime.MinValue.AddDays(1) ? at.AddDays(-1) : DateTime.MinValue;
        return rows.Where(row => EquipmentRegistry.EquipmentQueries.DueRepairs.Contains(row.Status) &&
            (row.DeadlineAt < at || row.Status == RepairStatus.New && row.AssigneeId == null && row.CreatedAt < old || row.Priority == RepairPriority.High));
    }
    public static IOrderedQueryable<RepairRequest> OrderAttention(IQueryable<RepairRequest> rows, DateTime at)
    {
        var old = at > DateTime.MinValue.AddDays(1) ? at.AddDays(-1) : DateTime.MinValue;
        return rows.OrderBy(row => row.DeadlineAt < at ? 0 : row.Status == RepairStatus.New && row.AssigneeId == null && row.CreatedAt < old ? 1 : 2)
            .ThenBy(row => row.DeadlineAt == null).ThenBy(row => row.DeadlineAt).ThenBy(row => row.CreatedAt).ThenBy(row => row.Id);
    }
    public static IQueryable<RepairRequest> Submitted(MarsDbContext db, IQueryable<RepairRequest> rows)
    {
        var events = db.WorkEvents.AsNoTracking();
        return rows.Where(row => row.Status == RepairStatus.Completed && events.Any(result =>
            result.RepairRequestId == row.Id && result.Kind == WorkEventKind.ResultSubmitted && result.EpisodeOrdinal != null &&
            events.Any(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted && start.EpisodeOrdinal == result.EpisodeOrdinal) &&
            !events.Any(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted && start.EpisodeOrdinal > result.EpisodeOrdinal) &&
            events.Count(other => other.RepairRequestId == row.Id && other.EpisodeOrdinal == result.EpisodeOrdinal && other.Kind == WorkEventKind.ResultSubmitted) == 1 &&
            events.Count(finish => finish.RepairRequestId == row.Id && finish.EpisodeOrdinal == result.EpisodeOrdinal && finish.Kind == WorkEventKind.EpisodeFinished) == 1 &&
            events.Any(finish => finish.RepairRequestId == row.Id && finish.EpisodeOrdinal == result.EpisodeOrdinal && finish.Kind == WorkEventKind.EpisodeFinished &&
                finish.OccurredAt == result.OccurredAt && EF.Functions.JsonContains(finish.NewValues!, "{\"outcome\":\"Submitted\"}")) &&
            !events.Any(decision => decision.RepairRequestId == row.Id && decision.EpisodeOrdinal == result.EpisodeOrdinal && decision.Kind == WorkEventKind.Acceptance)));
    }
    public static IQueryable<RepairRequest> Acceptance(MarsDbContext db, IQueryable<RepairRequest> rows, AccountAccess account)
    {
        if (!CanAccept(account)) return rows.Where(_ => false);
        return Submitted(db, rows.Where(row => account.Role == WorkRoles.RepairCoordinator || row.AuthorId == account.Id))
            .Where(row => !db.WorkEvents.Any(person => person.RepairRequestId == row.Id && person.Kind == WorkEventKind.Participant && person.SubjectUserId == account.Id &&
                person.EpisodeOrdinal == db.WorkEvents.Where(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted).Max(start => start.EpisodeOrdinal)));
    }
    public static IOrderedQueryable<RepairRequest> OrderAcceptance(MarsDbContext db, IQueryable<RepairRequest> rows) =>
        rows.OrderBy(row => db.WorkEvents.Where(result => result.RepairRequestId == row.Id && result.Kind == WorkEventKind.ResultSubmitted &&
            result.EpisodeOrdinal == db.WorkEvents.Where(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted).Max(start => start.EpisodeOrdinal))
            .Select(result => (DateTime?)result.OccurredAt).Max()).ThenBy(row => row.Id);
}
