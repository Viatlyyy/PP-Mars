using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.RepairRegistry;

public sealed class RepairCommentCommands(MarsDbContext db, EquipmentTransactions transactions, RepairCommands repairs,
    AccountTransactions accounts, PrivateFiles storage, RequestCorrelation correlation)
{
    internal const string AddOperation = "RepairComment.Add";
    internal const string HideOperation = "RepairComment.Hide";
    internal const string HideFileOperation = "RepairResult.HideFile";

    internal static bool CanComment(AccountAccess actor, RepairRequest repair) =>
        CanCommentReplay(actor, repair) && repair.Status is not (RepairStatus.Closed or RepairStatus.Cancelled);

    private static bool CanCommentReplay(AccountAccess actor, RepairRequest repair) => actor.ReadRepair(repair) &&
        actor.Role is WorkRoles.SiteMaster or WorkRoles.Technician or WorkRoles.RepairCoordinator;

    public async Task<RepairCommentReceipt> AddAsync(EquipmentActor actor, long id, RepairCommentInput input,
        IReadOnlyList<PreparedUpload> files, CancellationToken ct)
    {
        var text = EquipmentProof.Text(input.Body?.ReplaceLineEndings("\n"), 1, 3000, "Body", files.Count == 0);
        var hash = EquipmentTransactions.Hash(new { format = 1, id, body = text, input.RelatedEventId,
            files = files.Select(f => new { f.OriginalName, f.MediaType, f.SizeBytes, f.Sha256 }).ToArray() });
        return await GuardAsync(() => transactions.RunAsync(actor, async fresh =>
        {
            await VisibleAsync(fresh.Account, id, AddOperation, ct);
            var old = await transactions.LockCommandAsync(fresh, AddOperation, input.CommandId, ct);
            var repair = await repairs.LockRepairAsync(fresh.Account, id, ct, hide: true);
            if (!CanCommentReplay(fresh.Account, repair)) throw EquipmentTransactions.Denied();
            if (old != null) return Replay(old, hash, id);
            if (!CanComment(fresh.Account, repair)) throw EquipmentTransactions.Conflict();
            if (input.RelatedEventId is { } original)
            {
                var previous = await db.WorkEvents.AsNoTracking().SingleOrDefaultAsync(e => e.Id == original &&
                    e.RepairRequestId == id && e.Kind == WorkEventKind.Comment, ct) ?? throw RepairAccess.Missing();
                if (previous.ActorId != fresh.Account.Id) throw EquipmentTransactions.Denied();
                if (await HiddenCommentAsync(previous.Id, ct))
                    throw new EquipmentProblem("Исходный комментарий уже скрыт. Сохраните текст как самостоятельное уточнение.", status: 409);
            }
            await RepairResultFiles.CheckCapacityAsync(db, id, files, ct);
            await storage.LockForCommitAsync(db, files, ct);
            var now = await NowAsync(ct);
            var entry = Event(fresh, id, WorkEventKind.Comment, now, new { body = text }, input.RelatedEventId);
            await db.SaveChangesAsync(ct);
            RepairResultFiles.Attach(db, fresh, entry.Id, files, now);
            Finish(fresh, id, entry.Id, AddOperation, input.CommandId, hash);
            return new RepairCommentReceipt(id, entry.Id);
        }, ct, write: false));
    }

    public Task<RepairCommentReceipt> HideAsync(EquipmentActor actor, long id, long comment,
        RepairModerationInput input, CancellationToken ct) => ModerateAsync(actor, id, comment, null, input, ct);

    public Task<RepairCommentReceipt> HideFileAsync(EquipmentActor actor, long id, Guid file,
        RepairModerationInput input, CancellationToken ct) => ModerateAsync(actor, id, null, file, input, ct);

    private Task<RepairCommentReceipt> ModerateAsync(EquipmentActor actor, long id, long? comment, Guid? attachment,
        RepairModerationInput input, CancellationToken ct)
    {
        var reason = EquipmentProof.Text(input.Reason?.ReplaceLineEndings("\n"), 1, 2000, "Reason", true)!;
        var operation = comment != null ? HideOperation : HideFileOperation;
        var hash = EquipmentTransactions.Hash(new { format = 1, id, comment, attachment, reason });
        return GuardAsync(() => transactions.RunAsync(actor, async fresh =>
        {
            await VisibleAsync(fresh.Account, id, operation, ct);
            var old = await transactions.LockCommandAsync(fresh, operation, input.CommandId, ct);
            await repairs.LockRepairAsync(fresh.Account, id, ct, hide: true);
            if (old != null) return Replay(old, hash, id);
            var now = await NowAsync(ct);
            WorkEvent moderation;
            if (comment is { } original)
            {
                if (!await db.WorkEvents.AnyAsync(e => e.Id == original && e.RepairRequestId == id && e.Kind == WorkEventKind.Comment, ct))
                    throw RepairAccess.Missing();
                if (await HiddenCommentAsync(original, ct)) throw EquipmentTransactions.Conflict();
                moderation = Event(fresh, id, WorkEventKind.CommentHidden, now, null, original, reason);
            }
            else
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.attachments WHERE id = {attachment} FOR UPDATE", ct);
                var file = await db.Attachments.SingleOrDefaultAsync(f => f.Id == attachment && f.State == FileState.Ready &&
                    db.WorkEvents.Any(e => e.Id == f.WorkEventId && e.RepairRequestId == id && e.Kind == WorkEventKind.ResultSubmitted), ct)
                    ?? throw RepairAccess.Missing();
                file.State = FileState.Hidden;
                file.HiddenById = fresh.Account.Id;
                file.HiddenAt = now;
                file.HiddenReason = reason;
                moderation = Event(fresh, id, RepairCommands.AttachmentHidden, now,
                    new { id = file.Id, name = file.OriginalName, context = "result" }, file.WorkEventId, reason);
            }
            await db.SaveChangesAsync(ct);
            Finish(fresh, id, moderation.Id, operation, input.CommandId, hash);
            return new RepairCommentReceipt(id, moderation.Id);
        }, ct, write: false));
    }

    public Task<RepairCommentReceipt?> FindResultAsync(EquipmentActor actor, long id, string operation, Guid key,
        CancellationToken ct) => transactions.RunAsync<RepairCommentReceipt?>(actor, async fresh =>
    {
        if (operation is not (AddOperation or HideOperation or HideFileOperation)) throw RepairAccess.Missing();
        await VisibleAsync(fresh.Account, id, operation, ct);
        var command = await transactions.LockCommandAsync(fresh, operation, key, ct);
        await repairs.LockRepairAsync(fresh.Account, id, ct);
        return command is null ? null : ReadReceipt(command.NewValues, id);
    }, ct, write: false);

    private async Task VisibleAsync(AccountAccess actor, long id, string operation, CancellationToken ct)
    {
        var repair = await db.VisibleRepairs(actor).SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw RepairAccess.Missing();
        var allowed = operation switch
        {
            AddOperation => CanCommentReplay(actor, repair),
            HideOperation => actor.Role == WorkRoles.Administrator,
            HideFileOperation => actor.Role is WorkRoles.Administrator or WorkRoles.RepairCoordinator,
            _ => false
        };
        if (!allowed) throw EquipmentTransactions.Denied();
    }

    private Task<bool> HiddenCommentAsync(long id, CancellationToken ct) => db.WorkEvents.AnyAsync(e =>
        e.Kind == WorkEventKind.CommentHidden && e.RelatedEventId == id, ct);

    public Task<bool> AuditDeniedAsync(EquipmentActor actor, long id, string operation, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            if (operation is not (AddOperation or HideOperation or HideFileOperation) ||
                !await db.VisibleRepairs(fresh.Account).AnyAsync(r => r.Id == id, ct)) return false;
            accounts.Audit(operation, "Denied", correlation.Id, fresh.Account.Id, fresh.Account.FullName, "RepairRequest", id);
            return true;
        }, ct, write: false);

    private Task<DateTime> NowAsync(CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);

    private WorkEvent Event(EquipmentActor actor, long id, string kind, DateTime now, object? values,
        long? related = null, string? reason = null)
    {
        var entry = new WorkEvent { RepairRequestId = id, Kind = kind, ActorId = actor.Account.Id,
            ActorName = actor.Account.FullName, OccurredAt = now, CorrelationId = correlation.Id,
            NewValues = values is null ? null : JsonSerializer.SerializeToElement(values), RelatedEventId = related, Reason = reason };
        db.WorkEvents.Add(entry);
        return entry;
    }

    private void Finish(EquipmentActor actor, long id, long entry, string operation, Guid key, byte[] hash)
    {
        accounts.Audit(operation, "Succeeded", correlation.Id, actor.Account.Id, actor.Account.FullName, "RepairRequest", id);
        transactions.AddCommand(actor, operation, key, hash, new { id, event_id = entry });
    }

    private static RepairCommentReceipt Replay(WorkEvent command, byte[] hash, long id)
    {
        EquipmentTransactions.VerifyCommandPayload(command, hash);
        return (ReadReceipt(command.NewValues, id) ?? throw RepairAccess.Missing()) with { Replay = true };
    }

    private static RepairCommentReceipt? ReadReceipt(JsonElement? values, long id) =>
        values is { } json && json.TryGetProperty("id", out var key) && key.TryGetInt64(out var found) && found == id &&
        json.TryGetProperty("event_id", out var entry) && entry.TryGetInt64(out var eventId) ? new(id, eventId) : null;

    private async Task<T> GuardAsync<T>(Func<Task<T>> work)
    {
        try { return await work(); }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation })
        { throw new EquipmentProblem($"Сохранение отклонено: данные изменились. Код обращения {correlation.Id:N}.", status: 409); }
    }
}

public sealed record RepairCommentReceipt(long Id, long EventId, bool Replay = false);
