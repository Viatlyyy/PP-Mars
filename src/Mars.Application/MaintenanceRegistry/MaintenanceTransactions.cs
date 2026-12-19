using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenanceTransactions(MarsDbContext db, EquipmentTransactions transactions,
    RequestCorrelation correlation)
{
    public Task<T> RunAsync<T>(EquipmentActor actor, Func<EquipmentActor, Task<T>> command, CancellationToken ct) =>
        transactions.RunAsync(actor, command, ct, write: false);

    public async Task<MaintenanceTask> LockTaskAsync(EquipmentActor actor, long id, CancellationToken ct,
        bool includeVoided = false)
    {
        var visible = db.VisibleMaintenance(actor.Account, includeVoided).Where(task => task.Id == id);
        if (!await visible.AnyAsync(ct))
            throw EquipmentTransactions.Missing();

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM mars.maintenance_tasks WHERE id = {id} FOR NO KEY UPDATE", ct);
        if (db.MaintenanceTasks.Local.FirstOrDefault(task => task.Id == id) is { } tracked)
            db.Entry(tracked).State = EntityState.Detached;

        return await visible.AsTracking().SingleOrDefaultAsync(ct) ?? throw EquipmentTransactions.Missing();
    }

    public WorkEvent Event(EquipmentActor actor, long taskId, string kind, object? previous = null,
        object? next = null, string? reason = null, string? details = null, long? subjectUserId = null,
        long? relatedEventId = null)
    {
        var entry = new WorkEvent
        {
            MaintenanceTaskId = taskId, Kind = kind, ActorId = actor.Account.Id, ActorName = actor.Account.FullName,
            CorrelationId = correlation.Id, PreviousValues = Serialize(previous), NewValues = Serialize(next),
            Reason = reason, SubjectUserId = subjectUserId, RelatedEventId = relatedEventId, Details = Serialize(details)
        };
        db.WorkEvents.Add(entry);
        return entry;
    }

    private static JsonElement? Serialize(object? data) =>
        data is null ? null : JsonSerializer.SerializeToElement(data);
}
