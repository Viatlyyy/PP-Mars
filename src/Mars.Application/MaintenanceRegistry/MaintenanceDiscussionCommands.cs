using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenanceDiscussionCommands(MarsDbContext db, EquipmentTransactions transactions,
    MaintenanceTransactions maintenance, MaintenanceFiles storage, RequestCorrelation correlation,
    AccountTransactions accounts)
{
    internal const string CommentOperation = "Maintenance.Comment";
    internal const string FilesOperation = "Maintenance.Upload";
    internal const string HideCommentOperation = "Maintenance.HideComment";
    internal const string HideFileOperation = "Maintenance.HideFile";
    internal const string FilesAdded = "FilesAdded";
    internal const string FileHidden = "FileHidden";

    internal static bool Permitted(AccountAccess account, MaintenanceTask task, string operation) => operation switch
    {
        CommentOperation or FilesOperation => MaintenanceAccess.CanExecute(account, task),
        HideCommentOperation => MaintenanceAccess.CanVoid(account),
        HideFileOperation => MaintenanceAccess.CanVoid(account) || MaintenanceAccess.CanPlan(account),
        _ => false
    };

    public Task<bool> AuthorizeAsync(EquipmentActor actor, long id, string operation, CancellationToken ct) =>
        maintenance.RunAsync(actor, async fresh =>
        {
            await AuthorizeAsync(fresh.Account, id, operation, ct);
            return true;
        }, ct);

    public Task<MaintenanceDiscussionReceipt> AddAsync(EquipmentActor actor, long id, string operation, Guid commandId,
        uint? version, string? text, long? related, IReadOnlyList<PreparedUpload> files, CancellationToken ct)
    {
        var comment = operation == CommentOperation;
        if (!comment && operation != FilesOperation)
            throw EquipmentTransactions.Missing();
        if (!comment && files.Count == 0)
            throw new EquipmentProblem("Выберите хотя бы один файл.", "Files");
        if (!comment)
            EquipmentTransactions.RequireVersion(version);
        var normalized = comment
            ? EquipmentProof.Text(text?.ReplaceLineEndings("\n"), 1, 3000, "Text", files.Count == 0)
            : null;
        var hash = EquipmentTransactions.Hash(new { operation, id, version, normalized, related, files = MaintenanceFiles.Fingerprint(files) });
        return RunAsync(actor, id, operation, commandId, hash, async (fresh, task) =>
        {
            if (task.Status != MaintenanceStatus.InProgress || task.VoidedAt != null ||
                !comment && task.Version != version)
                throw EquipmentTransactions.Conflict();
            if (related is { } original)
            {
                var previous = await MaintenanceFiles.Comments(db, id).SingleOrDefaultAsync(row => row.Id == original, ct)
                    ?? throw EquipmentTransactions.Missing();
                if (previous.ActorId != fresh.Account.Id)
                    throw EquipmentTransactions.Denied();
                if (await MaintenanceFiles.HiddenComments(db, id).AnyAsync(row => row.RelatedEventId == original, ct))
                    throw EquipmentTransactions.Conflict();
            }

            var now = await NowAsync(ct);
            var entry = maintenance.Event(fresh, id, comment ? WorkEventKind.Comment : FilesAdded,
                next: comment ? new { body = normalized } : new { file_count = files.Count, file_ids = files.Select(file => file.Id) },
                relatedEventId: related);
            entry.OccurredAt = now;
            if (comment)
                await db.SaveChangesAsync(ct);
            await storage.AttachAsync(fresh, id, comment ? entry.Id : null, files, now, ct);
            return entry;
        }, ct);
    }

    public Task<MaintenanceDiscussionReceipt> HideAsync(EquipmentActor actor, long id, Guid commandId,
        long? commentId, Guid? attachmentId, string? reason, CancellationToken ct)
    {
        var normalized = EquipmentProof.Text(reason?.ReplaceLineEndings("\n"), 1, 2000, "Reason", true);
        var operation = commentId is not null ? HideCommentOperation : HideFileOperation;
        var hash = EquipmentTransactions.Hash(new { operation, id, commentId, attachmentId, normalized });
        return RunAsync(actor, id, operation, commandId, hash, async (fresh, _) =>
        {
            if (commentId is { } original)
            {
                if (!await MaintenanceFiles.Comments(db, id).AnyAsync(row => row.Id == original, ct))
                    throw EquipmentTransactions.Missing();
                if (await MaintenanceFiles.HiddenComments(db, id).AnyAsync(row => row.RelatedEventId == original, ct))
                    throw EquipmentTransactions.Conflict();
                return maintenance.Event(fresh, id, WorkEventKind.CommentHidden, reason: normalized,
                    relatedEventId: original);
            }

            var file = await db.Attachments.SingleOrDefaultAsync(row =>
                row.Id == attachmentId && row.MaintenanceTaskId == id && row.State == FileState.Ready, ct)
                ?? throw EquipmentTransactions.Missing();
            file.State = FileState.Hidden;
            file.HiddenAt = await NowAsync(ct);
            file.HiddenById = fresh.Account.Id;
            file.HiddenReason = normalized;
            return maintenance.Event(fresh, id, FileHidden, next: new { file_id = file.Id }, reason: normalized);
        }, ct);
    }

    public Task<MaintenanceDiscussionReceipt?> FindAsync(EquipmentActor actor, long id, string operation, Guid commandId,
        CancellationToken ct) => maintenance.RunAsync<MaintenanceDiscussionReceipt?>(actor, async fresh =>
    {
        await AuthorizeAsync(fresh.Account, id, operation, ct);
        var previous = await transactions.LockCommandAsync(fresh, operation, commandId, ct);
        var task = await maintenance.LockTaskAsync(fresh, id, ct, includeVoided: true);
        if (!Permitted(fresh.Account, task, operation))
            throw EquipmentTransactions.Denied();
        return previous is null ? null : ReadReceipt(previous.NewValues, id);
    }, ct);

    private async Task<MaintenanceDiscussionReceipt> RunAsync(EquipmentActor actor, long id, string operation, Guid commandId,
        byte[] hash, Func<EquipmentActor, MaintenanceTask, Task<WorkEvent>> apply, CancellationToken ct)
    {
        try
        {
            return await maintenance.RunAsync(actor, async fresh =>
            {
                await AuthorizeAsync(fresh.Account, id, operation, ct);
                var previous = await transactions.FindCommandAsync(fresh, operation, commandId, hash, ct);
                var task = await maintenance.LockTaskAsync(fresh, id, ct, includeVoided: true);
                if (!Permitted(fresh.Account, task, operation))
                    throw EquipmentTransactions.Denied();
                if (previous is not null)
                    return ReadReceipt(previous.NewValues, id) ?? throw EquipmentTransactions.Missing();
                var entry = await apply(fresh, task);
                await db.SaveChangesAsync(ct);
                accounts.Audit(operation, "Succeeded", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                    "MaintenanceTask", id);
                transactions.AddCommand(fresh, operation, commandId, hash, new { id, event_id = entry.Id });
                return new(id, entry.Id);
            }, ct);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation })
        {
            throw new EquipmentProblem($"Не удалось сохранить данные. Обновите задание. Код обращения {correlation.Id:N}.",
                status: 409);
        }
    }

    public Task<bool> AuditDeniedAsync(EquipmentActor actor, long id, string operation, CancellationToken ct) =>
        maintenance.RunAsync(actor, async fresh =>
        {
            if (!await db.VisibleMaintenance(fresh.Account, includeVoided: true).AnyAsync(row => row.Id == id, ct))
                return false;
            accounts.Audit(operation, "Denied", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                "MaintenanceTask", id);
            return true;
        }, ct);

    private async Task AuthorizeAsync(AccountAccess account, long id, string operation, CancellationToken ct)
    {
        var task = await db.VisibleMaintenance(account, includeVoided: true).SingleOrDefaultAsync(row => row.Id == id, ct)
            ?? throw EquipmentTransactions.Missing();
        if (!Permitted(account, task, operation))
            throw EquipmentTransactions.Denied();
    }

    private static MaintenanceDiscussionReceipt? ReadReceipt(JsonElement? values, long id) =>
        values is { } json && json.TryGetProperty("id", out var key) && key.TryGetInt64(out var found) && found == id &&
        json.TryGetProperty("event_id", out var entry) && entry.TryGetInt64(out var eventId) ? new(id, eventId, true) : null;

    private Task<DateTime> NowAsync(CancellationToken ct) =>
        db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
}

public sealed record MaintenanceDiscussionReceipt(long Id, long EventId, bool Replay = false);
