using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed partial class MaintenanceExecutionCommands
{
    private const int RepairPageSize = 10;

    public Task<MaintenanceRepairOptions> RepairOptionsAsync(EquipmentActor actor, long id, int position,
        string? q, int page, CancellationToken ct, long? candidateId = null) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var task = await CheckAccessAsync(fresh, id, MaintenanceExecutionAction.Link, ct);
            RequireState(task, MaintenanceExecutionAction.Link);
            var checklist = MaintenanceChecklist.Parse(task.Checklist);
            if (!checklist.Any(item => item.Position == position && item.Outcome == MaintenanceItemOutcome.Issue))
                throw EquipmentTransactions.Missing();
            if (page is < 1 or > 10000)
                throw new EquipmentProblem("Недопустимый номер страницы.", "repairPage", 400);
            var term = EquipmentProof.Text(q, 1, 100, "repairSearch");
            var eligible = MaintenanceIssueRepairs.Eligible(db, fresh.Account, task);
            var candidate = candidateId is > 0
                ? await MaintenanceIssueRepairs.Project(eligible.Where(row => row.Id == candidateId)).SingleOrDefaultAsync(ct)
                : null;
            if (term != null)
            {
                var pattern = "%" + term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                    .Replace("_", "\\_", StringComparison.Ordinal) + "%";
                eligible = eligible.Where(row => EF.Functions.ILike(EF.Functions.Collate(row.Number, "und-x-icu"), pattern, "\\") ||
                    EF.Functions.ILike(EF.Functions.Collate(row.Subject, "und-x-icu"), pattern, "\\"));
            }
            var results = await MaintenanceIssueRepairs.Project(eligible.OrderByDescending(row => row.CreatedAt)
                .ThenByDescending(row => row.Id).Skip((page - 1) * RepairPageSize).Take(RepairPageSize + 1)).ToArrayAsync(ct);
            return new MaintenanceRepairOptions(results.Take(RepairPageSize).ToArray(), page, results.Length > RepairPageSize, candidate);
        }, ct, write: false);

    private async Task UpdateItemAsync(EquipmentActor actor, MaintenanceTask task, MaintenanceExecutionAction action,
        Mutation data, Acting acting, DateTime now, CancellationToken ct)
    {
        var checklist = MaintenanceChecklist.Parse(task.Checklist);
        var index = Array.FindIndex(checklist, item => item.Position == data.Position);
        if (index < 0)
            throw new EquipmentProblem("Пункт чек-листа не найден.", "Position");
        var before = checklist[index];
        var after = before;
        var reason = data.Reason;
        MaintenanceSharedIssueConfirmation? confirmation = null;
        string kind;
        switch (action)
        {
            case MaintenanceExecutionAction.Mark:
                if (before.Outcome != null && reason == null)
                    throw new EquipmentProblem("Введите причину исправления отметки.", "Reason");
                if (before.Outcome == null && reason != null)
                    throw new EquipmentProblem("Для первой отметки причина исправления не требуется.", "Reason");
                kind = before.Outcome == null ? ChecklistMarked : ChecklistCorrected;
                after = before with
                {
                    Outcome = data.Outcome,
                    Explanation = data.Explanation,
                    MarkedById = acting.ActualId,
                    MarkedAt = now,
                    RepairRequestId = data.Outcome == MaintenanceItemOutcome.Issue ? before.RepairRequestId : null
                };
                if (before.Outcome == after.Outcome && before.Explanation == after.Explanation && before.MarkedById == after.MarkedById)
                    throw new EquipmentProblem("Отметка не изменилась.", "Outcome");
                break;
            case MaintenanceExecutionAction.Clear:
                if (before.Outcome == null)
                    throw new EquipmentProblem("У пункта ещё нет отметки.", "Position", 409);
                kind = ChecklistCleared;
                after = before with { Outcome = null, Explanation = null, MarkedById = null, MarkedAt = null, RepairRequestId = null };
                break;
            case MaintenanceExecutionAction.Link:
                if (before.Outcome != MaintenanceItemOutcome.Issue)
                    throw new EquipmentProblem("Связать заявку можно с пунктом с отметкой «Проблема».", "Position", 409);
                var repairId = data.RepairId!.Value;
                if (before.RepairRequestId == repairId)
                    throw new EquipmentProblem("Эта заявка уже связана с пунктом.", "RepairRequestId");
                if (before.RepairRequestId != null && reason == null)
                    throw new EquipmentProblem("Введите причину замены связанной заявки.", "Reason");
                var allowed = await MaintenanceIssueRepairs.LockEligibleAsync(db, actor.Account, task, [repairId], ct);
                if (!allowed.Contains(repairId))
                    throw new EquipmentProblem("Выберите допустимую и доступную ремонтную заявку для этого пункта.", "RepairRequestId");
                var positions = SharedPositions(checklist, before.Position, repairId);
                if (positions.Length > 1)
                    confirmation = ConfirmSharedIssue(data, repairId, positions, actor.Account.Id, now);
                else if (data.ConfirmSharedIssue || data.SharedIssueExplanation != null)
                    throw new EquipmentProblem("Условия связи изменились. Проверьте выбранную заявку.", "RepairRequestId", 409);
                kind = before.RepairRequestId == null ? IssueLinked : IssueLinkChanged;
                after = before with { RepairRequestId = repairId };
                break;
            case MaintenanceExecutionAction.ConfirmShared:
                if (before.RepairRequestId is not { } currentRepairId ||
                    SharedPositions(checklist, before.Position, currentRepairId) is not { Length: > 1 } groupPositions)
                    throw new EquipmentProblem("У пункта больше нет общей ремонтной заявки. Проверьте чек-лист.", "Position", 409);
                var eligible = await MaintenanceIssueRepairs.LockEligibleAsync(db, actor.Account, task, [currentRepairId], ct);
                if (!eligible.Contains(currentRepairId))
                    throw new EquipmentProblem("Связанная ремонтная заявка недоступна для этих пунктов.", "SharedIssueExplanation");
                confirmation = ConfirmSharedIssue(data, currentRepairId, groupPositions, actor.Account.Id, now);
                kind = SharedIssueConfirmed;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }

        var previousConfirmations = new List<MaintenanceSharedIssueConfirmation>();
        for (var i = 0; i < checklist.Length; i++)
        {
            var item = checklist[i];
            if (item.SharedIssueConfirmation is not { } stored ||
                i != index && (item.RepairRequestId == null ||
                    item.RepairRequestId != before.RepairRequestId && item.RepairRequestId != after.RepairRequestId))
                continue;
            previousConfirmations.Add(stored);
            checklist[i] = item with { SharedIssueConfirmation = null };
        }

        after = after with { SharedIssueConfirmation = confirmation };
        checklist[index] = after;
        task.Checklist = MaintenanceChecklist.Serialize(checklist);
        var previous = ItemFacts(before);
        var next = ItemFacts(after);
        acting.CopyTo(next);
        if (previousConfirmations.Count > 0 || confirmation != null)
        {
            previous["shared_issue_confirmations"] = previousConfirmations;
            next["shared_issue_confirmations"] = confirmation == null ? Array.Empty<MaintenanceSharedIssueConfirmation>() : [confirmation];
        }
        if (confirmation != null) next["shared_issue_explanation"] = confirmation.Explanation;
        var history = maintenance.Event(actor, task.Id, kind, previous: previous, next: next, reason: reason,
            subjectUserId: acting.ActualId);
        history.OccurredAt = now;
        history.Details = acting.Details();
    }

    private static int[] SharedPositions(IEnumerable<MaintenanceChecklistItem> checklist, int current, long repairId) =>
        checklist.Where(item => item.Position == current || item.RepairRequestId == repairId)
            .Select(item => item.Position).Order().ToArray();

    private static MaintenanceSharedIssueConfirmation ConfirmSharedIssue(Mutation data, long repairId, int[] positions,
        long actorId, DateTime now)
    {
        if (!data.ConfirmSharedIssue || data.SharedIssueExplanation == null)
            throw new EquipmentProblem($"Подтвердите общую неисправность для пунктов {string.Join(", ", positions)} и поясните её.",
                "SharedIssueExplanation");
        return new(repairId, positions, data.SharedIssueExplanation, actorId, now);
    }

    private static Dictionary<string, object?> ItemFacts(MaintenanceChecklistItem item) => new()
    {
        ["position"] = item.Position, ["description"] = item.Description, ["outcome"] = item.Outcome?.ToString(),
        ["explanation"] = item.Explanation, ["marked_by_id"] = item.MarkedById, ["marked_at"] = item.MarkedAt,
        ["repair_request_id"] = item.RepairRequestId
    };

    private static Mutation Normalize(MaintenanceExecutionAction action, MaintenanceExecutionInput input)
    {
        var item = action is MaintenanceExecutionAction.Mark or MaintenanceExecutionAction.Clear or
            MaintenanceExecutionAction.Link or MaintenanceExecutionAction.ConfirmShared;
        if (item && input.Position is not (>= 1 and <= 30))
            throw new EquipmentProblem("Укажите номер пункта чек-листа.", "Position");
        var confirming = action is MaintenanceExecutionAction.Cancel or MaintenanceExecutionAction.Void;
        if (confirming && !input.Confirm)
            throw new EquipmentProblem("Подтвердите выбранное действие.", "Confirm");
        var reasonRequired = confirming || action is MaintenanceExecutionAction.Clear or MaintenanceExecutionAction.ConfirmShared;
        var normalized = new Mutation(Position: item ? input.Position : null,
            Reason: action == MaintenanceExecutionAction.Start || action == MaintenanceExecutionAction.Complete
                ? null : Text(input.Reason, "Reason", reasonRequired),
            Actual: UsesActing(action) ? input.ActualAssigneeId : null,
            ActingReason: Text(input.ActingReason, "ActingReason"), DifferenceReason: Text(input.DifferenceReason, "DifferenceReason"));

        return action switch
        {
            MaintenanceExecutionAction.Mark => NormalizeMark(input, normalized),
            MaintenanceExecutionAction.Link when input.RepairRequestId > 0 => normalized with
            {
                RepairId = input.RepairRequestId,
                ConfirmSharedIssue = input.ConfirmSharedIssue,
                SharedIssueExplanation = Text(input.SharedIssueExplanation, "SharedIssueExplanation")
            },
            MaintenanceExecutionAction.Link => throw new EquipmentProblem("Выберите ремонтную заявку.", "RepairRequestId"),
            MaintenanceExecutionAction.ConfirmShared => normalized with
            {
                ConfirmSharedIssue = input.ConfirmSharedIssue,
                SharedIssueExplanation = Text(input.SharedIssueExplanation, "SharedIssueExplanation")
            },
            MaintenanceExecutionAction.Complete => normalized with { CompletionNotes = Text(input.CompletionNotes, "CompletionNotes", true) },
            _ => normalized
        };
    }

    private static Mutation NormalizeMark(MaintenanceExecutionInput input, Mutation mutation)
    {
        var outcome = input.Outcome switch
        {
            nameof(MaintenanceItemOutcome.Done) => MaintenanceItemOutcome.Done,
            nameof(MaintenanceItemOutcome.NotApplicable) => MaintenanceItemOutcome.NotApplicable,
            nameof(MaintenanceItemOutcome.Issue) => MaintenanceItemOutcome.Issue,
            _ => throw new EquipmentProblem("Выберите допустимую отметку.", "Outcome")
        };
        return mutation with { Outcome = outcome, Explanation = Text(input.Explanation, "Explanation", outcome != MaintenanceItemOutcome.Done) };
    }

    private static string? Text(string? value, string field, bool required = false) =>
        EquipmentProof.Text(value?.ReplaceLineEndings("\n"), 1, 2000, field, required);

    private sealed record Mutation(int? Position = null, MaintenanceItemOutcome? Outcome = null, string? Explanation = null,
        string? Reason = null, long? RepairId = null, bool ConfirmSharedIssue = false, string? SharedIssueExplanation = null,
        string? CompletionNotes = null, long? Actual = null, string? ActingReason = null, string? DifferenceReason = null);
}
