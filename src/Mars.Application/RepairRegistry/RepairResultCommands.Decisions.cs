using System.Text.Json;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

public sealed partial class RepairResultCommands
{
    internal static async Task<WorkEvent> SubmittedAsync(IQueryable<WorkEvent> events, bool requireAccepted, CancellationToken ct)
    {
        var history = await events.Where(item => item.Kind == WorkEventKind.ResultSubmitted ||
            item.Kind == WorkEventKind.EpisodeFinished || item.Kind == WorkEventKind.Acceptance).ToArrayAsync(ct);
        var result = history.SingleOrDefault(item => item.Kind == WorkEventKind.ResultSubmitted);
        var finish = history.SingleOrDefault(item => item.Kind == WorkEventKind.EpisodeFinished);
        var decision = history.SingleOrDefault(item => item.Kind == WorkEventKind.Acceptance);
        if (result == null || finish?.OccurredAt != result.OccurredAt ||
            !HasCode(finish.NewValues, "outcome", nameof(EpisodeOutcome.Submitted)))
            throw EpisodeConflict();
        if (requireAccepted ? decision?.RelatedEventId != result.Id ||
            !HasCode(decision.NewValues, "decision", nameof(AcceptanceDecision.Accepted)) : decision != null)
            throw EpisodeConflict();
        return result;
    }

    private static bool HasCode(JsonElement? data, string key, string expected) =>
        data is { ValueKind: JsonValueKind.Object } values && values.TryGetProperty(key, out var value) &&
        value.ValueKind == JsonValueKind.String && value.GetString() == expected;

    private async Task<RepairResultReceipt> DecideAsync(EquipmentActor actor, RepairRequest repair,
        RepairResultAction action, int episode, IQueryable<WorkEvent> events, ResultData data, DateTime now, CancellationToken ct)
    {
        var reopening = action == RepairResultAction.Reopen;
        var result = await SubmittedAsync(events, requireAccepted: reopening, ct);
        if ((!reopening || data.ResultId.HasValue) && data.ResultId != result.Id)
            throw new EquipmentProblem("Результат изменился. Проверьте актуальный эпизод.", "ResultEventId", 409);
        var accepted = action == RepairResultAction.Accept;
        WorkEvent? decision = null;
        if (!reopening)
        {
            if (accepted && repair.AuthorId != actor.Account.Id && data.Notes == null)
                throw new EquipmentProblem("Поясните принятие результата за автора заявки.", "Notes");
            decision = workflow.Add(actor, repair, WorkEventKind.Acceptance, now, next: new
            {
                decision = accepted ? nameof(AcceptanceDecision.Accepted) : nameof(AcceptanceDecision.Returned), notes = data.Notes
            }, episode: episode, related: result.Id);
            await db.SaveChangesAsync(ct);
        }
        var next = accepted ? RepairStatus.Closed : RepairStatus.New;
        var change = workflow.Add(actor, repair, WorkEventKind.StatusChanged, now,
            new { status = repair.Status.ToString() }, new { status = next.ToString() }, reopening ? data.Reason : data.Notes,
            episode, related: decision?.Id ?? result.Id);
        repair.Status = next;
        if (next == RepairStatus.New)
        {
            repair.AssigneeId = null;
            repair.DeadlineAt = null;
        }
        await db.SaveChangesAsync(ct);
        return new(repair.Id, result.Id, decision?.Id ?? change.Id, episode);
    }
}
