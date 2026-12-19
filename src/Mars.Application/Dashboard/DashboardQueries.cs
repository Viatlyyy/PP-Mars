using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Dashboard;

public sealed partial class DashboardQueries(MarsDbContext db, EquipmentTransactions transactions, TimeProvider clock,
    ILogger<DashboardQueries>? logger = null)
{
    public Task<DashboardPage> ReadAsync(EquipmentActor actor, DashboardQuery query, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var at = clock.GetUtcNow();
            query.Normalize(at);
            var now = at.UtcDateTime;
            var visible = db.VisibleRepairs(fresh.Account);
            var month = visible.Where(row => row.CreatedAt >= query.StartUtc && row.CreatedAt < query.EndUtc);
            var attention = Project(RepairFocus.OrderAttention(RepairFocus.Attention(visible, now), now).Take(10), fresh, now);
            var acceptance = Project(RepairFocus.OrderAcceptance(db, RepairFocus.Acceptance(db, visible, fresh.Account)).Take(5), fresh, now);
            var submitted = RepairFocus.Submitted(db, visible);
            var maintenance = NearestMaintenance(fresh.Account, now);
            var week = Week(fresh.Account, now);
            var snapshot = await db.Users.AsNoTracking().Where(user => user.Id == fresh.Account.Id).AsSingleQuery()
                .Select(user => new
                {
                    New = month.Count(row => row.Status == RepairStatus.New),
                    InProgress = month.Count(row => row.Status == RepairStatus.InProgress),
                    Overdue = month.Count(row => EquipmentQueries.DueRepairs.Contains(row.Status) && row.DeadlineAt < now),
                    Completed = month.Count(row => row.Status == RepairStatus.Completed || row.Status == RepairStatus.Closed),
                    Total = month.Count(), Attention = attention.ToArray(), Acceptance = acceptance.ToArray(),
                    Maintenance = maintenance.ToArray(), Week = week.FirstOrDefault(),
                    IncompleteResults = visible.Count(row => row.Status == RepairStatus.Completed &&
                        !submitted.Any(valid => valid.Id == row.Id))
                }).TagWith("Dashboard: one consistent statement").SingleAsync(ct);
            if (snapshot.IncompleteResults > 0)
                logger?.LogWarning("В доступной области обзора исключены из приёмки заявки с неполной историей результата: {Count}.",
                    snapshot.IncompleteResults);
            return new DashboardPage(query, at,
                new(snapshot.New, snapshot.InProgress, snapshot.Overdue, snapshot.Completed, snapshot.Total),
                snapshot.Attention, snapshot.Acceptance, RepairAccess.CanCreate(fresh.Account), RepairFocus.CanAccept(fresh.Account))
            {
                Maintenance = snapshot.Maintenance.OrderBy(item => item.PlannedStartAt).ThenBy(item => item.Id)
                    .Select(item => new DashboardMaintenanceRow(item.Id, item.Title,
                        item.EquipmentName ?? SnapshotText(item.EquipmentSnapshot, "equipment_name"),
                        item.InventoryNumber ?? SnapshotText(item.EquipmentSnapshot, "inventory_number"),
                        item.EquipmentId, item.Assignee, item.PlannedStartAt, item.Status, item.IsOverdue)).ToArray(),
                CanPlanMaintenance = MaintenanceAccess.CanPlan(fresh.Account),
                Week = JsonSerializer.Deserialize<DashboardDay[]>(snapshot.Week!) ?? []
            };
        }, ct, write: false);

    private IQueryable<MaintenanceCandidate> NearestMaintenance(Mars.Application.Auth.AccountAccess account, DateTime now)
    {
        var siteIds = account.Sites.Select(site => (long?)site.Id).ToArray();
        var machines = db.Equipment.AsNoTracking().Where(machine =>
            account.IsGlobal || machine.Mode == EquipmentMode.Working && siteIds.Contains(machine.SiteId));
        var created = db.WorkEvents.Where(entry => entry.Kind == WorkEventKind.Created && entry.NewValues != null);
        return db.VisibleMaintenance(account).Where(task => MaintenanceAccess.OpenStatuses.Contains(task.Status))
            .OrderBy(task => task.PlannedStartAt).ThenBy(task => task.Id).Take(3)
            .Select(task => new MaintenanceCandidate(task.Id, task.Title,
                machines.Where(machine => machine.Id == task.EquipmentId).Select(machine => machine.Name).FirstOrDefault(),
                machines.Where(machine => machine.Id == task.EquipmentId).Select(machine => machine.InventoryNumber).FirstOrDefault(),
                created.Where(entry => entry.MaintenanceTaskId == task.Id).OrderBy(entry => entry.OccurredAt).ThenBy(entry => entry.Id)
                    .Select(entry => entry.NewValues).FirstOrDefault(),
                task.EquipmentId, db.Users.Where(user => user.Id == task.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
                task.PlannedStartAt, task.Status, task.PlannedEndAt < now));
    }

    private static string? SnapshotText(JsonElement? snapshot, string name) =>
        snapshot is { ValueKind: JsonValueKind.Object } source && source.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private sealed record MaintenanceCandidate(long Id, string Title, string? EquipmentName, string? InventoryNumber,
        JsonElement? EquipmentSnapshot, long EquipmentId, string? Assignee, DateTime PlannedStartAt,
        MaintenanceStatus Status, bool IsOverdue);

    private IQueryable<DashboardRow> Project(IQueryable<RepairRequest> rows, EquipmentActor actor, DateTime now)
    {
        var account = actor.Account;
        var sites = account.Sites.Select(site => (long?)site.Id).ToArray();
        var old = now > DateTime.MinValue.AddDays(1) ? now.AddDays(-1) : DateTime.MinValue;
        return rows.Select(row => new DashboardRow(row.Id, row.Number, row.Subject, row.EquipmentId, row.EquipmentName,
            row.InventoryNumber, db.Sites.Where(site => site.Id == row.SiteId).Select(site => site.Name).First(),
            row.Priority, row.Status, db.Users.Where(user => user.Id == row.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
            row.CreatedAt, row.DeadlineAt,
            db.WorkEvents.Where(result => result.RepairRequestId == row.Id && result.Kind == WorkEventKind.ResultSubmitted &&
                result.EpisodeOrdinal == db.WorkEvents.Where(start => start.RepairRequestId == row.Id && start.Kind == WorkEventKind.EpisodeStarted).Max(start => start.EpisodeOrdinal))
                .Select(result => (DateTime?)result.OccurredAt).Max(),
            row.DeadlineAt < now ? 0 : row.Status == RepairStatus.New && row.AssigneeId == null && row.CreatedAt < old ? 1 : 2,
            EquipmentQueries.DueRepairs.Contains(row.Status) && row.DeadlineAt < now,
            row.Status == RepairStatus.New && row.AssigneeId == null && row.CreatedAt < old,
            EquipmentQueries.DueRepairs.Contains(row.Status) && row.Priority == RepairPriority.High,
            db.Equipment.Any(machine => machine.Id == row.EquipmentId && machine.Mode == EquipmentMode.Working &&
                (account.IsGlobal || sites.Contains(machine.SiteId)))));
    }
}
