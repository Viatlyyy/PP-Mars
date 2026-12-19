using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using System.Text.RegularExpressions;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

public sealed partial class RepairQueries(MarsDbContext db, EquipmentProof proof, TimeProvider clock,
    IDataProtectionProvider protection, RepairWorkflowQueries workflow)
{
    private readonly IDataProtector passport = protection.CreateProtector("Mars.Repair.Passport.v1");
    private readonly IDataProtector duplicates = protection.CreateProtector("Mars.Repair.Duplicates.v1");

    public async Task<RepairListPage> ListAsync(AccountAccess account, RepairQuery query, bool valid, CancellationToken ct)
    {
        query.Normalize();
        var now = clock.GetUtcNow().UtcDateTime;
        var visible = db.VisibleRepairs(account);
        var rows = visible;
        if (query.Focus == "attention") rows = RepairFocus.Attention(rows, now);
        if (query.Focus == "acceptance")
        {
            if (!RepairFocus.CanAccept(account)) throw EquipmentTransactions.Denied();
            rows = RepairFocus.Acceptance(db, rows, account);
        }
        if (query.Tab == "mine")
            rows = query.Mine switch
            {
                "author" => rows.Where(row => row.AuthorId == account.Id),
                "assignee" => rows.Where(row => row.AssigneeId == account.Id),
                _ => rows.Where(row => row.AuthorId == account.Id || row.AssigneeId == account.Id)
            };
        if (query.Tab == "late")
            rows = rows.Where(row => EquipmentQueries.DueRepairs.Contains(row.Status) && row.DeadlineAt < now);
        if (query.Q is { Length: > 0 } term)
        {
            var pattern = Pattern(term);
            rows = rows.Where(row =>
                EF.Functions.ILike(EF.Functions.Collate(row.Number, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.Subject, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.EquipmentName, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.InventoryNumber, "und-x-icu"), pattern, "\\"));
        }
        if (query.Status.Length != 0) rows = rows.Where(row => query.Status.Contains(row.Status));
        if (query.Priority is { } priority) rows = rows.Where(row => row.Priority == priority);
        if (query.SiteId is { } site) rows = rows.Where(row => row.SiteId == site);
        if (query.AssigneeId is { } assignee)
            rows = assignee == 0 ? rows.Where(row => row.AssigneeId == null) : rows.Where(row => row.AssigneeId == assignee);
        if (query.EquipmentId is { } equipment) rows = rows.Where(row => row.EquipmentId == equipment);
        if (query.Unscheduled) rows = rows.Where(row => row.AssigneeId == null || row.DeadlineAt == null);
        if (query.From is { } from)
        {
            var start = RepairDates.StartUtc(from);
            rows = rows.Where(row => row.CreatedAt >= start);
        }
        if (query.To is { } to)
        {
            var end = RepairDates.EndUtc(to);
            rows = rows.Where(row => row.CreatedAt < end);
        }
        valid = valid && !(query.From > query.To);
        var total = valid ? await rows.CountAsync(ct) : 0;
        query.Page = Math.Min(query.Page, Math.Max(1, (int)Math.Ceiling((double)total / query.Size)));
        var ordered = query.Sort switch
        {
            "attention" => RepairFocus.OrderAttention(rows, now),
            "acceptance" => RepairFocus.OrderAcceptance(db, rows),
            "number" => rows.OrderBy(row => row.Id),
            "number-desc" => rows.OrderByDescending(row => row.Id),
            "created" => rows.OrderBy(row => row.CreatedAt),
            "deadline" => rows.OrderBy(row => row.DeadlineAt == null).ThenBy(row => row.DeadlineAt),
            "deadline-desc" => rows.OrderBy(row => row.DeadlineAt == null).ThenByDescending(row => row.DeadlineAt),
            "priority" => rows.OrderBy(row => row.Priority == RepairPriority.Low ? 0 : row.Priority == RepairPriority.Medium ? 1 : 2),
            "priority-desc" => rows.OrderByDescending(row => row.Priority == RepairPriority.High ? 2 : row.Priority == RepairPriority.Medium ? 1 : 0),
            "status" => rows.OrderBy(row => row.Status),
            "status-desc" => rows.OrderByDescending(row => row.Status),
            _ => rows.OrderByDescending(row => row.CreatedAt)
        };
        var results = total == 0 ? [] : await Project(ordered.ThenByDescending(row => row.Id)
            .Skip((query.Page - 1) * query.Size).Take(query.Size), account, now).ToListAsync(ct);
        results = await WithActualNamesAsync(results, ct);
        var sites = await db.Sites.Where(entry => visible.Any(row => row.SiteId == entry.Id))
            .OrderBy(entry => entry.Name).ThenBy(entry => entry.Id).Select(entry => new RepairOption(entry.Id, entry.Name)).ToListAsync(ct);
        var assignees = await db.Users.Where(entry => visible.Any(row => row.AssigneeId == entry.Id))
            .OrderBy(entry => entry.FullName).ThenBy(entry => entry.Id).Select(entry => new RepairOption(entry.Id,
                entry.IsActive ? entry.FullName : entry.FullName + " (отключён)")).ToListAsync(ct);
        var machineKeys = visible.GroupBy(row => row.EquipmentId)
            .Select(group => group.Max(row => row.Id));
        var machines = await visible.Where(row => machineKeys.Contains(row.Id))
            .OrderBy(row => row.EquipmentName).ThenBy(row => row.EquipmentId)
            .Select(row => new RepairOption(row.EquipmentId, row.EquipmentName + " · " + row.InventoryNumber)).ToListAsync(ct);
        return new(query, total, results, RepairAccess.CanCreate(account), sites, assignees, machines, valid);
    }

    public async Task<RepairDetailPage?> DetailAsync(AccountAccess account, long id, int page, string back, CancellationToken ct, string tab = "history", int episodePage = 1, int waitPage = 1, long? historyAnchor = null)
    {
        var rows = db.VisibleRepairs(account).Where(row => row.Id == id);
        var repair = await rows.SingleOrDefaultAsync(ct);
        if (repair is null) return null;
        var row = await Project(rows, account, clock.GetUtcNow().UtcDateTime).SingleOrDefaultAsync(ct);
        if (row is null) return null;
        row = (await WithActualNamesAsync([row], ct)).Single();
        var author = await db.Users.Where(user => user.Id == repair.AuthorId).Select(user => user.FullName).SingleAsync(ct);
        var category = await db.FaultCategories.AsNoTracking().SingleOrDefaultAsync(item => item.Id == repair.FaultCategoryId, ct);

        var canHide = RepairAccess.CanCreate(account) && repair.AuthorId == account.Id &&
            repair.Status == RepairStatus.New && repair.AssigneeId == null;
        var files = await db.Attachments.AsNoTracking().Where(file => file.RepairRequestId == id && file.State == FileState.Ready)
            .OrderBy(file => file.UploadedAt).ThenBy(file => file.Id)
            .Select(file => new RepairFile(file.Id, file.OriginalName, file.MediaType, file.SizeBytes,
                 canHide && file.UploadedById == account.Id)).ToArrayAsync(ct);
        var anchor = historyAnchor ?? await RepairWorkflowRules.Events(db, id).MaxAsync(e => (long?)e.Id, ct) ?? 0;
        var (history, historyPage, pages) = await workflow.HistoryAsync(id, page, ct, anchor);
        var related = await db.VisibleRepairs(account).Where(item => item.Id == repair.RelatedRequestId)
            .Select(item => new RepairCandidate(item.Id, item.Number, item.Subject, item.Status, false)).SingleOrDefaultAsync(ct);
        return new(row, repair.Version, repair.Description, author, category?.Name, repair.CategoryConfirmedById != null, files,
            history, historyPage, pages, back, related, repair.DistinctFaultReason)
        {
            Workflow = await workflow.StateAsync(account, repair, category, tab, episodePage, waitPage, ct), HistoryAnchor = anchor
        };
    }

    public async Task<IReadOnlyList<RepairOption>> CategoriesAsync(CancellationToken ct) =>
        await db.FaultCategories.AsNoTracking().Where(item => item.IsActive && item.Code != "UNDEFINED")
            .OrderBy(item => item.Name).ThenBy(item => item.Id).Select(item => new RepairOption(item.Id, item.Name)).ToListAsync(ct);
    public async Task<IReadOnlyList<RepairOption>> PickAsync(AccountAccess account, string? term, CancellationToken ct)
    {
        var rows = Eligible(account);
        if (!string.IsNullOrWhiteSpace(term))
        {
            var pattern = Pattern(string.Concat(term.Trim().EnumerateRunes().Take(100)));
            rows = rows.Where(row => EF.Functions.ILike(EF.Functions.Collate(row.Name, "und-x-icu"), pattern, "\\") ||
                EF.Functions.ILike(EF.Functions.Collate(row.InventoryNumber!, "und-x-icu"), pattern, "\\"));
        }
        var candidates = await rows.OrderBy(row => row.Name).ThenBy(row => row.Id).Take(30).ToListAsync(ct);
        var options = new List<RepairOption>(candidates.Count);
        foreach (var candidate in candidates)
            if (await HasProofAsync(candidate, ct))
                options.Add(new(candidate.Id, candidate.Name + " · " + candidate.InventoryNumber));
        return options;
    }

    public async Task<RepairSelection> SelectAsync(AccountAccess account, long? id, string? subject, CancellationToken ct)
    {
        var machine = await Eligible(account).SingleOrDefaultAsync(row => row.Id == id, ct);
        if (machine is null || !await HasProofAsync(machine, ct))
            return new(null, null, null, []);
        var view = await Eligible(account).Where(row => row.Id == machine.Id && row.Version == machine.Version)
            .Select(row => new RepairEquipment(row.Id, row.Name, row.InventoryNumber!,
                db.Sites.Where(site => site.Id == row.SiteId).Select(site => site.Name).First(), row.Location,
                row.Version, row.SiteId!.Value, db.Attachments.Where(file => file.EquipmentId == row.Id &&
                    file.State == FileState.Ready && file.ReplacedAt == null && file.DocumentKind == EquipmentDocumentKind.Photo &&
                    db.EquipmentSources.Any(source => source.Id == file.ConfirmationSourceId &&
                        EF.Functions.JsonContains(source.ConfirmedFields, "{\"photo_allowed\":true}")))
                    .Select(file => (Guid?)file.Id).SingleOrDefault())).SingleOrDefaultAsync(ct);
        if (view is null)
            return new(null, null, null, []);
        var candidates = await CandidatesAsync(account, machine.Id, subject, ct);
        var matchIds = candidates.Where(item => item.Similar).Select(item => item.Id).Order().ToArray();
        return new(view, passport.Protect(PassportKey(account, machine)), matchIds.Length == 0 ? null :
            duplicates.Protect(DuplicateKey(account, machine.Id, subject, matchIds)),
            candidates.Where(item => item.Similar).Concat(candidates.Where(item => !item.Similar).Take(10)).ToArray());
    }

    internal async Task<IReadOnlyList<RepairCandidate>> CandidatesAsync(AccountAccess account, long id, string? subject,
        CancellationToken ct)
    {
        var title = SubjectKey(subject);
        var candidates = await db.VisibleRepairs(account).Where(row => row.EquipmentId == id &&
                EquipmentQueries.OpenRepairs.Contains(row.Status))
            .OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Select(row => new RepairCandidate(row.Id, row.Number, row.Subject, row.Status, false)).ToListAsync(ct);
        return title.Length == 0 ? candidates :
            candidates.Select(item => item with { Similar = SubjectKey(item.Subject) == title }).ToArray();
    }

    internal bool VerifyPassport(AccountAccess account, Equipment row, string? token) =>
        Matches(passport, token, PassportKey(account, row));

    internal bool SameWarning(string? previous, string? current)
    {
        if (current is null) return previous is null;
        return Matches(duplicates, previous, duplicates.Unprotect(current));
    }

    internal bool VerifyDisplayedPassport(AccountAccess account, RepairEquipment row, string? token) =>
        Matches(passport, token, PassportKey(account, row.Id, row.SiteId, row.Version));

    internal bool VerifyDuplicates(AccountAccess account, long machine, string subject, long[] ids, string? token) =>
        Matches(duplicates, token, DuplicateKey(account, machine, subject, ids));

    internal bool ConfirmedSelection(AccountAccess account, Equipment machine) =>
        machine is { Mode: EquipmentMode.Working, IsArchived: false, SiteId: not null, InventoryNumber.Length: > 0 } &&
        account.Includes(machine.SiteId);

    private IQueryable<Equipment> Eligible(AccountAccess account)
    {
        var sites = account.Sites.Select(site => (long?)site.Id).ToArray();
        return db.Equipment.AsNoTracking().Where(row => row.Mode == EquipmentMode.Working && !row.IsArchived &&
            row.InventoryNumber != null && sites.Contains(row.SiteId) && db.Sites.Any(site => site.Id == row.SiteId && site.IsActive) &&
            db.EquipmentSources.Any(source => source.EquipmentId == row.Id && source.Evidence == EquipmentEvidence.CurrentInstance &&
                (row.ReconfirmationRequiredAt == null || source.VerifiedAt > row.ReconfirmationRequiredAt) &&
                EF.Functions.JsonContains(source.ConfirmedFields, "{\"instance\":true}")));
    }

    internal async Task<bool> HasProofAsync(Equipment machine, CancellationToken ct)
    {
        try { await proof.EnsureAsync(machine, [], null, ct); return true; }
        catch (EquipmentProblem) { return false; }
    }

    private IQueryable<RepairRow> Project(IQueryable<RepairRequest> rows, AccountAccess account, DateTime now)
    {
        var sites = account.Sites.Select(site => (long?)site.Id).ToArray();
        return rows.Select(row => new RepairRow(row.Id, row.Number, row.Subject, row.EquipmentId, row.EquipmentName,
            row.InventoryNumber, db.Sites.Where(site => site.Id == row.SiteId).Select(site => site.Name).First(),
            row.Priority, row.Status, db.Users.Where(user => user.Id == row.AssigneeId).Select(user => user.FullName).FirstOrDefault(),
            row.DeadlineAt, row.CreatedAt, EquipmentQueries.DueRepairs.Contains(row.Status) && row.DeadlineAt < now,
            db.Equipment.Any(machine => machine.Id == row.EquipmentId && machine.Mode == EquipmentMode.Working &&
                (account.IsGlobal || sites.Contains(machine.SiteId)))));
    }

    private async Task<List<RepairRow>> WithActualNamesAsync(IReadOnlyList<RepairRow> rows, CancellationToken ct)
    {
        var ids = rows.Where(row => !EquipmentQueries.DueRepairs.Contains(row.Status)).Select(row => row.Id).ToArray();
        if (ids.Length == 0) return rows.ToList();
        var names = await RepairActualNames.ReadAsync(db, ids, ct);
        return rows.Select(row => names.TryGetValue(row.Id, out var name) && name.CurrentCycle
            ? row with { Assignee = name.Actual, AssignedName = name.Assigned, HasSubmittedResult = true }
            : row.Status is RepairStatus.Completed or RepairStatus.Closed
                ? row with { Assignee = null, HasSubmittedResult = true } : row).ToList();
    }

    private static string PassportKey(AccountAccess account, Equipment row) =>
        PassportKey(account, row.Id, row.SiteId, row.Version);

    private static string PassportKey(AccountAccess account, long id, long? site, uint version) =>
        FormattableString.Invariant($"{account.Id}:{id}:{site}:{version}");
    private static string DuplicateKey(AccountAccess account, long machine, string? subject, long[] ids) =>
        Convert.ToHexString(EquipmentTransactions.Hash(new { account.Id, machine, title = SubjectKey(subject), ids }));
    private static bool Matches(IDataProtector protector, string? token, string expected)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 24000) return false;
        try { return protector.Unprotect(token) == expected; }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
    }

    private static string SubjectKey(string? text) => Whitespace().Replace((text ?? "").Normalize(NormalizationForm.FormKC)
        .Trim(), " ").ToUpperInvariant();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static string Pattern(string term) => "%" + term.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";

}
