using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

public sealed class RepairDiscussionQueries(MarsDbContext db)
{
    public async Task<RepairDiscussionPage> ReadAsync(AccountAccess actor, RepairRequest repair, string tab,
        int resultPage, long? before, long? after, CancellationToken ct)
    {
        if (!actor.ReadRepair(repair)) throw RepairAccess.Missing();
        var log = RepairWorkflowRules.Events(db, repair.Id);
        var episode = await log.Where(e => e.Kind == WorkEventKind.EpisodeStarted).MaxAsync(e => e.EpisodeOrdinal, ct);
        var participant = await log.AnyAsync(e => e.Kind == WorkEventKind.Participant &&
            e.EpisodeOrdinal == episode && e.SubjectUserId == actor.Id, ct);
        var actions = Enum.GetValues<RepairResultAction>().Where(a => RepairResultRules.CanApply(actor, repair, a, !participant)).ToArray();
        var results = log.Where(e => e.Kind == WorkEventKind.ResultSubmitted);
        var pages = Math.Max(1, await results.CountAsync(ct));
        resultPage = Math.Clamp(resultPage, 1, pages);
        var result = await results.OrderByDescending(e => e.EpisodeOrdinal).ThenByDescending(e => e.Id)
            .Skip(resultPage - 1).Select(e => new { e.Id, e.EpisodeOrdinal, e.OccurredAt, e.ActorName, e.NewValues, e.Details })
            .FirstOrDefaultAsync(ct);
        RepairResultView? shown = null;
        if (result != null)
        {
            var decision = await log.Where(e => e.Kind == WorkEventKind.Acceptance && e.RelatedEventId == result.Id)
                .Select(e => new { e.NewValues, e.ActorName, e.OccurredAt }).SingleOrDefaultAsync(ct);
            shown = new(result.Id, result.EpisodeOrdinal ?? 0, result.OccurredAt, result.ActorName,
                Text(result.Details, "actual_name"), Text(result.Details, "assigned_name"),
                Text(result.NewValues, "cause"), Text(result.NewValues, "work_performed"),
                Text(result.NewValues, "outcome"), Text(result.NewValues, "observed_condition"),
                Text(result.NewValues, "category_name") ?? Text(result.NewValues, "fault_category_name"),
                Text(result.NewValues, "recommendations"), Text(decision?.NewValues, "decision"),
                decision?.ActorName, decision?.OccurredAt, Text(decision?.NewValues, "notes"),
                await FilesAsync([result.Id], actor.Role is WorkRoles.Administrator or WorkRoles.RepairCoordinator, ct))
            {
                ActingReason = Text(result.Details, "acting_reason"), DifferenceReason = Text(result.Details, "difference_reason"),
                Participants = ParticipantNames(result.NewValues)
            };
        }
        var other = await db.VisibleRepairs(actor).Where(r => r.EquipmentId == repair.EquipmentId && r.Id != repair.Id &&
            EquipmentQueries.OpenRepairs.Contains(r.Status)).OrderByDescending(r => r.Id).Take(20)
            .Select(r => new RepairCandidate(r.Id, r.Number, r.Subject, r.Status, false)).ToArrayAsync(ct);
        return new(await CommentsAsync(actor, repair, before, after, ct), shown, actions,
            RepairCommentCommands.CanComment(actor, repair), participant, actor.Role == WorkRoles.Administrator,
            other, resultPage, pages) { Coordinator = RepairWorkflowRules.IsCoordinator(actor), Waiting = repair.Status == RepairStatus.Waiting, Tab = tab };
    }

    public async Task<RepairCommentPage> CommentsAsync(AccountAccess actor, RepairRequest repair, long? before,
        long? after, CancellationToken ct)
    {
        var log = RepairWorkflowRules.Events(db, repair.Id);
        var comments = log.Where(e => e.Kind == WorkEventKind.Comment);
        var cursorId = before ?? after;
        if (cursorId is { } cursor)
        {
            var anchor = await comments.Where(e => e.Id == cursor).Select(e => new { e.Id, e.OccurredAt }).SingleOrDefaultAsync(ct)
                ?? throw RepairAccess.Missing();
            comments = before != null ? comments.Where(e => e.OccurredAt < anchor.OccurredAt || e.OccurredAt == anchor.OccurredAt && e.Id < anchor.Id) :
                comments.Where(e => e.OccurredAt > anchor.OccurredAt || e.OccurredAt == anchor.OccurredAt && e.Id > anchor.Id);
        }
        var ordered = after != null ? comments.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id) :
            comments.OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id);
        var selected = await ordered.Take(25).Select(e => new
        {
            e.Id, e.ActorId, e.ActorName, e.OccurredAt, e.RelatedEventId,
            Hidden = log.Any(h => h.Kind == WorkEventKind.CommentHidden && h.RelatedEventId == e.Id),
            Values = log.Any(h => h.Kind == WorkEventKind.CommentHidden && h.RelatedEventId == e.Id) ? null : e.NewValues,
            OriginalHidden = e.RelatedEventId != null && log.Any(h => h.Kind == WorkEventKind.CommentHidden && h.RelatedEventId == e.RelatedEventId)
        }).ToArrayAsync(ct);
        var rows = selected.OrderBy(e => e.OccurredAt).ThenBy(e => e.Id).ToArray();
        var visibleIds = rows.Where(e => !e.Hidden).Select(e => e.Id).ToArray();
        var files = await db.Attachments.AsNoTracking().Where(f => f.WorkEventId != null && visibleIds.Contains(f.WorkEventId.Value) &&
            f.State == FileState.Ready).OrderBy(f => f.UploadedAt).ThenBy(f => f.Id)
            .Select(f => new { Parent = f.WorkEventId!.Value, File = new RepairFile(f.Id, f.OriginalName, f.MediaType, f.SizeBytes, false) }).ToArrayAsync(ct);
        var items = rows.Select(e => new RepairCommentRow(e.Id, e.ActorName, e.OccurredAt, Text(e.Values, "body"),
            e.Hidden, e.Hidden ? null : e.RelatedEventId, e.OriginalHidden,
            !e.Hidden && e.ActorId == actor.Id && RepairCommentCommands.CanComment(actor, repair),
            !e.Hidden && actor.Role == WorkRoles.Administrator, files.Where(f => f.Parent == e.Id).Select(f => f.File).ToArray())).ToArray();
        long? older = null, newer = null;
        if (rows.Length > 0)
        {
            var first = rows[0]; var last = rows[^1];
            if (await log.AnyAsync(e => e.Kind == WorkEventKind.Comment && (e.OccurredAt < first.OccurredAt ||
                e.OccurredAt == first.OccurredAt && e.Id < first.Id), ct)) older = first.Id;
            if (await log.AnyAsync(e => e.Kind == WorkEventKind.Comment && (e.OccurredAt > last.OccurredAt ||
                e.OccurredAt == last.OccurredAt && e.Id > last.Id), ct)) newer = last.Id;
        }
        return new(items, older, newer);
    }

    private async Task<IReadOnlyList<RepairFile>> FilesAsync(long[] ids, bool canHide, CancellationToken ct) =>
        await db.Attachments.AsNoTracking().Where(f => f.WorkEventId != null && ids.Contains(f.WorkEventId.Value) && f.State == FileState.Ready)
            .OrderBy(f => f.UploadedAt).ThenBy(f => f.Id).Select(f => new RepairFile(f.Id, f.OriginalName, f.MediaType, f.SizeBytes, canHide)).ToArrayAsync(ct);

    private static string? Text(JsonElement? values, string key) => values is { ValueKind: JsonValueKind.Object } json &&
        json.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static string[] ParticipantNames(JsonElement? values) => values is { ValueKind: JsonValueKind.Object } json &&
        json.TryGetProperty("participants", out var people) && people.ValueKind == JsonValueKind.Array
        ? people.EnumerateArray().Select(person => Text(person, "name") ?? "Имя не зафиксировано").ToArray() : [];
}
