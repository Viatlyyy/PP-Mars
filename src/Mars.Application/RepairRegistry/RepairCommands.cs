using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.RepairRegistry;

public sealed class RepairCommands(MarsDbContext db, EquipmentTransactions transactions, AccountTransactions accounts,
    RepairQueries queries, EquipmentProof proof, PrivateFiles storage, TimeProvider clock, RequestCorrelation correlation,
    MaintenanceRepairOrigins maintenance)
{
    private const string CreateOperation = "RepairRequest.Create";
    internal const string AttachmentHidden = "AttachmentHidden";

    public async Task<RepairCreation> CreateAsync(EquipmentActor actor, RepairCreateInput input, CancellationToken ct)
    {
        RequireCreator(actor.Account);
        if (!input.EquipmentId.HasValue || input.EquipmentId <= 0)
            throw new EquipmentProblem("Выберите оборудование.", "EquipmentId");
        var equipmentId = input.EquipmentId.Value;
        if (input.Priority is not { } priority || !Enum.IsDefined(priority))
            throw new EquipmentProblem("Выберите приоритет.", "Priority");
        if (input.CommandId == Guid.Empty)
            throw new EquipmentProblem("Откройте новую форму для создания заявки.", "CommandId");
        var subject = EquipmentProof.Text(input.Subject, 5, 150, "Subject", required: true)!;
        var description = EquipmentProof.Text(input.Description?.ReplaceLineEndings("\n"), 20, 5000, "Description", required: true)!;
        var reason = EquipmentProof.Text(input.DistinctReason, 1, 1000, "DistinctReason", input.DistinctFault);
        if (!input.DistinctFault && (reason != null || input.RelatedRequestId != null))
            throw new EquipmentProblem("Подтвердите, что это другая неисправность.", "DistinctFault");
        var categoryId = input.CategoryId;
        if (categoryId != null && await db.FaultCategories.AnyAsync(item =>
                item.Id == categoryId && item.Code == "UNDEFINED", ct))
            categoryId = null;

        foreach (var file in input.Files)
        {
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var type = extension switch
            {
                ".png" => PrivateFiles.PngMediaType, ".jpg" or ".jpeg" => PrivateFiles.JpegMediaType,
                ".pdf" => PrivateFiles.PdfMediaType, _ => null
            };
            if (type != null && !string.IsNullOrEmpty(file.ContentType) &&
                !string.Equals(file.ContentType, "application/octet-stream", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(file.ContentType, type, StringComparison.OrdinalIgnoreCase))
                throw new EquipmentProblem($"Файл № {input.Files.IndexOf(file) + 1}: формат не соответствует расширению.", "Files");
        }
        var prepared = await storage.PrepareAsync(input.Files, ct);
        var payload = new
        {
            version = 1, equipmentId, subject, description, priority, categoryId,
            distinct = input.DistinctFault, reason, related = input.RelatedRequestId,
            files = prepared.Select(file => new { file.OriginalName, file.MediaType, file.SizeBytes, file.Sha256 }).ToArray()
        };
        var hash = input.MaintenanceOrigin == null ? EquipmentTransactions.Hash(payload) :
            EquipmentTransactions.Hash(new { payload, maintenanceOrigin = input.MaintenanceOrigin });

        try
        {
            return await transactions.RunAsync(actor, async fresh =>
            {
                RequireCreator(fresh.Account);
                var previous = await transactions.LockCommandAsync(fresh, CreateOperation, input.CommandId, ct);
                if (previous is not null)
                {
                    var original = await ReceiptAsync(fresh.Account, previous.NewValues, ct) ?? throw RepairAccess.Missing();
                    EquipmentTransactions.VerifyCommandPayload(previous, hash);
                    return original;
                }

                var machine = await LockSelectionAsync(fresh, equipmentId, ct);
                if (!queries.VerifyPassport(fresh.Account, machine, input.EquipmentProof))
                    throw new EquipmentProblem("Подтвердите актуальный выбор оборудования и участка.", "EquipmentId", 409);

                var origin = input.MaintenanceOrigin == null ? null :
                    await maintenance.RequireForCreateAsync(fresh, input.MaintenanceOrigin, equipmentId, input.CommandId, ct);

                if (input.CategoryId is { } selected)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT id FROM mars.fault_categories WHERE id = {selected} FOR SHARE", ct);
                    if (!await db.FaultCategories.AnyAsync(item => item.Id == selected && item.IsActive, ct))
                        throw new EquipmentProblem("Выберите действующую категорию.", "CategoryId");
                }

                var candidates = await queries.CandidatesAsync(fresh.Account, equipmentId, subject, ct);
                var matched = candidates.Where(row => row.Similar).Select(row => row.Id).Order().ToArray();
                if (input.RelatedRequestId is { } related && !candidates.Any(row => row.Id == related))
                    throw new EquipmentProblem("Связанная заявка недоступна для выбора.", "RelatedRequestId", 409);
                if (matched.Length > 0 && (!input.DistinctFault ||
                    !queries.VerifyDuplicates(fresh.Account, equipmentId, subject, matched, input.DuplicateProof)))
                    throw new EquipmentProblem("Проверьте актуальные похожие заявки. Для другой неисправности подтвердите выбор и укажите причину.",
                        "DistinctFault", 409);
                if (matched.Length == 0 && input.DistinctFault)
                    throw new EquipmentProblem("Список похожих заявок изменился. Проверьте форму и отправьте её ещё раз.", "DistinctFault", 409);

                await storage.LockForCommitAsync(db, prepared, ct);
                var now = clock.GetUtcNow().UtcDateTime;
                var receipts = await db.Database.SqlQuery<RepairReceipt>($"""
                    INSERT INTO mars.repair_requests (equipment_id, site_id, equipment_name, inventory_number,
                        author_id, created_at, subject, description, priority, fault_category_id,
                        distinct_fault_reason, related_request_id)
                    VALUES ({machine.Id}, {machine.SiteId}, {machine.Name}, {machine.InventoryNumber},
                        {fresh.Account.Id}, {now}, {subject}, {description}, {priority.ToString()}, {categoryId},
                        {reason}, {input.RelatedRequestId})
                    RETURNING id AS "Id", number AS "Number"
                    """).ToListAsync(ct);
                var repair = receipts.Single();
                var site = fresh.Account.Sites.Single(entry => entry.Id == machine.SiteId);
                AddEvent(fresh, repair.Id, WorkEventKind.Created, now, new
                {
                    status = nameof(RepairStatus.New), priority = priority.ToString(), subject,
                    fault_category_id = categoryId, equipment_name = machine.Name,
                    inventory_number = machine.InventoryNumber, site_id = site.Id, site_name = site.Name
                });
                foreach (var file in prepared)
                    db.Attachments.Add(new Attachment
                    {
                        Id = file.Id, OriginalName = file.OriginalName, SizeBytes = file.SizeBytes,
                        MediaType = file.MediaType, Sha256 = file.Sha256, State = FileState.Ready,
                        UploadedById = fresh.Account.Id, UploadedAt = now, RepairRequestId = repair.Id
                    });
                transactions.AddCommand(fresh, CreateOperation, input.CommandId, hash, origin == null
                    ? (object)new { id = repair.Id } : new { id = repair.Id, maintenance = origin });
                Audit(fresh, repair.Id, "RepairRequestCreated");
                return new RepairCreation(repair.Id, repair.Number, origin);
            }, ct, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation })
        {
            throw new EquipmentProblem($"Сохранение отклонено. Обновите форму. Код обращения {correlation.Id:N}.", status: 409);
        }
    }

    public Task<RepairCreation?> StatusAsync(EquipmentActor actor, Guid command, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            RequireCreator(fresh.Account);
            var previous = await db.WorkEvents.AsNoTracking().Where(row => row.Kind == WorkEventKind.Command &&
                row.ActorId == fresh.Account.Id && row.OperationName == CreateOperation && row.ClientKey == command)
                .Select(row => row.NewValues).SingleOrDefaultAsync(ct);
            return await ReceiptAsync(fresh.Account, previous, ct);
        }, ct, write: false);

    public Task<bool> HideAsync(EquipmentActor actor, long id, Guid fileId, RepairHideInput input, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var repair = await LockRepairAsync(fresh.Account, id, ct, hide: true);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.attachments WHERE id = {fileId} AND repair_request_id = {id} FOR UPDATE", ct);
            var file = await db.Attachments.SingleOrDefaultAsync(row => row.Id == fileId && row.RepairRequestId == id &&
                row.State != FileState.Temporary, ct) ?? throw RepairAccess.Missing();
            if (!RepairAccess.CanHide(fresh.Account, repair, file))
                throw EquipmentTransactions.Denied();
            if (input.Version != repair.Version) throw EquipmentTransactions.Conflict();
            var reason = EquipmentProof.Text(input.Reason, 1, 2000, "Reason", required: true)!;
            if (file.State == FileState.Hidden)
            {
                if (file.HiddenById == fresh.Account.Id && file.HiddenReason == reason)
                    return true;
                throw RepairAccess.Missing();
            }
            var now = clock.GetUtcNow().UtcDateTime;
            file.State = FileState.Hidden;
            file.HiddenById = fresh.Account.Id;
            file.HiddenAt = now;
            file.HiddenReason = reason;
            AddEvent(fresh, id, AttachmentHidden, now, new { id = file.Id, name = file.OriginalName }, reason);
            Audit(fresh, id, "RepairAttachmentHidden");
            return true;
        }, ct, write: false);

    public Task<RepairFileRead?> ReadFileAsync(EquipmentActor actor, Guid id, bool preview, bool thumbnailOnly,
        CancellationToken ct) => transactions.RunAsync<RepairFileRead?>(actor, async fresh =>
    {
        var ready = db.Attachments.AsNoTracking().Where(row => row.Id == id && row.State == FileState.Ready);
        var parent = await ready.Select(row => row.RepairRequestId ?? db.WorkEvents
            .Where(e => e.Id == row.WorkEventId && e.RepairRequestId != null &&
                (e.Kind == WorkEventKind.Comment || e.Kind == WorkEventKind.ResultSubmitted))
            .Select(e => e.RepairRequestId).SingleOrDefault()).SingleOrDefaultAsync(ct);
        if (parent is null) return null;
        await LockRepairAsync(fresh.Account, parent.Value, ct);
        var file = await ready.Where(row => row.RepairRequestId == parent || db.WorkEvents.Any(e => e.Id == row.WorkEventId &&
            e.RepairRequestId == parent && (e.Kind == WorkEventKind.ResultSubmitted || e.Kind == WorkEventKind.Comment &&
            !db.WorkEvents.Any(hidden => hidden.RelatedEventId == e.Id && hidden.Kind == WorkEventKind.CommentHidden))))
            .Select(row => new EquipmentFile(row.Id, row.OriginalName, row.MediaType)).SingleOrDefaultAsync(ct);
        if (file is null) throw RepairAccess.Missing();
        var image = PrivateFiles.IsImage(file.MediaType);
        if (thumbnailOnly && !image) throw RepairAccess.Missing();
        var thumbnail = preview && image;
        return new(file, await storage.OpenAsync(file.Id, file.MediaType, thumbnail, ct), thumbnail);
    }, ct, write: false);

    internal async Task<RepairRequest> LockRepairAsync(AccountAccess account, long id, CancellationToken ct, bool hide = false)
    {
        if (!await db.VisibleRepairs(account).AnyAsync(item => item.Id == id, ct))
            throw RepairAccess.Missing();
        if (hide)
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.repair_requests WHERE id = {id} FOR NO KEY UPDATE", ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.repair_requests WHERE id = {id} FOR SHARE", ct);
        var repair = await db.RepairRequests.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, ct);
        return repair is null || !account.ReadRepair(repair) ? throw RepairAccess.Missing() : repair;
    }

    private async Task<Equipment> LockSelectionAsync(EquipmentActor actor, long id, CancellationToken ct)
    {
        try
        {
            var machine = await transactions.LockEquipmentAsync(actor, id, null, ct);
            if (!queries.ConfirmedSelection(actor.Account, machine))
                throw RepairAccess.Missing();
            await proof.EnsureAsync(machine, [], null, ct);
            return machine;
        }
        catch (EquipmentProblem)
        {
            throw new EquipmentProblem("Оборудование больше недоступно для создания заявки. Выберите рабочий паспорт повторно.",
                "EquipmentId", 409);
        }
    }

    private async Task<RepairCreation?> ReceiptAsync(AccountAccess account, JsonElement? value, CancellationToken ct)
    {
        if (value is not { } receipt || !receipt.TryGetProperty("id", out var id) || !id.TryGetInt64(out var key))
            return null;
        var repair = await db.VisibleRepairs(account).Where(row => row.Id == key && row.AuthorId == account.Id)
            .Select(row => new RepairReceipt(row.Id, row.Number)).SingleOrDefaultAsync(ct);
        if (repair == null) return null;
        var origin = receipt.TryGetProperty("maintenance", out var context) && context.ValueKind == JsonValueKind.Object
            ? context.Deserialize<MaintenanceRepairReturn>() : null;
        return new RepairCreation(repair.Id, repair.Number, origin);
    }

    private void AddEvent(EquipmentActor actor, long id, string kind, DateTime now, object values, string? reason = null) =>
        db.WorkEvents.Add(new WorkEvent
        {
            RepairRequestId = id, Kind = kind, ActorId = actor.Account.Id, ActorName = actor.Account.FullName,
            OccurredAt = now, CorrelationId = correlation.Id, NewValues = JsonSerializer.SerializeToElement(values), Reason = reason
        });

    private void Audit(EquipmentActor actor, long id, string action) =>
        accounts.Audit(action, "Succeeded", correlation.Id, actor.Account.Id, actor.Account.FullName, "RepairRequest", id);

    private static void RequireCreator(AccountAccess account)
    {
        if (!RepairAccess.CanCreate(account)) throw EquipmentTransactions.Denied();
    }
}

public sealed record RepairReceipt(long Id, string Number);
public sealed record RepairCreation(long Id, string Number, MaintenanceRepairReturn? Maintenance);
public sealed record RepairFileRead(EquipmentFile File, Stream? Stream, bool Thumbnail);
