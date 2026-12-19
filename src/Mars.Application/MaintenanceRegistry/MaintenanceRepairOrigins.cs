using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed record MaintenanceRepairReturn(long TaskId, int Position, long EquipmentId, string ReturnUrl);
public sealed record MaintenanceRepairPrefill(long EquipmentId, Guid CommandId, string Subject, string Description, string Back);

public sealed class MaintenanceRepairOrigins(MarsDbContext db, EquipmentTransactions transactions,
    IDataProtectionProvider protection)
{
    private readonly ITimeLimitedDataProtector protector = protection
        .CreateProtector("Mars.Maintenance.RepairOrigin.v1").ToTimeLimitedDataProtector();

    public Task<string> IssueAsync(EquipmentActor actor, long taskId, int position, string returnUrl, CancellationToken ct) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var task = await ReadWorkAsync(fresh, taskId, ct);
            RequireIssue(task, position);
            var source = new MaintenanceRepairReturn(task.Id, position, task.EquipmentId, returnUrl);
            return protector.Protect(JsonSerializer.Serialize(new Origin(fresh.Account.Id, task.Version, Guid.NewGuid(), source)),
                TimeSpan.FromMinutes(30));
        }, ct, write: false);

    public Task<MaintenanceRepairPrefill> PrefillAsync(EquipmentActor actor, string token, HttpContext context,
        CancellationToken ct) => transactions.RunAsync(actor, async fresh =>
    {
        var origin = Open(token, fresh.Account.Id);
        var task = await ReadWorkAsync(fresh, origin.Source.TaskId, ct);
        if (task.Version != origin.Version || task.EquipmentId != origin.Source.EquipmentId)
            throw Changed();
        var issue = RequireIssue(task, origin.Source.Position);
        var description = issue.Explanation!;
        if (description.EnumerateRunes().Count() < 20)
            description = "При техническом обслуживании выявлена проблема: " + description;
        var subject = "ТО: " + string.Concat(issue.Description.ReplaceLineEndings(" ").EnumerateRunes().Take(140));
        return new MaintenanceRepairPrefill(task.EquipmentId, origin.CommandId, subject, description,
            IssueUrl(context, origin.Source));
    }, ct, write: false);

    internal async Task<MaintenanceRepairReturn> RequireForCreateAsync(EquipmentActor fresh, string token,
        long equipmentId, Guid commandId, CancellationToken ct)
    {
        var origin = Open(token, fresh.Account.Id);
        if (origin.Source.EquipmentId != equipmentId || origin.CommandId != commandId)
            throw Changed();
        await ReadWorkAsync(fresh, origin.Source.TaskId, ct);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM mars.maintenance_tasks WHERE id = {origin.Source.TaskId} FOR SHARE", ct);
        var task = await ReadWorkAsync(fresh, origin.Source.TaskId, ct);
        if (task.Version != origin.Version || task.EquipmentId != equipmentId)
            throw Changed();
        RequireIssue(task, origin.Source.Position);
        return origin.Source;
    }

    public Task<string?> ReturnAfterCreateAsync(EquipmentActor actor, MaintenanceRepairReturn source, long repairId,
        HttpContext context, CancellationToken ct) => transactions.RunAsync<string?>(actor, async fresh =>
    {
        var task = await db.VisibleMaintenance(fresh.Account).SingleOrDefaultAsync(row => row.Id == source.TaskId, ct);
        if (task == null || !MaintenanceAccess.CanExecute(fresh.Account, task) ||
            task.Status != MaintenanceStatus.InProgress || task.EquipmentId != source.EquipmentId)
            return null;
        if (!MaintenanceChecklist.Parse(task.Checklist).Any(item => item.Position == source.Position &&
            item.Outcome == MaintenanceItemOutcome.Issue))
            return null;
        if (!await MaintenanceIssueRepairs.Eligible(db, fresh.Account, task).AnyAsync(row => row.Id == repairId, ct))
            return null;
        return QueryHelpers.AddQueryString(IssueUrl(context, source), "createdRepair", repairId.ToString(CultureInfo.InvariantCulture));
    }, ct, write: false);

    public async Task<string?> CancelDestinationAsync(EquipmentActor actor, string? token, HttpContext context, CancellationToken ct)
    {
        if (token == null) return null;
        try
        {
            var source = Open(token, actor.Account.Id).Source;
            return await transactions.RunAsync(actor, async fresh =>
            {
                var task = await db.VisibleMaintenance(fresh.Account, includeVoided: true)
                    .SingleOrDefaultAsync(row => row.Id == source.TaskId, ct);
                if (task == null) return MaintenanceNavigation.Base(context);
                return task.Status == MaintenanceStatus.InProgress && task.VoidedAt == null &&
                    MaintenanceAccess.CanExecute(fresh.Account, task) &&
                    MaintenanceChecklist.Parse(task.Checklist).Any(item => item.Position == source.Position &&
                        item.Outcome == MaintenanceItemOutcome.Issue)
                    ? IssueUrl(context, source) : MaintenanceNavigation.Detail(context, task.Id, source.ReturnUrl);
            }, ct, write: false);
        }
        catch (EquipmentProblem) { return MaintenanceNavigation.Base(context); }
    }

    internal static EquipmentProblem Changed() => new(
        "Задание изменилось или связь устарела. Вернитесь к заданию и заново откройте форму заявки.",
        "MaintenanceOrigin", 409);

    private async Task<MaintenanceTask> ReadWorkAsync(EquipmentActor actor, long taskId, CancellationToken ct)
    {
        var account = actor.Account;
        var task = await db.VisibleMaintenance(account).SingleOrDefaultAsync(row => row.Id == taskId, ct)
            ?? throw EquipmentTransactions.Missing();
        if (!MaintenanceAccess.CanExecute(account, task) || !RepairAccess.CanCreate(account))
            throw EquipmentTransactions.Denied();
        if (task.Status != MaintenanceStatus.InProgress)
            throw Changed();
        return task;
    }

    private static MaintenanceChecklistItem RequireIssue(MaintenanceTask task, int position) =>
        MaintenanceChecklist.Parse(task.Checklist).SingleOrDefault(item =>
            item.Position == position && item.Outcome == MaintenanceItemOutcome.Issue) ?? throw Changed();

    private Origin Open(string token, long actorId)
    {
        try
        {
            if (token.Length is > 0 and <= 4096 &&
                JsonSerializer.Deserialize<Origin>(protector.Unprotect(token)) is { } origin &&
                origin.ActorId == actorId && origin.CommandId != Guid.Empty && origin.Source.Position is >= 1 and <= 30)
                return origin;
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException) { }
        throw Changed();
    }

    private static string IssueUrl(HttpContext context, MaintenanceRepairReturn source) =>
        QueryHelpers.AddQueryString(MaintenanceNavigation.Detail(context, source.TaskId, source.ReturnUrl),
            "repairFor", source.Position.ToString(CultureInfo.InvariantCulture));

    private sealed record Origin(long ActorId, uint Version, Guid CommandId, MaintenanceRepairReturn Source);
}
