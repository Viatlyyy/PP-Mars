using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenanceQueries(MarsDbContext db, TimeProvider time, MaintenanceDiscussion discussion)
{
    internal static DateOnly MoscowDate(DateTimeOffset utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utc, EquipmentText.Moscow).DateTime);

    public DateOnly Today => MoscowDate(time.GetUtcNow());

    public MaintenancePage Empty(EquipmentActor actor, MaintenanceFilter filter, string message)
    {
        var now = time.GetUtcNow();
        return new(filter, MoscowDate(now), now.UtcDateTime, MaintenanceAccess.CanPlan(actor.Account), 0,
            new([], null, null), [], [], Error: message);
    }

    public async Task<MaintenancePage> ReadAsync(EquipmentActor actor, MaintenanceFilter filter, CancellationToken ct)
    {
        var account = actor.Account;
        var now = time.GetUtcNow();
        var today = MoscowDate(now);
        var visible = db.VisibleMaintenance(account, filter.History);
        var options = await OptionsAsync(account, visible, filter, ct);
        var tasks = FilterAsync(account, visible, filter);
        var projected = ProjectRows(account, tasks);

        if (filter.IsCalendar)
        {
            var dates = Enumerable.Range(0, filter.End.Day).Select(filter.Start.AddDays).ToArray();
            var starts = dates.Select(RepairDates.StartUtc).ToArray();
            var ends = dates.Select(RepairDates.EndUtc).ToArray();
            var boundaries = db.Database.SqlQuery<DayBoundary>($"""
                SELECT d.day_number AS "DayNumber", d.starts AS "Start", d.ends AS "End"
                FROM unnest({dates.Select(day => day.DayNumber).ToArray()}, {starts}, {ends}) d(day_number, starts, ends)
                """);
            var window = await (from boundary in boundaries
                from row in projected.Where(row => row.StartAt >= boundary.Start && row.StartAt < boundary.End)
                    .OrderBy(row => row.StartAt).ThenBy(row => row.Id).Take(3).DefaultIfEmpty()
                orderby boundary.DayNumber, row.StartAt, row.Id
                select new
                {
                    boundary.DayNumber, Row = row,
                    Count = tasks.Count(task => task.PlannedStartAt >= boundary.Start && task.PlannedStartAt < boundary.End)
                }).TagWith("Maintenance calendar: bounded day rows and counts in one snapshot").ToListAsync(ct);
            var days = window.GroupBy(row => row.DayNumber).Select(day =>
                new MaintenanceDay(DateOnly.FromDayNumber(day.Key), day.First().Count,
                    day.Select(item => item.Row).Where(row => row?.Id is not null).Select(MaterializeRow).ToArray())).ToArray();
            return new(filter, today, now.UtcDateTime, MaintenanceAccess.CanPlan(account), days.Sum(day => day.Count),
                options, days, []);
        }

        var order = filter.Sort switch
        {
            "newest" => projected.OrderByDescending(row => row.StartAt),
            "title" => projected.OrderBy(row => row.Title),
            _ => projected.OrderBy(row => row.StartAt)
        };
        var offset = (filter.Page - 1) * filter.Size;
        var ordered = order.ThenBy(row => row.Id);
        var windowRows = ordered.Skip(offset).Take(filter.Size);
        var listing = await db.Users.AsNoTracking().Where(user => user.Id == account.Id).AsSingleQuery()
            .Select(_ => new { Count = tasks.Count(), Rows = windowRows.ToArray() })
            .TagWith("Maintenance list: page and total in one snapshot").SingleAsync(ct);
        var lastPage = Math.Max(1, (int)Math.Ceiling((double)listing.Count / filter.Size));
        if (filter.Page > lastPage)
        {
            filter = filter with { Page = lastPage };
            var lastRows = ordered.Skip((lastPage - 1) * filter.Size).Take(filter.Size);
            listing = await db.Users.AsNoTracking().Where(user => user.Id == account.Id).AsSingleQuery()
                .Select(_ => new { Count = tasks.Count(), Rows = lastRows.ToArray() }).SingleAsync(ct);
        }
        return new(filter, today, now.UtcDateTime, MaintenanceAccess.CanPlan(account), listing.Count, options, [],
            listing.Rows.Select(MaterializeRow).ToArray());
    }

    public async Task<MaintenanceCard> CardAsync(EquipmentActor actor, long id, bool expanded, string returnUrl,
        int historyPage, long? beforeComment, long? afterComment, CancellationToken ct, int filePage = 1)
    {
        var account = actor.Account;
        var visible = db.VisibleMaintenance(account, includeVoided: true);
        if (expanded)
        {
            if (!await visible.AnyAsync(row => row.Id == id, ct))
                throw EquipmentTransactions.Missing();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT id FROM mars.maintenance_tasks WHERE id = {id} FOR SHARE", ct);
        }
        var task = await visible.SingleOrDefaultAsync(row => row.Id == id, ct) ?? throw EquipmentTransactions.Missing();
        var projected = await ProjectRows(account, visible.Where(row => row.Id == id)).SingleOrDefaultAsync(ct)
            ?? throw EquipmentTransactions.Missing();
        var row = MaterializeRow(projected);
        var items = await ChecklistAsync(account, task, ct);
        var canPlan = MaintenanceAccess.CanPlan(account);
        var canWork = MaintenanceAccess.CanExecute(account, task) && items.Error is null;
        var final = task.Status is MaintenanceStatus.Completed or MaintenanceStatus.Cancelled;
        var related = expanded
            ? await visible.Where(other => other.Id == task.RelatedTaskId || other.RelatedTaskId == task.Id)
                .OrderBy(other => other.Id).Take(25).Select(other => new MaintenanceOption(other.Id, other.Title)).ToListAsync(ct)
            : [];
        var card = new MaintenanceCard(task, row, expanded, canPlan, canWork, MaintenanceAccess.CanVoid(account) && final,
            account.Role == WorkRoles.RepairCoordinator, account.IsGlobal,
            canWork && task.Status == MaintenanceStatus.Scheduled && task.AssigneeId is not null &&
                task.PlannedStartAt - time.GetUtcNow().UtcDateTime <= TimeSpan.FromDays(1),
            items.Error, items.Rows, related, returnUrl, account.Id, historyPage, beforeComment, afterComment);
        if (expanded && canWork && card.IsCoordinator && !final && task.VoidedAt is null)
            card = card with { ActingPeople = await RepairWorkflowRules.EligiblePeople(db, task.SiteId)
                .OrderBy(person => person.FullName).ThenBy(person => person.Id)
                .Select(person => new MaintenanceOption(person.Id, person.FullName)).ToListAsync(ct) };
        if (expanded)
            card = card with { Discussion = await discussion.ReadAsync(id, account, beforeComment, afterComment, historyPage, ct, filePage) };
        return card;
    }

    private IQueryable<MaintenanceTask> FilterAsync(AccountAccess account, IQueryable<MaintenanceTask> rows, MaintenanceFilter filter)
    {
        if (filter.Period != "all")
        {
            var day = !filter.IsCalendar ? filter.Day : null;
            var start = RepairDates.StartUtc(day ?? filter.Start);
            var end = RepairDates.EndUtc(day ?? filter.End);
            rows = rows.Where(task => task.PlannedStartAt >= start && task.PlannedStartAt < end);
        }
        if (filter.SiteId is { } site) rows = rows.Where(task => task.SiteId == site);
        if (filter.EquipmentId is { } equipment) rows = rows.Where(task => task.EquipmentId == equipment);
        if (filter.AssigneeId == 0) rows = rows.Where(task => task.AssigneeId == null);
        else if (filter.AssigneeId is { } assignee) rows = rows.Where(task => task.AssigneeId == assignee);
        if (filter.Statuses.Length != 0) rows = rows.Where(task => filter.Statuses.Contains(task.Status));
        if (filter.Search is { Length: > 0 } search)
        {
            var pattern = "%" + search.Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            var idText = search.StartsWith("ТО №", StringComparison.OrdinalIgnoreCase) ? search[4..] : search.TrimStart('#', '№');
            var id = long.TryParse(idText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0L;
            var equipmentSearch = ReadableEquipment(account).Where(machine =>
                EF.Functions.ILike(EF.Functions.Collate(machine.Name, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(machine.InventoryNumber!, "und-x-icu"), pattern, "\\"));
            rows = rows.Where(task => task.Id == id ||
                EF.Functions.ILike(EF.Functions.Collate(task.Title, "und-x-icu"), pattern, "\\") ||
                equipmentSearch.Any(machine => machine.Id == task.EquipmentId));
        }
        return rows;
    }

    public async Task<IReadOnlyList<MaintenanceOption>> FindOptionsAsync(EquipmentActor actor, MaintenanceFilter filter,
        bool equipment, FilterPickerInput input, CancellationToken ct)
    {
        var account = actor.Account;
        var visible = db.VisibleMaintenance(account, filter.History);
        await OptionsAsync(account, visible, filter, ct);

        var atSite = filter.SiteId is { } site ? visible.Where(task => task.SiteId == site) : visible;
        var pattern = input.LikePattern();
        var skip = (input.Page - 1) * FilterPickerInput.PageSize;
        var take = FilterPickerInput.PageSize + 1;
        if (equipment)
        {
            var machines = EquipmentOptions(account, atSite, filter.SiteId);
            if (input.Search.Length > 0)
                machines = machines.Where(row => row.Name == null
                    ? EF.Functions.ILike(EF.Functions.Collate(EquipmentPrefix + row.Id.ToString(), "und-x-icu"), pattern, "\\")
                    : EF.Functions.ILike(EF.Functions.Collate(row.Name, "und-x-icu"), pattern, "\\") ||
                      EF.Functions.ILike(EF.Functions.Collate(row.Inventory!, "und-x-icu"), pattern, "\\"));
            var window = await machines.OrderBy(row => row.Name == null).ThenBy(row => row.Inventory)
                .ThenBy(row => row.Name).ThenBy(row => row.Id).Skip(skip).Take(take)
                .TagWith("Maintenance equipment filter option window").ToListAsync(ct);
            return window.Select(EquipmentLabel).ToArray();
        }

        var people = AssigneeOptions(atSite);
        if (input.Search.Length > 0)
            people = people.Where(row => EF.Functions.ILike(EF.Functions.Collate(row.FullName, "und-x-icu"), pattern, "\\"));
        return await people.OrderBy(row => row.FullName).ThenBy(row => row.Id).Skip(skip).Take(take)
            .Select(person => new MaintenanceOption(person.Id, person.FullName))
            .TagWith("Maintenance assignee filter option window").ToListAsync(ct);
    }

    private async Task<MaintenanceFilterOptions> OptionsAsync(AccountAccess account, IQueryable<MaintenanceTask> visible,
        MaintenanceFilter filter, CancellationToken ct)
    {
        var sites = account.IsGlobal
            ? await db.Sites.AsNoTracking().OrderBy(site => site.Name).ThenBy(site => site.Id)
                .Select(site => new MaintenanceOption(site.Id, site.Name)).ToListAsync(ct)
            : account.Sites.Select(site => new MaintenanceOption(site.Id, site.Name)).ToList();
        if (filter.SiteId is { } selected && !sites.Any(site => site.Id == selected)) throw MaintenanceFilter.Invalid("siteId");

        MaintenanceOption? machine = null;
        if (filter.EquipmentId is { } equipmentId)
        {
            var option = await EquipmentOptions(account, visible, null).Where(row => row.Id == equipmentId).SingleOrDefaultAsync(ct)
                ?? throw MaintenanceFilter.Invalid("equipmentId");
            machine = EquipmentLabel(option);
        }
        MaintenanceOption? person = null;
        if (filter.AssigneeId is > 0)
        {
            person = await AssigneeOptions(visible).Where(row => row.Id == filter.AssigneeId)
                .Select(row => new MaintenanceOption(row.Id, row.FullName)).SingleOrDefaultAsync(ct)
                ?? throw MaintenanceFilter.Invalid("assigneeId");
        }
        return new(sites, machine, person);
    }

    private sealed class EquipmentChoice
    {
        public long Id { get; init; }
        public string? Name { get; init; }
        public string? Inventory { get; init; }
    }

    private IQueryable<EquipmentChoice> EquipmentOptions(AccountAccess account, IQueryable<MaintenanceTask> visible,
        long? siteId)
    {
        var readable = ReadableEquipment(account);
        var taskEquipment = visible.Select(task => task.EquipmentId);
        return from machine in db.Equipment.AsNoTracking()
               join readablePassport in readable on machine.Id equals readablePassport.Id into passports
               from passport in passports.DefaultIfEmpty()
               where (passport.Mode == EquipmentMode.Working && (siteId == null || passport.SiteId == siteId)) ||
                   taskEquipment.Contains(machine.Id)
               select new EquipmentChoice { Id = machine.Id, Name = passport.Name, Inventory = passport.InventoryNumber };
    }

    private IQueryable<Employee> AssigneeOptions(IQueryable<MaintenanceTask> visible) =>
        db.Users.AsNoTracking().Where(person => visible.Any(task => task.AssigneeId == person.Id));

    private static MaintenanceOption EquipmentLabel(EquipmentChoice row) => new(row.Id,
        row.Name is null ? NeutralEquipment(row.Id) : row.Inventory is null ? row.Name : row.Inventory + " · " + row.Name);

    private IQueryable<Equipment> ReadableEquipment(AccountAccess account)
    {
        var sites = account.Sites.Select(site => (long?)site.Id).ToArray();
        return db.Equipment.AsNoTracking().Where(row => account.IsGlobal ||
            row.Mode == EquipmentMode.Working && sites.Contains(row.SiteId));
    }

    private IQueryable<MaintenanceProjection> ProjectRows(AccountAccess account, IQueryable<MaintenanceTask> tasks)
    {
        var readable = ReadableEquipment(account);
        return tasks.Select(task => new MaintenanceProjection
        {
            Id = task.Id, Title = task.Title, EquipmentId = task.EquipmentId,
            Equipment = readable.Where(machine => machine.Id == task.EquipmentId).Select(machine => machine.Name).FirstOrDefault(),
            Inventory = readable.Where(machine => machine.Id == task.EquipmentId).Select(machine => machine.InventoryNumber).FirstOrDefault(),
            SiteId = task.SiteId, Site = db.Sites.Where(site => site.Id == task.SiteId).Select(site => site.Name).First(),
            Assignee = db.Users.Where(user => user.Id == task.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
            Status = task.Status, StartAt = task.PlannedStartAt, EndAt = task.PlannedEndAt,
            IsVoided = task.VoidedAt != null,
            Snapshot = db.WorkEvents.Where(entry => entry.MaintenanceTaskId == task.Id && entry.Kind == WorkEventKind.Created)
                .OrderBy(entry => entry.OccurredAt).ThenBy(entry => entry.Id).Select(entry => entry.NewValues).FirstOrDefault()
        });
    }

    private static MaintenanceRow MaterializeRow(MaintenanceProjection row) =>
        new(row.Id!.Value, row.Title!, row.EquipmentId!.Value,
            row.Equipment ?? Text(row.Snapshot, "equipment_name") ?? NeutralEquipment(row.EquipmentId.Value),
            row.Equipment is not null ? row.Inventory : Text(row.Snapshot, "inventory_number"),
            row.Equipment is not null, row.SiteId!.Value, row.Site!, row.Assignee,
            row.Status!.Value, row.StartAt!.Value, row.EndAt!.Value, row.IsVoided == true);

    private sealed class MaintenanceProjection
    {
        public long? Id { get; init; }
        public string? Title { get; init; }
        public long? EquipmentId { get; init; }
        public string? Equipment { get; init; }
        public string? Inventory { get; init; }
        public long? SiteId { get; init; }
        public string? Site { get; init; }
        public string? Assignee { get; init; }
        public MaintenanceStatus? Status { get; init; }
        public DateTime? StartAt { get; init; }
        public DateTime? EndAt { get; init; }
        public bool? IsVoided { get; init; }
        public JsonElement? Snapshot { get; init; }
    }

    private async Task<(IReadOnlyList<MaintenanceCheckRow> Rows, string? Error)> ChecklistAsync(AccountAccess account, MaintenanceTask task,
        CancellationToken ct)
    {
        IReadOnlyList<MaintenanceChecklistItem> parsed;
        try
        {
            parsed = MaintenanceChecklist.Parse(task.Checklist);
        }
        catch (EquipmentProblem problem)
        {
            return ([], problem.Message);
        }
        var repairs = await MaintenanceIssueRepairs.VisibleLinksAsync(db, account, task.EquipmentId,
            parsed.Where(item => item.RepairRequestId.HasValue).Select(item => item.RepairRequestId!.Value).Distinct().ToArray(), ct);
        var marks = parsed.Where(item => item.MarkedAt is not null).ToArray();
        var instants = marks.Select(item => item.MarkedAt!.Value).Distinct().ToArray();
        var events = instants.Length == 0 ? [] : await db.WorkEvents.AsNoTracking().Where(e => e.MaintenanceTaskId == task.Id &&
            (e.Kind == "ChecklistMarked" || e.Kind == "ChecklistCorrected") &&
            instants.Contains(e.OccurredAt))
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id)
            .Select(e => e.NewValues).ToListAsync(ct);
        var names = new Dictionary<(int, DateTime), string>();
        foreach (var values in events)
        {
            if (values is not { ValueKind: JsonValueKind.Object } mark ||
                !mark.TryGetProperty("position", out var position) || !position.TryGetInt32(out var id) ||
                !DateTime.TryParse(Text(values, "marked_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at))
                continue;
            if (Text(values, "actual_actor_name") is { } name) names.TryAdd((id, at), name);
        }
        var shared = MaintenanceChecklist.SharedIssueGroups(parsed).ToDictionary(group => group.Positions[0]);
        return (parsed.Select(item =>
        {
            var repair = repairs.GetValueOrDefault(item.RepairRequestId.GetValueOrDefault());
            var name = item.MarkedAt is { } markedAt ? names.GetValueOrDefault((item.Position, markedAt)) : null;
            var group = repair != null ? shared.GetValueOrDefault(item.Position) : null;
            return new MaintenanceCheckRow(item.Position, item.Description, item.Outcome, item.Explanation,
                name, item.MarkedAt, item.RepairRequestId is not null, repair?.Number, repair?.Id)
            {
                SharedIssuePositions = group?.Positions,
                SharedIssueExplanation = group?.Confirmation?.Explanation
            };
        }).ToArray(), null);
    }

    private sealed record DayBoundary(int DayNumber, DateTime Start, DateTime End);
    private const string EquipmentPrefix = "Оборудование №";
    private static string NeutralEquipment(long id) => EquipmentPrefix + id.ToString(CultureInfo.InvariantCulture);
    private static string? Text(JsonElement? element, string property) =>
        element is { ValueKind: JsonValueKind.Object } data && data.TryGetProperty(property, out var field) &&
        field.ValueKind == JsonValueKind.String ? field.GetString() : null;
}
