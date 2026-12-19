using System.Security.Cryptography;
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

public sealed partial class RepairResultCommands(MarsDbContext db, EquipmentTransactions transactions,
    RepairCommands repairs, RepairWorkflowCommands workflow, EquipmentProof proof, PrivateFiles storage,
    AccountTransactions accounts, RequestCorrelation correlation)
{
    public async Task<RepairResultReceipt> ExecuteAsync(EquipmentActor actor, long id, RepairResultAction action,
        RepairResultInput input, IReadOnlyList<PreparedUpload> files, CancellationToken ct)
    {
        try
        {
            return await transactions.RunAsync(actor, async fresh =>
            {
                var visible = await PermissionAsync(fresh.Account, id, action, ct);
                EquipmentTransactions.RequireVersion(input.Version);
                var operation = Operation(action);
                var previous = await transactions.LockCommandAsync(fresh, operation, input.CommandId, ct);
                if (previous != null)
                {
                    var current = await repairs.LockRepairAsync(fresh.Account, id, ct);
                    RequirePermission(fresh.Account, current, action);
                    var replay = await ReceiptAsync(previous.NewValues, id, action, ct) ?? throw RepairAccess.Missing();
                    EquipmentTransactions.VerifyCommandPayload(previous, Hash(id, action, input, files, Normalize(action, input)));
                    return replay with { Replay = true };
                }

                if (action is RepairResultAction.Return or RepairResultAction.Reopen)
                    await RequireWorkingMachineAsync(fresh, visible, ct);
                if (input.Copies.Count > 0)
                    await CheckCopySourcesAsync(fresh, visible.EquipmentId, input.Copies, files, ct);

                var repair = await repairs.LockRepairAsync(fresh.Account, id, ct, hide: true);
                RequirePermission(fresh.Account, repair, action);
                if (repair.Version != input.Version) throw EquipmentTransactions.Conflict();
                if (!RepairResultRules.CanApply(fresh.Account, repair, action, independent: true))
                    throw new EquipmentProblem("Текущее состояние заявки не допускает это действие. Обновите карточку.", status: 409);
                var events = RepairWorkflowRules.Events(db, id);
                var episode = await events.Where(item => item.Kind == WorkEventKind.EpisodeStarted)
                    .MaxAsync(item => item.EpisodeOrdinal, ct) ?? throw EpisodeConflict();
                var currentEpisode = events.Where(item => item.EpisodeOrdinal == episode);
                if (action is RepairResultAction.Accept or RepairResultAction.Return &&
                    await currentEpisode.AnyAsync(item => item.Kind == WorkEventKind.Participant && item.SubjectUserId == fresh.Account.Id, ct))
                    throw new EquipmentProblem("Участник этого эпизода не может принимать или возвращать его результат.", status: 403);

                var data = Normalize(action, input);
                ValidateCopySelection(action, input, files);
                var hash = Hash(id, action, input, files, data);
                db.RepairRequests.Attach(repair);
                var now = await db.Database.SqlQueryRaw<DateTime>("SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
                var receipt = action == RepairResultAction.Submit
                    ? await SubmitAsync(fresh, repair, episode, currentEpisode, data, input.Copies, files, now, ct)
                    : await DecideAsync(fresh, repair, action, episode, currentEpisode, data, now, ct);
                accounts.Audit(operation, "Succeeded", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                    "RepairRequest", id, JsonSerializer.SerializeToElement(new { result_event_id = receipt.ResultEventId,
                        event_id = receipt.EventId, episode }));
                transactions.AddCommand(fresh, operation, input.CommandId, hash, new { id, result_event_id = receipt.ResultEventId,
                    event_id = receipt.EventId, episode });
                return receipt;
            }, ct, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation or PostgresErrorCodes.UniqueViolation })
        {
            throw new EquipmentProblem($"Данные изменились или переход недоступен. Код обращения {correlation.Id:N}.", status: 409);
        }
    }

    public Task<RepairResultReceipt?> FindResultAsync(EquipmentActor actor, long id, RepairResultAction action, Guid key,
        CancellationToken ct) => transactions.RunAsync(actor, async fresh =>
        {
            await PermissionAsync(fresh.Account, id, action, ct);
            if (key == Guid.Empty) return null;
            var command = await transactions.LockCommandAsync(fresh, Operation(action), key, ct);
            var repair = await repairs.LockRepairAsync(fresh.Account, id, ct);
            RequirePermission(fresh.Account, repair, action);
            return await ReceiptAsync(command?.NewValues, id, action, ct);
        }, ct, write: false);

    public Task<bool> AuditDeniedAsync(EquipmentActor actor, long id, RepairResultAction action, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            if (!await db.VisibleRepairs(fresh.Account).AnyAsync(row => row.Id == id, ct)) return false;
            accounts.Audit(Operation(action), "Denied", correlation.Id, fresh.Account.Id, fresh.Account.FullName,
                "RepairRequest", id);
            return true;
        }, ct, write: false);

    private static string Operation(RepairResultAction action) => "RepairResult." + action;

    private async Task<RepairRequest> PermissionAsync(AccountAccess account, long id, RepairResultAction action, CancellationToken ct)
    {
        var repair = await db.VisibleRepairs(account).SingleOrDefaultAsync(row => row.Id == id, ct) ?? throw RepairAccess.Missing();
        RequirePermission(account, repair, action);
        return repair;
    }

    private static void RequirePermission(AccountAccess account, RepairRequest repair, RepairResultAction action)
    {
        if (!RepairResultRules.CanReplay(account, repair, action)) throw EquipmentTransactions.Denied();
    }

    private async Task<RepairResultReceipt?> ReceiptAsync(JsonElement? value, long id, RepairResultAction action, CancellationToken ct)
    {
        if (value is not { ValueKind: JsonValueKind.Object } json ||
            !json.TryGetProperty("id", out var key) || !key.TryGetInt64(out var parent) || parent != id ||
            !json.TryGetProperty("result_event_id", out var resultKey) || !resultKey.TryGetInt64(out var resultId) ||
            !json.TryGetProperty("event_id", out var eventKey) || !eventKey.TryGetInt64(out var eventId) ||
            !json.TryGetProperty("episode", out var episodeKey) || !episodeKey.TryGetInt32(out var episode))
            return null;
        var events = RepairWorkflowRules.Events(db, id).Where(item => item.EpisodeOrdinal == episode);
        if (!await events.AnyAsync(row => row.Id == resultId && row.Kind == WorkEventKind.ResultSubmitted, ct))
            return null;
        var matched = action switch
        {
            RepairResultAction.Submit => resultId == eventId,
            RepairResultAction.Reopen => await events.AnyAsync(row => row.Id == eventId && row.Kind == WorkEventKind.StatusChanged, ct),
            _ => await events.AnyAsync(row => row.Id == eventId && row.Kind == WorkEventKind.Acceptance && row.RelatedEventId == resultId, ct)
        };
        return matched ? new(id, resultId, eventId, episode) : null;
    }

    private static byte[] Hash(long id, RepairResultAction action, RepairResultInput input, IReadOnlyList<PreparedUpload> files,
        ResultData data) => EquipmentTransactions.Hash(new
        {
            format = 1, id, action = Operation(action), version = input.Version, data,
            confirms = input.ConfirmDocumentCopies, selected = input.CopyDocumentIds,
            files = files.Select(file => new { file.OriginalName, file.MediaType, file.SizeBytes, file.Sha256,
                source = input.Copies.Where(copy => copy.CopyId == file.Id)
                    .Select(copy => new { copy.SourceId, copy.SourceName, copy.Revision }).SingleOrDefault() })
        });

    private async Task RequireWorkingMachineAsync(EquipmentActor actor, RepairRequest repair, CancellationToken ct)
    {
        try
        {
            var equipment = await transactions.LockEquipmentAsync(actor, repair.EquipmentId, null, ct);
            if (equipment.SiteId != repair.SiteId || equipment.Mode != EquipmentMode.Working || equipment.IsArchived ||
                !await db.Sites.AnyAsync(row => row.Id == repair.SiteId && row.IsActive, ct))
                throw EquipmentTransactions.Conflict();
            await proof.EnsureAsync(equipment, [], null, ct);
        }
        catch (EquipmentProblem)
        {
            throw new EquipmentProblem("Переход требует подтверждённого рабочего паспорта в исходном участке. " +
                "Обратитесь к ответственному за оборудование.", status: 409);
        }
    }

    private static EquipmentProblem EpisodeConflict() => new("Сведения об эпизоде изменились или неполны. Обновите карточку.", status: 409);
}

public sealed record RepairResultReceipt(long Id, long ResultEventId, long EventId, int Episode, bool Replay = false);
