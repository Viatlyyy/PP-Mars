using System.Security.Cryptography;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.Notifications;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.EquipmentRegistry;

public sealed record EquipmentActor(AccountAccess Account, string SessionKey, long Started);

public sealed class EquipmentProblem(string message, string field = "", int status = StatusCodes.Status422UnprocessableEntity)
    : Exception(message)
{
    public string Field { get; } = field;
    public int Status { get; } = status;
}

public sealed class EquipmentTransactions(MarsDbContext db, CurrentAccount current, AccountAccessReader access,
    AccountSessions sessions, AccountTransactions transactions, TimeProvider time, RequestCorrelation correlation)
{
    public async Task<EquipmentActor?> ReadActorAsync(HttpContext context)
    {
        var ticket = await context.AuthenticateAsync(IdentityConstants.ApplicationScheme);
        return current.Value is { MustChangePassword: false } account && ticket.Properties?.GetString("session") is { } key &&
            AccountSessions.Parse(ticket.Properties.GetString("started"), out var started)
            ? new(account, key, started) : null;
    }

    public async Task<T> RunAsync<T>(EquipmentActor actor, Func<EquipmentActor, Task<T>> work,
        CancellationToken cancellation, bool write = true)
    {
        try
        {
            return await transactions.RunAsync(async () =>
            {
                await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock_shared(9969, 5)", cancellation);
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM mars.users WHERE id = {actor.Account.Id} FOR SHARE", cancellation);
                var fresh = await access.ReadAsync(actor.Account.Id, cancellation);
                if (fresh is not { MustChangePassword: false } || fresh.Stamp != actor.Account.Stamp ||
                    fresh.ScopeFingerprint() != actor.Account.ScopeFingerprint() ||
                    !await sessions.ValidateAsync(fresh.Id, actor.SessionKey, actor.Started,
                        time.GetUtcNow(), false, cancellation))
                    throw new EquipmentProblem("Сеанс завершён. Войдите снова.", status: StatusCodes.Status401Unauthorized);
                if (write && !EquipmentAccess.CanEdit(fresh))
                    throw Denied();
                var result = await work(actor with { Account = fresh });
                await NotificationIntents.CaptureAsync(db, fresh.Id, cancellation);
                return result;
            }, cancellation);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw Conflict();
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: { } constraint } &&
            constraint.Equals("IX_equipment_normalized_inventory_number", StringComparison.OrdinalIgnoreCase))
        {
            throw new EquipmentProblem("Этот инвентарный номер уже закреплён за оборудованием.", "InventoryNumber");
        }
    }

    public async Task<Equipment> LockEquipmentAsync(EquipmentActor actor, long id, uint? version,
        CancellationToken cancellation, bool write = true)
    {
        var scope = actor.Account.Sites.Select(site => (long?)site.Id).ToArray();
        var allowed = await db.Equipment.AsNoTracking().AnyAsync(row => row.Id == id &&
            (actor.Account.IsGlobal || row.Mode == EquipmentMode.Working && scope.Contains(row.SiteId)), cancellation);
        if (!allowed)
            throw Missing();
        if (write)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.equipment WHERE id = {id} FOR UPDATE", cancellation);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.equipment WHERE id = {id} FOR SHARE", cancellation);
        if (write && db.Equipment.Local.FirstOrDefault(row => row.Id == id) is { } tracked)
            db.Entry(tracked).State = EntityState.Detached;
        var machines = write ? db.Equipment.AsQueryable() : db.Equipment.AsNoTracking();
        var machine = await machines.SingleOrDefaultAsync(row => row.Id == id, cancellation);
        if (machine is null || !EquipmentAccess.CanRead(actor.Account, machine))
            throw Missing();
        if (version is { } expected)
        {
            if (machine.Version != expected)
                throw Conflict();
            db.Entry(machine).Property(row => row.Version).OriginalValue = expected;
        }
        return machine;
    }

    public void Event(EquipmentActor actor, long id, string action, object? previous = null, object? next = null,
        string? reason = null) =>
        db.WorkEvents.Add(new WorkEvent
        {
            EquipmentId = id, Kind = action, ActorId = actor.Account.Id, ActorName = actor.Account.FullName,
            CorrelationId = correlation.Id, PreviousValues = Json(previous), NewValues = Json(next), Reason = reason
        });

    public void Audit(EquipmentActor actor, long? id, string action, string outcome, object? details = null) =>
        transactions.Audit(action, outcome, correlation.Id, actor.Account.Id, actor.Account.FullName,
            "Equipment", id, Json(details));

    public async Task<WorkEvent?> FindCommandAsync(EquipmentActor actor, string operation, Guid key, byte[] hash,
        CancellationToken cancellation)
    {
        var previous = await LockCommandAsync(actor, operation, key, cancellation);
        if (previous is not null) VerifyCommandPayload(previous, hash);
        return previous;
    }

    internal async Task<WorkEvent?> LockCommandAsync(EquipmentActor actor, string operation, Guid key,
        CancellationToken cancellation)
    {
        if (key == Guid.Empty)
            throw new EquipmentProblem("Откройте новую форму для этого действия.", "CommandId");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended(
                jsonb_build_array('mars-command', {actor.Account.Id}, {operation}, {key})::text, 0))
            """, cancellation);
        return await db.WorkEvents.AsNoTracking().Where(row => row.Kind == WorkEventKind.Command &&
                row.ActorId == actor.Account.Id && row.OperationName == operation && row.ClientKey == key)
            .Select(row => new WorkEvent
            {
                Kind = WorkEventKind.Command, PayloadHash = row.PayloadHash, NewValues = row.NewValues
            }).SingleOrDefaultAsync(cancellation);
    }

    internal static void VerifyCommandPayload(WorkEvent command, byte[] hash)
    {
        if (!CryptographicOperations.FixedTimeEquals(command.PayloadHash!, hash))
            throw new EquipmentProblem("Этот ключ уже использован с другими данными. Откройте новую форму.",
                "CommandId", StatusCodes.Status409Conflict);
    }

    public void AddCommand(EquipmentActor actor, string operation, Guid key, byte[] hash, object result) =>
        db.WorkEvents.Add(new WorkEvent
        {
            Kind = WorkEventKind.Command, ActorId = actor.Account.Id, ActorName = actor.Account.FullName,
            CorrelationId = correlation.Id, OperationName = operation, ClientKey = key, PayloadHash = hash,
            NewValues = JsonSerializer.SerializeToElement(result)
        });

    public static byte[] Hash(object payload) => SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload));

    public static EquipmentProblem Missing() => new("Запись не найдена.", status: StatusCodes.Status404NotFound);
    public static EquipmentProblem Denied() => new("Недостаточно прав для этого действия.", status: StatusCodes.Status403Forbidden);
    public static EquipmentProblem Conflict() => new("Запись уже изменена другим сотрудником. Откройте актуальную форму.",
        status: StatusCodes.Status409Conflict);

    public static void RequireVersion(uint? version)
    {
        if (version is null)
            throw Conflict();
    }

    private static JsonElement? Json(object? data) => data is null ? null : JsonSerializer.SerializeToElement(data);
}
