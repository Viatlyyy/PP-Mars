using System.Data;
using System.Globalization;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.Auth;

public sealed class AccountTransactions(MarsDbContext db, TimeProvider time)
{
    public async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellation)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellation);
                var result = await action();
                await db.SaveChangesAsync(cancellation);
                await transaction.CommitAsync(cancellation);
                return result;
            }
            catch (Exception error)
            {
                db.ChangeTracker.Clear();
                if (attempt >= 3 || error.GetBaseException() is not PostgresException
                    { SqlState: PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected })
                    throw;
                await Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(15, 75)), cancellation);
            }
        }
    }

    public Task LockUserAsync(long id, CancellationToken cancellation) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.users WHERE id = {id} FOR UPDATE", cancellation);

    public void Audit(string action, string outcome, Guid correlation, Employee? actor = null) =>
        Audit(action, outcome, correlation, actor?.Id, actor?.FullName);

    public void Audit(string action, string outcome, Guid correlation, long? actorId, string? actorName) =>
        Audit(action, outcome, correlation, actorId, actorName, "Account", actorId);

    public void Audit(string action, string outcome, Guid correlation, long? actorId, string? actorName,
        string objectType, long? objectId, JsonElement? details = null) =>
        db.AuditEvents.Add(new AuditEvent
        {
            ObjectType = objectType,
            ObjectId = objectId?.ToString(CultureInfo.InvariantCulture),
            Action = action,
            Outcome = outcome,
            ActorId = actorId,
            ActorName = actorName,
            CorrelationId = correlation,
            OccurredAt = time.GetUtcNow().UtcDateTime,
            Details = details
        });
}
