using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Library;

public sealed class IdempotentCommands(IDbContextFactory<MarsDbContext> contexts)
{
    public async Task<JsonElement> ExecuteAsync(
        long userId,
        string operation,
        Guid key,
        byte[] payloadHash,
        Func<MarsDbContext, CancellationToken, Task<JsonElement>> apply,
        CancellationToken cancellationToken = default)
    {
        if (userId <= 0)
            throw new ArgumentOutOfRangeException(nameof(userId));
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(operation.Length, 64);
        if (key == Guid.Empty)
            throw new ArgumentException("Operation key must be nonempty.", nameof(key));
        ArgumentNullException.ThrowIfNull(payloadHash);
        if (payloadHash.Length != 32)
            throw new ArgumentException("Expected a SHA-256 payload hash.", nameof(payloadHash));
        ArgumentNullException.ThrowIfNull(apply);

        var hash = (byte[])payloadHash.Clone();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await ExecuteOnceAsync(userId, operation, key, hash, apply, cancellationToken);
            }
            catch (Exception exception) when (attempt < 3 && IsRetriable(exception))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(attempt * 50 + Random.Shared.Next(25)), cancellationToken);
            }
        }
    }

    private async Task<JsonElement> ExecuteOnceAsync(
        long userId,
        string operation,
        Guid key,
        byte[] hash,
        Func<MarsDbContext, CancellationToken, Task<JsonElement>> apply,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            SELECT pg_advisory_xact_lock(hashtextextended(
                jsonb_build_array('mars-command', {userId}, {operation}, {key})::text, 0))
            """, cancellationToken);
        var existing = await db.WorkEvents.SingleOrDefaultAsync(
            row => row.Kind == WorkEventKind.Command && row.ActorId == userId &&
                row.OperationName == operation && row.ClientKey == key, cancellationToken);

        if (existing is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.PayloadHash!, hash))
                throw new IdempotencyConflictException();
            await transaction.CommitAsync(cancellationToken);
            return existing.NewValues!.Value.Clone();
        }

        var result = await apply(db, cancellationToken);
        if (result.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("An operation must record its result as a JSON object.");
        var record = new WorkEvent
        {
            Kind = WorkEventKind.Command, ActorId = userId, OperationName = operation,
            ClientKey = key, PayloadHash = hash, NewValues = result.Clone()
        };
        db.WorkEvents.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return record.NewValues.Value;
    }

    private static bool IsRetriable(Exception exception) =>
        exception.GetBaseException() is PostgresException postgres
        && postgres.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected;
}

public sealed class IdempotencyConflictException()
    : InvalidOperationException("The operation key was already used with a different payload.");
