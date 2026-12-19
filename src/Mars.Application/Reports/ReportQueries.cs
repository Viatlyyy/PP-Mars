using System.Collections.Immutable;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Reports;

public sealed partial class ReportQueries(MarsDbContext db, EquipmentTransactions transactions,
    AccountTransactions audit, RequestCorrelation correlation, TimeProvider time, ReportSnapshotStore store)
{
    internal static void Authorize(AccountAccess account)
    {
        if (!ReportFilter.CanRead(account)) throw EquipmentTransactions.Denied();
    }

    public Task<T> AuthorizeAsync<T>(EquipmentActor actor, Func<AccountAccess, Task<T>> read, CancellationToken ct) =>
        transactions.RunAsync(actor, fresh =>
        {
            Authorize(fresh.Account);
            return read(fresh.Account);
        }, ct, write: false);

    public Task<ReportPage> FormAsync(EquipmentActor actor, ReportFilter filter, CancellationToken ct) =>
        AuthorizeAsync(actor, async account =>
        {
            var sites = await Sites(account, ct);
            RequireSites(sites, filter);
            var machine = await RequireEquipment(account, filter, ct);
            return new ReportPage(filter, sites, machine?.Display);
        }, ct);

    public async Task<string> GenerateAsync(EquipmentActor actor, ReportFilter filter, CancellationToken ct)
    {
        if (!await store.TryStartAsync(ct))
            throw new EquipmentProblem("Сервер формирует другие отчёты. Повторите попытку.", status: StatusCodes.Status429TooManyRequests);
        try
        {
            var snapshot = await AuthorizeAsync(actor, async account =>
            {
                var sites = await Sites(account, ct);
                RequireSites(sites, filter);
                var machine = await RequireEquipment(account, filter, ct);
                var report = await Materialize(account, filter, sites, machine?.Display, ct);
                if (report.EstimateBytes > store.MaxSnapshotBytes) throw ReportSnapshotStore.TooLarge();
                Audit(account, report, "ReportGenerated");
                return report;
            }, ct);
            ct.ThrowIfCancellationRequested();
            return store.Publish(snapshot);
        }
        finally
        {
            store.Finish();
        }
    }

    private async Task<ReportSnapshot> Materialize(AccountAccess account, ReportFilter filter,
        IReadOnlyList<AccessibleSite> sites, string? equipment, CancellationToken ct)
    {
        var scope = account.Sites.Select(site => site.Id).ToArray();
        var ids = filter.SiteIds.IsEmpty ? scope : filter.SiteIds.ToArray();
        var all = account.IsGlobal && filter.SiteIds.IsEmpty;
        long machine = filter.EquipmentId ?? 0;
        var start = filter.StartUtc;
        var end = filter.EndUtc;
        DateTime? controlled = ReferenceEquals(time, TimeProvider.System) ? null : time.GetUtcNow().UtcDateTime;
        var sql = filter.Kind == ReportKind.Repairs
            ? RepairSql(controlled, start, end, all, ids, machine, account.IsGlobal, scope)
            : MaintenanceSql(controlled, start, end, all, ids, machine);
        var rows = ImmutableArray.CreateBuilder<ReportRow>();
        var at = default(DateTime);
        long held = 4096;
        await foreach (var record in db.Database.SqlQuery<ReportProjection>(sql)
                           .TagWith("Reports: one materialized statement after fresh ACL").AsAsyncEnumerable().WithCancellation(ct))
        {
            at = record.At;
            if (record.Id is not { } id) continue;
            var row = record.Project(id, filter.Kind);
            held += ReportSnapshot.EstimateRow(row);
            if (held > store.MaxSnapshotBytes) throw ReportSnapshotStore.TooLarge();
            rows.Add(row);
        }
        if (at == default) throw new InvalidOperationException("The report statement did not return its timestamp.");
        var labels = filter.SiteIds.IsEmpty
            ? ImmutableArray<string>.Empty
            : sites.Where(site => filter.SiteIds.Contains(site.Id)).Select(site => site.Name).ToImmutableArray();
        return ReportSnapshot.Create(Guid.NewGuid(), account.Id, account.ScopeFingerprint(), account.Stamp, filter, at,
            rows.ToImmutable(), labels, equipment);
    }

    public Task<T> UseAsync<T>(EquipmentActor actor, string token, Func<ReportSnapshot, AccountAccess, Task<T>> read,
        CancellationToken ct) => AuthorizeAsync(actor, async account =>
    {
        var snapshot = store.Read(token, account.Id) ?? throw new EquipmentProblem(
            "Снимок недоступен. Сформируйте отчёт заново.", status: StatusCodes.Status404NotFound);
        if (snapshot.Version != ReportSnapshot.Format || snapshot.Scope != account.ScopeFingerprint() || snapshot.Stamp != account.Stamp)
            throw ReportSnapshotStore.Expired();
        var ids = snapshot.Rows.Select(row => row.Id).ToArray();
        if (ids.Length > 0)
        {
            int visible = snapshot.Filter.Kind == ReportKind.Repairs
                ? await db.VisibleRepairs(account).CountAsync(row => ids.Contains(row.Id), ct)
                : await db.VisibleMaintenance(account, includeVoided: true).CountAsync(row => ids.Contains(row.Id), ct);
            if (visible != ids.Length) throw ReportSnapshotStore.Expired();
        }
        return await read(snapshot, account);
    }, ct);

    public async Task<ReportPage> PageAsync(ReportSnapshot snapshot, AccountAccess account, string token,
        int page, int size, CancellationToken ct, ReportEquipmentOrder order = ReportEquipmentOrder.Total) =>
        new(snapshot.Filter, await Sites(account, ct), snapshot.EquipmentLabel, token, snapshot,
            EquipmentPage: Math.Min(page, ReportSelection.LastPage(snapshot.Equipment.Length, size)),
            EquipmentSize: size, EquipmentOrder: order);

    public Task<ReportDetails> DetailAsync(EquipmentActor actor, string token, ReportSelection selection, CancellationToken ct) =>
        UseAsync(actor, token, async (snapshot, account) =>
        {
            var rows = snapshot.Rows.Where(row => selection.Matches(snapshot, row)).ToList();
            var page = Math.Min(selection.Page, ReportSelection.LastPage(rows.Count, selection.Size));
            var shown = rows.Skip((page - 1) * selection.Size).Take(selection.Size).ToArray();
            var ids = shown.Select(row => row.Id).ToArray();
            IReadOnlyList<ReportDetailRow> items;
            if (snapshot.Filter.Kind == ReportKind.Repairs)
            {
                var current = await (from row in db.VisibleRepairs(account)
                    where ids.Contains(row.Id)
                    from category in db.FaultCategories.AsNoTracking().Where(category => category.Id == row.FaultCategoryId &&
                        row.CategoryConfirmedById != null && category.Code != "UNDEFINED").DefaultIfEmpty()
                    select new { row.Id, row.Status, row.DeadlineAt, Code = (string?)category.Code, Name = (string?)category.Name })
                    .ToDictionaryAsync(row => row.Id, ct);
                if (current.Count != ids.Length) throw ReportSnapshotStore.Expired();
                items = shown.Cast<RepairReportRow>().Select(frozen =>
                {
                    var now = current[frozen.Id];
                    var category = now.Name ?? "Не определена";
                    return new ReportDetailRow(frozen, EquipmentText.Repair(now.Status), now.DeadlineAt, category,
                        frozen.Status != now.Status || frozen.Deadline != now.DeadlineAt ||
                        frozen.CategoryCode != (now.Code ?? "UNDEFINED") || frozen.Category != category);
                }).ToArray();
            }
            else
            {
                var current = await db.VisibleMaintenance(account, includeVoided: true).Where(row => ids.Contains(row.Id))
                    .Select(row => new { row.Id, row.Status, row.PlannedEndAt, row.VoidedAt }).ToDictionaryAsync(row => row.Id, ct);
                if (current.Count != ids.Length) throw ReportSnapshotStore.Expired();
                items = shown.Cast<MaintenanceReportRow>().Select(frozen =>
                {
                    var now = current[frozen.Id];
                    var status = EquipmentText.Maintenance(now.Status) + (now.VoidedAt is null ? "" : " · ошибочная запись");
                    return new ReportDetailRow(frozen, status, now.PlannedEndAt, null,
                        frozen.Status != now.Status || frozen.Deadline != now.PlannedEndAt || frozen.VoidedAt != now.VoidedAt);
                }).ToArray();
            }
            return new ReportDetails(token, snapshot, selection with { Page = page }, items, rows.Count);
        }, ct);

    public void Audit(AccountAccess account, ReportSnapshot report, string action) =>
        audit.Audit(action, "Success", correlation.Id, account.Id, account.FullName, "Report", null,
            JsonSerializer.SerializeToElement(new { reference = report.AuditId, schema = ReportSnapshot.Format,
                kind = report.Filter.Kind.ToString(), at = report.At, total = report.Rows.Length }));

    public async Task<IReadOnlyList<AccessibleSite>> Sites(AccountAccess account, CancellationToken ct) =>
        account.IsGlobal
            ? await db.Sites.AsNoTracking().OrderBy(site => site.Name).ThenBy(site => site.Id)
                .Select(site => new AccessibleSite(site.Id, site.Name)).ToArrayAsync(ct)
            : account.Sites;

    internal static void RequireSites(IReadOnlyList<AccessibleSite> sites, ReportFilter filter)
    {
        if (filter.SiteIds.Any(id => !sites.Any(site => site.Id == id)))
            throw ReportFilter.Invalid("siteId", "Выбранный участок недоступен.");
    }

    public async Task<ReportMachine?> RequireEquipment(AccountAccess account, ReportFilter filter, CancellationToken ct)
    {
        if (filter.EquipmentId is not { } id) return null;
        return (await Machines(account, filter, new FilterPickerInput("", 1), id, ct)).SingleOrDefault()
            ?? throw ReportFilter.Invalid("equipmentId", "Выбранное оборудование недоступно в этой области.");
    }

    public Task<List<ReportMachine>> Machines(AccountAccess account, ReportFilter filter, FilterPickerInput input, long? exact,
        CancellationToken ct)
    {
        var sites = filter.SiteIds.IsEmpty ? account.Sites.Select(site => site.Id).ToArray() : filter.SiteIds.ToArray();
        var all = account.IsGlobal && filter.SiteIds.IsEmpty;
        var id = exact ?? 0L;
        var skip = (input.Page - 1) * FilterPickerInput.PageSize;
        var take = exact is null ? FilterPickerInput.PageSize + 1 : 1;
        var pattern = input.LikePattern();
        var sql = filter.Kind == ReportKind.Repairs ? RepairMachines(all, sites, id, pattern, skip, take)
            : MaintenanceMachines(all, sites, id, pattern, skip, take);
        return db.Database.SqlQuery<ReportMachine>(sql).ToListAsync(ct);
    }
}

public sealed record ReportMachine(long Id, string Label, string? Inventory)
{
    public string Display => string.IsNullOrEmpty(Inventory) ? Label : Label + " · " + Inventory;
}
