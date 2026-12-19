using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Files;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.EquipmentRegistry;

public sealed class EquipmentCommands(MarsDbContext db, EquipmentTransactions transactions, EquipmentProof proof,
    PrivateFiles files, TimeProvider time)
{
    public async Task<long> CreateAsync(EquipmentActor actor, bool reference, EquipmentInput input, CancellationToken cancellation)
    {
        RequireInitialWrite(actor, reference);
        var file = await PrepareAsync(input, cancellation);
        var mode = reference ? EquipmentMode.Reference : EquipmentMode.Working;
        var hash = Payload(reference ? "reference" : "create", null, input, file);
        return await transactions.RunAsync(actor, async fresh =>
        {
            RequireInitialWrite(fresh, reference);
            const string operation = "CreateEquipment";
            if (await transactions.FindCommandAsync(fresh, operation, input.CommandId, hash, cancellation) is { NewValues: { } replay })
            {
                var id = replay.GetProperty("id").GetInt64();
                await transactions.LockEquipmentAsync(fresh, id, null, cancellation);
                return id;
            }
            if (file is not null)
                await files.LockForCommitAsync(db, [file], cancellation);

            var machine = new Equipment { Name = "", Mode = mode, SiteId = input.SiteId, InventoryNumber = Inventory(input.InventoryNumber) };
            ApplyDetails(machine, input);
            if (reference && machine.Condition is not null)
                throw new EquipmentProblem("Справочное упоминание не подтверждает текущее состояние.", "Condition");
            await ValidateMachineAsync(fresh, machine, cancellation);
            var source = await proof.BuildAsync(fresh, machine, input.Source, file, cancellation);
            await proof.EnsureAsync(machine, [source], null, cancellation);

            db.Equipment.Add(machine);
            await db.SaveChangesAsync(cancellation);
            await AddSourceAsync(fresh, machine, source, file, cancellation);
            transactions.Event(fresh, machine.Id, WorkEventKind.Created, next: new { name = machine.Name, mode = mode.ToString() });
            transactions.Audit(fresh, machine.Id, operation, "Succeeded",
                new { mode = mode.ToString(), siteId = machine.SiteId, inventoryNumber = machine.InventoryNumber });
            transactions.AddCommand(fresh, operation, input.CommandId, hash, new { id = machine.Id });
            return machine.Id;
        }, cancellation);
    }

    public async Task<long> ChangeAsync(EquipmentActor actor, long id, string command, EquipmentInput input,
        CancellationToken cancellation)
    {
        RequireInitialWrite(actor, command is "promote" or "demote");
        EquipmentTransactions.RequireVersion(input.Version);
        var hasSource = command is "edit" or "site" or "inventory" or "promote" or "restore" or "source";
        var file = hasSource ? await PrepareAsync(input, cancellation) : null;
        var replayable = command == "source" || file is not null;
        var operation = Action(command);
        var hash = replayable ? Payload(command, id, input, file) : null;
        return await transactions.RunAsync(actor, async fresh =>
        {
            RequireInitialWrite(fresh, command is "promote" or "demote");
            if (replayable && await transactions.FindCommandAsync(fresh, operation, input.CommandId, hash!, cancellation)
                is { NewValues: { } replay })
            {
                var recordedId = replay.GetProperty("id").GetInt64();
                await transactions.LockEquipmentAsync(fresh, recordedId, null, cancellation);
                return recordedId;
            }
            var machine = await transactions.LockEquipmentAsync(fresh, id, input.Version, cancellation);
            if (machine.Mode == EquipmentMode.Reference && command is not ("source" or "promote" or "restore"))
                throw EquipmentTransactions.Denied();
            if (machine.IsArchived && command != "restore")
                throw new EquipmentProblem("Восстановите паспорт из архива перед изменением.");
            if (file is not null)
                await files.LockForCommitAsync(db, [file], cancellation);

            var before = EquipmentProof.Facts(machine);
            var oldMode = machine.Mode;
            var oldArchive = machine.IsArchived;
            var oldNotes = machine.Notes;
            var oldConditionNotes = machine.ConditionNotes;
            var reason = EquipmentProof.Text(input.Reason, 1, 2000, "Reason",
                required: command is "site" or "inventory" or "promote" or "demote" or "archive" or "restore");
            if (command is "site" or "inventory" or "promote" or "demote" or "archive" or "restore" && !input.Confirmed)
                throw new EquipmentProblem("Подтвердите действие и его последствия.", "Confirmed");

            switch (command)
            {
                case "edit":
                    ApplyDetails(machine, input);
                    break;
                case "site":
                    machine.SiteId = input.SiteId;
                    machine.CustodianId = input.CustodianId;
                    break;
                case "inventory":
                    machine.InventoryNumber = Inventory(input.InventoryNumber);
                    break;
                case "promote":
                    if (machine.Mode != EquipmentMode.Reference)
                        throw new EquipmentProblem("Паспорт уже находится в рабочем режиме.");
                    machine.Mode = EquipmentMode.Working;
                    machine.SiteId = input.SiteId;
                    machine.InventoryNumber = Inventory(input.InventoryNumber);
                    ApplyDetails(machine, input);
                    break;
                case "demote":
                    if (machine.Mode != EquipmentMode.Working)
                        throw new EquipmentProblem("Паспорт уже является справочным упоминанием.");
                    machine.Mode = EquipmentMode.Reference;
                    break;
                case "archive":
                    machine.IsArchived = true;
                    break;
                case "restore":
                    if (!machine.IsArchived)
                        throw new EquipmentProblem("Паспорт уже находится вне архива.");
                    machine.IsArchived = false;
                    break;
                case "source":
                    break;
            }
            if (!Equals(before["site_id"], machine.SiteId) || command is "archive" or "demote")
                await AssertNoOpenWorkAsync(fresh, machine.Id, cancellation);
            if (command is not ("archive" or "demote"))
                await ValidateMachineAsync(fresh, machine, cancellation);

            var source = hasSource && (input.Source.Present || command is "source" or "promote")
                ? await proof.BuildAsync(fresh, machine, input.Source, file, cancellation) : null;
            EquipmentProof.RequireChangedFacts(before, machine, source);
            if (command is not ("archive" or "demote"))
                await proof.EnsureAsync(machine, source is null ? [] : [source], null, cancellation);

            if (source is not null)
            {
                db.Entry(machine).Property(row => row.Notes).IsModified = true;
                await AddSourceAsync(fresh, machine, source, file, cancellation);
            }
            RecordChange(fresh, machine, before, oldMode, oldArchive, oldNotes, oldConditionNotes, reason);
            transactions.Audit(fresh, id, operation, "Succeeded", new { reason });
            if (replayable)
                transactions.AddCommand(fresh, operation, input.CommandId, hash!, new { id });
            return id;
        }, cancellation);
    }

    public Task AuditRejectedAsync(EquipmentActor actor, long? id, string action, EquipmentProblem error, CancellationToken cancellation) =>
        transactions.RunAsync(actor, fresh =>
        {
            transactions.Audit(fresh, id, action == "create" ? "CreateEquipment" : Action(action), "Denied",
                new { field = error.Field, httpStatus = error.Status });
            return Task.FromResult(true);
        }, cancellation);

    private async Task<PreparedUpload?> PrepareAsync(EquipmentInput input, CancellationToken cancellation)
    {
        if (input.Source.File is null)
            return null;
        try
        {
            return (await files.PrepareAsync([input.Source.File], cancellation)).Single();
        }
        catch (PrivateFileValidationException error)
        {
            throw new EquipmentProblem(error.Message, "Source.File");
        }
    }

    private async Task AddSourceAsync(EquipmentActor actor, Equipment machine, EquipmentSource source,
        PreparedUpload? file, CancellationToken cancellation)
    {
        source.EquipmentId = machine.Id;
        db.EquipmentSources.Add(source);
        await db.SaveChangesAsync(cancellation);
        if (file is not null)
            db.Attachments.Add(EquipmentProof.SourceAttachment(source.Id, actor, file));
        transactions.Event(actor, machine.Id, "SourceAdded",
            next: new { title = source.Title, kind = source.Kind.ToString(), source_id = source.Id });
    }

    private async Task ValidateMachineAsync(EquipmentActor actor, Equipment machine, CancellationToken cancellation)
    {
        if (machine.Mode == EquipmentMode.Working)
        {
            if (machine.InventoryNumber is null)
                throw new EquipmentProblem("Рабочему паспорту нужен инвентарный номер.", "InventoryNumber");
            if (machine.SiteId is null)
                throw new EquipmentProblem("Выберите действующий участок рабочего паспорта.", "SiteId");
            if (machine.Condition is null)
                throw new EquipmentProblem("Подтвердите работоспособность рабочего экземпляра.", "Condition");
        }
        if (machine.SiteId is { } site && (!actor.Account.Includes(site) ||
            !await db.Sites.AnyAsync(row => row.Id == site && row.IsActive, cancellation)))
            throw new EquipmentProblem("Выберите активный участок в своей области доступа.", "SiteId");
        if (machine.CustodianId is { } custodian && (machine.SiteId is not { } assignedSite ||
            !await (from user in db.Users join membership in db.UserSites on user.Id equals membership.UserId
                    where user.Id == custodian && user.IsActive && !user.TwoFactorEnabled && membership.SiteId == assignedSite &&
                        db.UserRoles.Any(role => role.UserId == user.Id)
                    select user.Id).AnyAsync(cancellation)))
            throw new EquipmentProblem("Ответственный должен быть активным сотрудником выбранного участка.", "CustodianId");
        if (machine.CommissionedOn is { } entered &&
            entered > DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), EquipmentText.Moscow).Date))
            throw new EquipmentProblem("Дата ввода не может быть позже сегодняшней даты по Москве.", "CommissionedOn");
    }

    private async Task AssertNoOpenWorkAsync(EquipmentActor actor, long id, CancellationToken cancellation)
    {
        var repairs = db.RepairRequests.Where(row => row.EquipmentId == id && EquipmentQueries.OpenRepairs.Contains(row.Status));
        var tasks = db.MaintenanceTasks.Where(row => row.EquipmentId == id && row.VoidedAt == null &&
            EquipmentQueries.OpenMaintenance.Contains(row.Status));
        if (!await repairs.AnyAsync(cancellation) && !await tasks.AnyAsync(cancellation))
            return;
        var sites = actor.Account.Sites.Select(site => site.Id).ToArray();
        var visibleRepairs = await repairs.Where(row => actor.Account.IsGlobal || sites.Contains(row.SiteId))
            .OrderBy(row => row.Id).Select(row => row.Number).Take(5).ToListAsync(cancellation);
        var visibleTasks = await tasks.Where(row => actor.Account.IsGlobal || sites.Contains(row.SiteId))
            .OrderBy(row => row.Id).Select(row => row.Title).Take(5).ToListAsync(cancellation);
        var visible = visibleRepairs.Select(number => $"заявка {number}")
            .Concat(visibleTasks.Select(title => $"ТО «{title}»")).Take(5).ToArray();
        throw new EquipmentProblem(visible.Length == 0 ? "Сначала завершите связанные открытые работы." :
            $"Сначала завершите связанные открытые работы: {string.Join(", ", visible)}.");
    }

    private static void ApplyDetails(Equipment machine, EquipmentInput input)
    {
        machine.Name = EquipmentProof.Text(input.Name, 3, 150, "Name", required: true)!;
        machine.Model = EquipmentProof.Text(input.Model, 1, 100, "Model");
        machine.SerialNumber = EquipmentProof.Text(input.SerialNumber, 1, 100, "SerialNumber");
        machine.Location = EquipmentProof.Text(input.Location, 1, 200, "Location");
        machine.CustodianId = input.CustodianId;
        machine.CommissionedOn = input.CommissionedOn;
        if (input.Condition is { } condition && !Enum.IsDefined(condition))
            throw new EquipmentProblem("Выберите допустимое состояние.", "Condition");
        machine.Condition = input.Condition;
        var requiresNotes = input.Condition is EquipmentCondition.Limited or EquipmentCondition.Stopped;
        machine.ConditionNotes = EquipmentProof.Text(input.ConditionNotes, requiresNotes ? 10 : 1, 1000,
            "ConditionNotes", requiresNotes);
        machine.Notes = EquipmentProof.Text(input.Notes, 1, 3000, "Notes");
    }

    private static string? Inventory(string? value) => EquipmentProof.Text(value, 2, 32, "InventoryNumber");

    private void RecordChange(EquipmentActor actor, Equipment machine, Dictionary<string, object?> before,
        EquipmentMode oldMode, bool oldArchive, string? oldNotes, string? oldConditionNotes, string? reason)
    {
        var next = EquipmentProof.Facts(machine);
        var altered = new Dictionary<string, object?>(StringComparer.Ordinal);
        var original = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var key in next.Keys)
        {
            if (Equals(before[key], next[key]))
                continue;
            var kind = key switch
            {
                "inventory_number" => "InventoryChanged", "site_id" => "SiteChanged",
                "condition" => "ConditionChanged", _ => null
            };
            if (kind is not null)
                ChangeEvent(kind, key, before[key], next[key]);
            else
            {
                original[key] = before[key];
                altered[key] = next[key];
            }
        }
        if (oldMode != machine.Mode)
            ChangeEvent("ModeChanged", "mode", oldMode.ToString(), machine.Mode.ToString());
        if (oldArchive != machine.IsArchived)
            ChangeEvent("ArchiveChanged", "is_archived", oldArchive, machine.IsArchived);
        if (oldNotes != machine.Notes)
        {
            original["notes"] = oldNotes;
            altered["notes"] = machine.Notes;
        }
        if (oldConditionNotes != machine.ConditionNotes)
        {
            original["condition_notes"] = oldConditionNotes;
            altered["condition_notes"] = machine.ConditionNotes;
        }
        if (altered.Count > 0)
            transactions.Event(actor, machine.Id, "PassportUpdated", original, altered, reason);

        void ChangeEvent(string kind, string key, object? old, object? value) =>
            transactions.Event(actor, machine.Id, kind, new Dictionary<string, object?> { [key] = old },
                new Dictionary<string, object?> { [key] = value }, reason);
    }

    public static bool IsAction(string? command) => command is "edit" or "site" or "inventory" or
        "promote" or "demote" or "archive" or "restore" or "source";

    private static string Action(string command) => command switch
    {
        "edit" => "EditEquipment", "site" => "TransferEquipment", "inventory" => "ChangeEquipmentInventory",
        "promote" => "ConfirmEquipmentPassport", "demote" => "DemoteEquipmentPassport",
        "archive" => "ArchiveEquipment", "restore" => "RestoreEquipment", "source" => "AddEquipmentSource",
        _ => throw EquipmentTransactions.Missing()
    };

    private static void RequireInitialWrite(EquipmentActor actor, bool adminOnly)
    {
        if (!EquipmentAccess.CanEdit(actor.Account) || adminOnly && !actor.Account.IsGlobal)
            throw EquipmentTransactions.Denied();
    }

    private static byte[] Payload(string command, long? id, EquipmentInput input, PreparedUpload? file)
    {
        var source = input.Source;
        return EquipmentTransactions.Hash(new
        {
            command, id, input.Version, Name = input.Name?.Trim(), InventoryNumber = input.InventoryNumber?.Trim(),
            Model = input.Model?.Trim(), SerialNumber = input.SerialNumber?.Trim(), input.SiteId,
            Location = input.Location?.Trim(), input.CustodianId, input.CommissionedOn, input.Condition,
            ConditionNotes = input.ConditionNotes?.Trim(), Notes = input.Notes?.Trim(), Reason = input.Reason?.Trim(), input.Confirmed,
            Source = new
            {
                source.Kind, source.Evidence, Title = source.Title?.Trim(), source.DocumentOn, source.EvidenceOn,
                SourceUrl = source.SourceUrl?.Trim(), Locator = source.Locator?.Trim(), VerificationNotes = source.VerificationNotes?.Trim(),
                Fields = source.Fields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(), source.Confirmed
            },
            File = file is null ? null : new { file.OriginalName, file.SizeBytes, file.MediaType, file.Sha256 }
        });
    }
}
