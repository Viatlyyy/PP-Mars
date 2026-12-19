using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenanceTemplateCommands(MarsDbContext db, EquipmentTransactions transactions,
    AccountTransactions audit, RequestCorrelation correlation, MaintenancePlanningProofs proofs,
    ILogger<MaintenanceTemplateCommands> logger)
{
    internal static string Operation(long? id, bool archive) =>
        archive ? "Maintenance.TemplateArchive" : id is null ? "Maintenance.TemplateCreate" : "Maintenance.TemplateEdit";

    internal IQueryable<MaintenanceTemplate> Visible(EquipmentActor actor)
    {
        var scope = actor.Account.Sites.Select(site => site.Id).ToArray();
        return db.MaintenanceTemplates.Where(row => scope.Contains(row.SiteId));
    }

    public async Task<long> SaveAsync(EquipmentActor actor, long? id, bool archive, MaintenanceTemplateInput input,
        CancellationToken cancellation)
    {
        try
        {
            return await transactions.RunAsync(actor, fresh => SaveInTransaction(fresh, id, archive, input, cancellation),
                cancellation, write: false);
        }
        catch (Exception error) when (error.GetBaseException() is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation or PostgresErrorCodes.CheckViolation or PostgresErrorCodes.ForeignKeyViolation } postgres)
        {
            logger.LogWarning("Maintenance template database guard {Correlation} {SqlState} {Constraint}",
                correlation.Id, postgres.SqlState, postgres.ConstraintName);
            if (postgres.SqlState == PostgresErrorCodes.UniqueViolation)
                throw new EquipmentProblem("Шаблон с этим названием уже существует на участке.", "Name", StatusCodes.Status409Conflict);
            throw new EquipmentProblem("Не удалось сохранить шаблон. Проверьте поля и актуальность участка.",
                status: StatusCodes.Status409Conflict);
        }
    }

    private async Task<long> SaveInTransaction(EquipmentActor actor, long? id, bool archive, MaintenanceTemplateInput input,
        CancellationToken ct)
    {
        MaintenancePlanningCommands.RequireCoordinator(actor);
        if (id is { } templateId && !await Visible(actor).AnyAsync(row => row.Id == templateId, ct))
            throw EquipmentTransactions.Missing();
        if (input.SiteId is { } submitted && !actor.Account.Includes(submitted))
            throw EquipmentTransactions.Missing();

        var reason = archive ? MaintenancePlanningRules.Reason(input.ArchiveReason, "ArchiveReason") : null;
        var name = archive ? null : EquipmentProof.Text(input.Name, 3, 150, "Name", required: true);
        var type = archive ? null : EquipmentProof.Text(input.EquipmentType, 0, 100, "EquipmentType");
        var items = archive ? null : MaintenanceChecklist.New(input.Items, input.ConfirmDuplicateItems);
        var operation = Operation(id, archive);
        var hash = EquipmentTransactions.Hash(new { id, archive, input.SiteId, input.VersionProof, name, type, items, reason });
        var prior = await transactions.LockCommandAsync(actor, operation, input.CommandId, ct);
        if (prior is not null)
        {
            var storedId = await ReadAuthorizedReceipt(actor, id, prior, ct);
            EquipmentTransactions.VerifyCommandPayload(prior, hash);
            return storedId;
        }

        MaintenanceTemplate row;
        object? before = null;
        if (id is { } key)
        {
            var scope = actor.Account.Sites.Select(site => site.Id).ToArray();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.maintenance_templates WHERE id = {key} AND site_id = ANY({scope}) FOR UPDATE", ct);
            row = await Visible(actor).SingleOrDefaultAsync(item => item.Id == key, ct)
                ?? throw EquipmentTransactions.Missing();
            if (input.SiteId is { } sentSite && sentSite != row.SiteId)
                throw EquipmentTransactions.Missing();
            if (!row.IsActive || !proofs.MatchesTemplate(actor.Account.Id, row, input.VersionProof))
                throw EquipmentTransactions.Conflict();
            before = Snapshot(row);
            if (archive)
                row.IsActive = false;
            else
            {
                var checklist = MaintenanceChecklist.ReplaceDraft(row.Checklist, items!, allowEmpty: true);
                if (checklist is null && row.Name == name && row.EquipmentType == type)
                    throw new EquipmentProblem("Данные шаблона совпадают с сохранёнными.");
                row.Name = name!;
                row.EquipmentType = type;
                if (checklist is { } updated)
                    row.Checklist = updated;
            }
        }
        else
        {
            if (archive)
                throw EquipmentTransactions.Missing();
            var site = input.SiteId ?? throw new EquipmentProblem("Укажите участок.", "SiteId");
            row = new MaintenanceTemplate { SiteId = site, Name = name!, EquipmentType = type,
                Checklist = MaintenanceChecklist.Serialize(items!) };
            db.MaintenanceTemplates.Add(row);
        }
        await db.SaveChangesAsync(ct);
        audit.Audit(operation, "Succeeded", correlation.Id, actor.Account.Id, actor.Account.FullName,
            "MaintenanceTemplate", row.Id, JsonSerializer.SerializeToElement(new { before, after = Snapshot(row), reason }));
        transactions.AddCommand(actor, operation, input.CommandId, hash, new { row.Id });
        return row.Id;
    }

    public Task<long?> FindReceiptAsync(EquipmentActor actor, long? id, bool archive, Guid key, CancellationToken cancellation) =>
        transactions.RunAsync<long?>(actor, async fresh =>
        {
            MaintenancePlanningCommands.RequireCoordinator(fresh);
            if (id is { } templateId && !await Visible(fresh).AnyAsync(row => row.Id == templateId, cancellation))
                throw EquipmentTransactions.Missing();
            var prior = await transactions.LockCommandAsync(fresh, Operation(id, archive), key, cancellation);
            return prior is null ? null : await ReadAuthorizedReceipt(fresh, id, prior, cancellation);
        }, cancellation, write: false);

    private async Task<long> ReadAuthorizedReceipt(EquipmentActor actor, long? id, WorkEvent prior, CancellationToken ct)
    {
        var resultId = prior.NewValues!.Value.GetProperty("Id").GetInt64();
        if (!await Visible(actor).AnyAsync(row => row.Id == resultId, ct))
            throw EquipmentTransactions.Missing();
        if (id is not null && id != resultId)
            throw new EquipmentProblem("Этот ключ использован для другого шаблона.", "CommandId", StatusCodes.Status409Conflict);
        return resultId;
    }

    private static object Snapshot(MaintenanceTemplate row) => new
    {
        site_id = row.SiteId, name = row.Name, equipment_type = row.EquipmentType, is_active = row.IsActive, checklist = row.Checklist
    };
}
