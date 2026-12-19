using System.Globalization;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.RepairRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.EquipmentRegistry;

public static class EquipmentAccess
{
    public static bool CanRead(AccountAccess account, Equipment row) =>
        row.Mode == EquipmentMode.Reference ? account.IsGlobal : account.ReadEquipment(row);

    public static bool CanEdit(AccountAccess account) =>
        account.Role is WorkRoles.Administrator or WorkRoles.RepairCoordinator;
}

public sealed class EquipmentQueries(MarsDbContext db, TimeProvider time, RepairQueries repairQueries)
{
    internal static readonly RepairStatus[] ActiveRepairs = [RepairStatus.InProgress, RepairStatus.Waiting];
    internal static readonly RepairStatus[] DueRepairs = [RepairStatus.New, .. ActiveRepairs];
    internal static readonly RepairStatus[] OpenRepairs = [.. DueRepairs, RepairStatus.Completed];
    internal static readonly MaintenanceStatus[] OpenMaintenance = MaintenanceAccess.OpenStatuses;

    public async Task<EquipmentListPage> ListAsync(AccountAccess account, string basePath, bool references,
        EquipmentQuery query, bool form, CancellationToken cancellation)
    {
        query.Normalize(references);
        var page = new EquipmentListPage(basePath, references, query)
        {
            CanEdit = EquipmentAccess.CanEdit(account), CanReadReferences = account.IsGlobal
        };
        var rows = Summaries(account).Where(row => row.Archived == query.Archived &&
            row.Mode == (references ? EquipmentMode.Reference : EquipmentMode.Working));
        if (query.SiteId is { } site)
            rows = rows.Where(row => row.SiteId == site);
        if (query.Status is { } status)
            rows = rows.Where(row => row.Badge == status);
        if (query.Attention)
            rows = rows.Where(row => row.Attention);
        if (query.Q is { Length: > 0 } search)
        {
            var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            rows = rows.Where(row => EF.Functions.ILike(EF.Functions.Collate(row.Name, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.InventoryNumber!, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.Model!, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.SerialNumber!, "und-x-icu"), pattern, "\\"));
        }
        page.Total = await rows.CountAsync(cancellation);
        query.Page = Math.Min(query.Page, page.Pages);
        var ordered = query.Sort switch
        {
            "inventory-desc" => rows.OrderByDescending(row => row.NormalizedInventoryNumber),
            "name" => rows.OrderBy(row => row.Name),
            "name-desc" => rows.OrderByDescending(row => row.Name),
            _ => rows.OrderBy(row => row.NormalizedInventoryNumber)
        };
        var openMaintenance = db.VisibleMaintenance(account).Where(task => OpenMaintenance.Contains(task.Status));
        page.Rows = await ordered.ThenBy(row => row.Id).Skip((query.Page - 1) * query.Size).Take(query.Size)
            .Select(row => new EquipmentRow(row.Id, row.InventoryNumber, row.Name, row.Model, row.Site,
                row.Badge, row.OpenRepairs, row.Attention)
            {
                NearestMaintenanceAt = references ? null : openMaintenance.Where(task => task.EquipmentId == row.Id)
                    .OrderBy(task => task.PlannedStartAt).ThenBy(task => task.Id)
                    .Select(task => (DateTime?)task.PlannedStartAt).FirstOrDefault()
            }).ToListAsync(cancellation);
        page.Sites = await SiteOptionsAsync(account, form, cancellation);
        if (form && page.CanEdit)
            page.People = await PeopleOptionsAsync(account, cancellation);
        return page;
    }

    public async Task<EquipmentDetailPage?> DetailAsync(AccountAccess account, long id, string basePath, string back,
        EquipmentDetailQuery query, CancellationToken cancellation)
    {
        query.Normalize();
        var machine = await VisibleEquipment(account).SingleOrDefaultAsync(row => row.Id == id, cancellation);
        if (machine is null)
            return null;
        var summary = await Summaries(account).SingleOrDefaultAsync(row => row.Id == id, cancellation);
        if (summary is null)
            return null;
        var mayCreateRepair = RepairAccess.CanCreate(account) && query.Tab == "repairs";
        var mayPlan = MaintenanceAccess.CanPlan(account);
        var confirmed = (mayCreateRepair || mayPlan) && repairQueries.ConfirmedSelection(account, machine) &&
            await repairQueries.HasProofAsync(machine, cancellation);
        var page = new EquipmentDetailPage(basePath, back, machine, query)
        {
            CanEdit = EquipmentAccess.CanEdit(account), CanChangeMode = account.IsGlobal,
            CanCreateRepair = mayCreateRepair && confirmed,
            CanPlanMaintenance = mayPlan && confirmed,
            Badge = summary.Badge, SiteName = summary.Site, HasRepair = summary.HasRepair,
            HasMaintenance = summary.HasMaintenance, OpenRepairs = summary.OpenRepairs
        };
        if (machine.CustodianId is { } custodian)
            page.CustodianName = await db.Users.Where(user => user.Id == custodian).Select(user => user.FullName)
                .SingleOrDefaultAsync(cancellation);

        var attachments = db.Attachments.AsNoTracking().Where(row => row.EquipmentId == id && row.State != FileState.Temporary);
        var previews = await Documents(attachments.Where(row => row.State == FileState.Ready && row.ReplacedAt == null &&
            (row.DocumentKind == EquipmentDocumentKind.Passport || row.DocumentKind == EquipmentDocumentKind.Photo &&
                db.EquipmentSources.Any(source => source.Id == row.ConfirmationSourceId && source.EquipmentId == id &&
                    EF.Functions.JsonContains(source.ConfirmedFields, "{\"photo_allowed\":true}")))))
            .ToListAsync(cancellation);
        page.Passport = previews.SingleOrDefault(row => row.Kind == EquipmentDocumentKind.Passport);
        page.Photo = previews.SingleOrDefault(row => row.Kind == EquipmentDocumentKind.Photo);
        if (page.Tab is "repairs" or "maintenance")
            await LoadNearestMaintenanceAsync(page, account, cancellation);
        switch (page.Tab)
        {
            case "repairs":
                await LoadRepairsAsync(page, account, cancellation);
                break;
            case "maintenance":
                await LoadMaintenanceHistoryAsync(page, account, cancellation);
                break;
            case "documents":
                var items = query.Older
                    ? attachments.Where(row => row.State == FileState.Ready || page.CanEdit && row.State == FileState.Hidden)
                    : attachments.Where(row => row.State == FileState.Ready && row.ReplacedAt == null);
                SetPage(page, await items.CountAsync(cancellation));
                page.Documents = await Documents(items.OrderByDescending(row => row.UploadedAt).ThenByDescending(row => row.Id)
                    .Skip(Skip(page)).Take(10)).ToListAsync(cancellation);
                break;
            case "history":
                await LoadHistoryAsync(page, cancellation);
                break;
            case "sources":
                await LoadSourcesAsync(page, cancellation);
                break;
        }
        return page;
    }

    public async Task FillOptionsAsync(EquipmentDetailPage page, AccountAccess account, CancellationToken cancellation)
    {
        page.Sites = await SiteOptionsAsync(account, true, cancellation);
        page.People = await PeopleOptionsAsync(account, cancellation);
    }

    public Task<bool> IsOwnedAttachmentAsync(long machineId, Guid fileId, CancellationToken cancellation) =>
        db.Attachments.AnyAsync(file => file.Id == fileId && file.State != FileState.Temporary &&
            (file.EquipmentId == machineId || db.EquipmentSources.Any(source =>
                source.Id == file.EquipmentSourceId && source.EquipmentId == machineId)), cancellation);

    private async Task LoadRepairsAsync(EquipmentDetailPage page, AccountAccess account, CancellationToken cancellation)
    {
        var query = page.Query;
        var repairs = db.VisibleRepairs(account).Where(row => row.EquipmentId == page.Machine.Id);
        if (query.From is { } from)
        {
            var start = ToUtc(from);
            repairs = repairs.Where(row => row.CreatedAt >= start);
        }
        if (query.To is { } to && to != DateOnly.MaxValue)
        {
            var end = ToUtc(to.AddDays(1));
            repairs = repairs.Where(row => row.CreatedAt < end);
        }
        if (query.RepairStatus is { } state)
            repairs = repairs.Where(row => row.Status == state);
        SetPage(page, await repairs.CountAsync(cancellation));
        page.Repairs = await repairs.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Skip(Skip(page)).Take(10).Select(row => new EquipmentRepairRow(row.Id, row.Number, row.Subject, row.CreatedAt, row.Status,
                db.Users.Where(user => user.Id == row.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
                db.WorkEvents.Where(item => item.RepairRequestId == row.Id && item.Kind == WorkEventKind.ResultSubmitted)
                    .OrderByDescending(item => item.EpisodeOrdinal).ThenByDescending(item => item.OccurredAt)
                    .ThenByDescending(item => item.Id).Select(item => (DateTime?)item.OccurredAt).FirstOrDefault()))
            .ToListAsync(cancellation);
        var terminal = page.Repairs.Where(row => !DueRepairs.Contains(row.Status)).Select(row => row.Id).ToArray();
        var names = await RepairActualNames.ReadAsync(db, terminal, cancellation);
        page.Repairs = page.Repairs.Select(row => names.TryGetValue(row.Id, out var name) && name.CurrentCycle
            ? row with { Assignee = name.Actual ?? "Не зафиксировано" }
            : row.Status is RepairStatus.Completed or RepairStatus.Closed
                ? row with { Assignee = "Не зафиксировано" } : row).ToArray();
    }

    private async Task LoadHistoryAsync(EquipmentDetailPage page, CancellationToken cancellation)
    {
        var events = db.WorkEvents.AsNoTracking().Where(row => row.EquipmentId == page.Machine.Id && row.Kind != WorkEventKind.Command);
        SetPage(page, await events.CountAsync(cancellation));
        var entries = await events.OrderByDescending(row => row.OccurredAt).ThenByDescending(row => row.Id)
            .Skip(Skip(page)).Take(10).Select(row => new
            {
                row.Id, row.OccurredAt, row.ActorName, row.Kind, row.Reason, row.PreviousValues, row.NewValues
            }).ToListAsync(cancellation);
        page.History = entries.Select(row => new EquipmentHistoryRow(row.Id, row.OccurredAt, row.ActorName,
            HistoryName(row.Kind), row.Reason, Facts(row.PreviousValues), Facts(row.NewValues))).ToArray();
    }

    private async Task LoadSourcesAsync(EquipmentDetailPage page, CancellationToken cancellation)
    {
        var sources = db.EquipmentSources.AsNoTracking().Where(row => row.EquipmentId == page.Machine.Id);
        SetPage(page, await sources.CountAsync(cancellation));
        var entries = await sources.OrderByDescending(row => row.VerifiedAt).ThenByDescending(row => row.Id)
            .Skip(Skip(page)).Take(10).Select(row => new
            {
                row.Id, row.Kind, row.Evidence, row.Title, row.DocumentOn, row.EvidenceOn, row.SourceUrl,
                row.Locator, row.VerifiedAt, row.VerificationNotes, row.ConfirmedFields,
                Verifier = db.Users.Where(user => user.Id == row.VerifiedById).Select(user => user.FullName).Single(),
                File = db.Attachments.Where(file => file.EquipmentSourceId == row.Id && file.State == FileState.Ready)
                    .Select(file => (Guid?)file.Id).FirstOrDefault()
            }).ToListAsync(cancellation);
        page.Sources = entries.Select(row => new EquipmentSourceRow(row.Id, row.Kind, row.Evidence, row.Title, row.DocumentOn,
            row.EvidenceOn, EquipmentProof.SafeUrl(row.SourceUrl), row.Locator, row.VerifiedAt, row.Verifier,
            row.VerificationNotes, Facts(row.ConfirmedFields), row.File)).ToArray();
    }

    private IQueryable<EquipmentDocumentRow> Documents(IQueryable<Attachment> items) => items.Select(row =>
        new EquipmentDocumentRow(row.Id, row.DocumentKind, row.DocumentTitle, row.DocumentRevision, row.OriginalName,
            row.MediaType, row.SizeBytes, db.Users.Where(user => user.Id == row.UploadedById).Select(user => user.FullName).Single(),
            row.UploadedAt, row.ReplacedAt, row.State, row.HiddenAt,
            db.Users.Where(user => user.Id == row.HiddenById).Select(user => user.FullName).FirstOrDefault(),
            row.HiddenReason, row.EquipmentSourceId));

    private async Task<IReadOnlyList<EquipmentSiteOption>> SiteOptionsAsync(AccountAccess account, bool active,
        CancellationToken cancellation)
    {
        var siteIds = account.Sites.Select(site => site.Id).ToArray();
        return await db.Sites.AsNoTracking().Where(site => (account.IsGlobal || siteIds.Contains(site.Id)) && (!active || site.IsActive))
            .OrderBy(site => site.Name).ThenBy(site => site.Id).Select(site => new EquipmentSiteOption(site.Id, site.Name))
            .ToListAsync(cancellation);
    }

    private async Task<IReadOnlyList<EquipmentPersonOption>> PeopleOptionsAsync(AccountAccess account, CancellationToken cancellation)
    {
        var siteIds = account.Sites.Select(site => site.Id).ToArray();
        var memberships = from link in db.UserSites join site in db.Sites on link.SiteId equals site.Id
                          where site.IsActive && (account.IsGlobal || siteIds.Contains(site.Id))
                          select link;
        return await db.Users.AsNoTracking().Where(user => user.IsActive && !user.TwoFactorEnabled &&
                db.UserRoles.Any(role => role.UserId == user.Id) && memberships.Any(link => link.UserId == user.Id))
            .OrderBy(user => user.FullName).ThenBy(user => user.Id).Select(user => new EquipmentPersonOption(user.Id,
                user.FullName, memberships.Where(link => link.UserId == user.Id).OrderBy(link => link.SiteId)
                    .Select(link => link.SiteId).ToArray())).ToListAsync(cancellation);
    }

    private IQueryable<Equipment> VisibleEquipment(AccountAccess account)
    {
        var siteIds = account.Sites.Select(site => (long?)site.Id).ToArray();
        return db.Equipment.AsNoTracking().Where(row => account.IsGlobal ||
            row.Mode == EquipmentMode.Working && siteIds.Contains(row.SiteId));
    }

    private async Task LoadNearestMaintenanceAsync(EquipmentDetailPage page, AccountAccess account, CancellationToken ct)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var nearest = await db.VisibleMaintenance(account)
            .Where(task => task.EquipmentId == page.Machine.Id && OpenMaintenance.Contains(task.Status))
            .OrderBy(task => task.PlannedStartAt).ThenBy(task => task.Id)
            .Select(task => new
            {
                Row = new EquipmentMaintenanceRow(task.Id, task.Title, task.PlannedStartAt, task.PlannedEndAt,
                    task.Status, db.Users.Where(user => user.Id == task.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
                    false, task.PlannedEndAt < now), task.Checklist
            }).FirstOrDefaultAsync(ct);
        if (nearest is null)
            return;
        page.NearestMaintenance = nearest.Row;
        try
        {
            page.NearestChecklist = MaintenanceChecklist.Parse(nearest.Checklist)
                .Take(3).Select(item => item.Description).ToArray();
        }
        catch (EquipmentProblem)
        {
        }
    }

    private async Task LoadMaintenanceHistoryAsync(EquipmentDetailPage page, AccountAccess account, CancellationToken ct)
    {
        var rows = db.VisibleMaintenance(account, includeVoided: true).Where(task => task.EquipmentId == page.Machine.Id);
        if (page.Query.From is { } from)
        {
            var start = RepairDates.StartUtc(from);
            rows = rows.Where(task => task.PlannedStartAt >= start);
        }
        if (page.Query.To is { } to)
        {
            var end = RepairDates.EndUtc(to);
            rows = rows.Where(task => task.PlannedStartAt < end);
        }
        if (page.Query.MaintenanceStatus is { } status)
            rows = rows.Where(task => task.Status == status);
        SetPage(page, await rows.CountAsync(ct));

        var now = time.GetUtcNow().UtcDateTime;
        page.MaintenanceHistory = await rows.OrderByDescending(task => task.PlannedStartAt).ThenByDescending(task => task.Id)
            .Skip(Skip(page)).Take(10).Select(task => new EquipmentMaintenanceRow(task.Id, task.Title, task.PlannedStartAt,
                task.PlannedEndAt, task.Status, db.Users.Where(user => user.Id == task.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
                task.VoidedAt != null, task.VoidedAt == null && OpenMaintenance.Contains(task.Status) && task.PlannedEndAt < now))
            .ToArrayAsync(ct);
    }

    private IQueryable<Summary> Summaries(AccountAccess account)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var repairs = db.VisibleRepairs(account);
        var tasks = db.VisibleMaintenance(account);
        return from row in VisibleEquipment(account)
               let hasRepair = repairs.Any(repair => repair.EquipmentId == row.Id && ActiveRepairs.Contains(repair.Status))
               let hasMaintenance = tasks.Any(task => task.EquipmentId == row.Id && task.Status == MaintenanceStatus.InProgress)
               select new Summary
               {
                   Id = row.Id, SiteId = row.SiteId, Name = row.Name, InventoryNumber = row.InventoryNumber,
                   NormalizedInventoryNumber = row.NormalizedInventoryNumber, Model = row.Model,
                   SerialNumber = row.SerialNumber, Archived = row.IsArchived, Mode = row.Mode,
                   Site = db.Sites.Where(site => site.Id == row.SiteId).Select(site => site.Name).FirstOrDefault(),
                   HasRepair = hasRepair, HasMaintenance = hasMaintenance,
                   OpenRepairs = row.Mode == EquipmentMode.Reference ? 0 :
                       repairs.Count(repair => repair.EquipmentId == row.Id && OpenRepairs.Contains(repair.Status)),
                   Badge = row.IsArchived ? EquipmentBadge.Archived : row.Mode == EquipmentMode.Reference ? EquipmentBadge.Reference :
                       row.Condition == EquipmentCondition.Stopped ? EquipmentBadge.Stopped :
                       hasMaintenance ? EquipmentBadge.Maintenance : hasRepair ? EquipmentBadge.Repair :
                       row.Condition == EquipmentCondition.Limited ? EquipmentBadge.Limited : EquipmentBadge.Operational,
                   Attention = row.Mode == EquipmentMode.Working && !row.IsArchived &&
                       (row.Condition == EquipmentCondition.Stopped || row.Condition == EquipmentCondition.Limited || hasRepair ||
                        repairs.Any(repair => repair.EquipmentId == row.Id && DueRepairs.Contains(repair.Status) && repair.DeadlineAt < now) ||
                        tasks.Any(task => task.EquipmentId == row.Id && OpenMaintenance.Contains(task.Status) && task.PlannedEndAt < now))
               };
    }

    private static void SetPage(EquipmentDetailPage page, int count)
    {
        page.Total = count;
        page.Query.Page = Math.Min(page.Query.Page, page.Pages);
    }

    private static int Skip(EquipmentDetailPage page) => (page.Query.Page - 1) * 10;
    private static DateTime ToUtc(DateOnly date) => TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), EquipmentText.Moscow);

    private static EquipmentFactRow[] Facts(JsonElement? json) => json is { ValueKind: JsonValueKind.Object } value
        ? value.EnumerateObject().Select(item => new EquipmentFactRow(FactName(item.Name), FactValue(item.Name, item.Value)))
            .Where(item => item.Name.Length > 0).ToArray() : [];

    private static string FactName(string key) => EquipmentText.Facts.TryGetValue(key, out var label) ? label : key switch
    {
        "mode" => "Режим", "is_archived" => "Архив", "condition_notes" => "Примечание о состоянии",
        "notes" => "Примечания", "title" => "Название", "revision" => "Версия",
        "kind" or "document_kind" => "Вид", _ => ""
    };

    private static string HistoryName(string key) => key switch
    {
        WorkEventKind.Created => "Создан паспорт", "ModeChanged" => "Изменён режим паспорта",
        "ArchiveChanged" => "Изменён архивный статус", "SiteChanged" => "Изменён участок",
        "InventoryChanged" => "Изменён инвентарный номер", "ConditionChanged" => "Обновлена работоспособность",
        "PassportUpdated" => "Обновлён паспорт", "SourceAdded" => "Добавлен источник",
        "DocumentAdded" => "Добавлен документ", "DocumentReplaced" => "Заменён документ",
        "DocumentHidden" => "Скрыт документ", _ => "Запись истории паспорта"
    };

    private static string FactValue(string key, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Null)
            return EquipmentText.Unknown;
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return value.GetBoolean() ? "Да" : "Нет";
        var text = value.ToString();
        return key switch
        {
            "condition" when Enum.TryParse<EquipmentCondition>(text, out var condition) => EquipmentText.Condition(condition),
            "commissioned_on" when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var date) => EquipmentText.Date(date),
            "mode" => text == "Working" ? "Рабочий паспорт" : "Справочное упоминание",
            "site_id" or "custodian_id" => $"№ {text}",
            _ => text
        };
    }

    private sealed class Summary
    {
        public long Id { get; init; }
        public long? SiteId { get; init; }
        public string Name { get; init; } = "";
        public string? InventoryNumber { get; init; }
        public string? NormalizedInventoryNumber { get; init; }
        public string? Model { get; init; }
        public string? SerialNumber { get; init; }
        public string? Site { get; init; }
        public EquipmentMode Mode { get; init; }
        public EquipmentBadge Badge { get; init; }
        public int OpenRepairs { get; init; }
        public bool Archived { get; init; }
        public bool Attention { get; init; }
        public bool HasRepair { get; init; }
        public bool HasMaintenance { get; init; }
    }
}
