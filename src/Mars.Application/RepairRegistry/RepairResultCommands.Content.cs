using System.Security.Cryptography;
using System.Text.Json;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

public sealed partial class RepairResultCommands
{
    private sealed record ResultData(string? Cause = null, string? Work = null, RepairOutcome? Outcome = null,
        EquipmentCondition? Condition = null, string? Recommendations = null, long? Actual = null, string? ActingReason = null,
        string? DifferenceReason = null, string? Waiting = null, long? ResultId = null, string? Notes = null, string? Reason = null);

    private static ResultData Normalize(RepairResultAction action, RepairResultInput input)
    {
        static string? Text(string? value, string field, int min = 1, int max = 2000, bool required = false) =>
            EquipmentProof.Text(value?.ReplaceLineEndings("\n"), min, max, field, required);
        if (action == RepairResultAction.Submit)
        {
            if (input.Outcome is not { } outcome || !Enum.IsDefined(outcome))
                throw new EquipmentProblem("Выберите итог ремонта.", nameof(input.Outcome));
            if (input.ObservedCondition is not { } condition || !Enum.IsDefined(condition))
                throw new EquipmentProblem("Выберите наблюдаемое состояние.", nameof(input.ObservedCondition));
            return new(Text(input.Cause, nameof(input.Cause), min: 10, required: true),
                Text(input.WorkPerformed, nameof(input.WorkPerformed), min: 20, max: 5000, required: true),
                outcome, condition, Text(input.Recommendations, nameof(input.Recommendations)), input.ActualAssigneeId,
                Text(input.ActingReason, nameof(input.ActingReason)), Text(input.DifferenceReason, nameof(input.DifferenceReason)),
                Text(input.WaitingExplanation, nameof(input.WaitingExplanation)));
        }
        if (action == RepairResultAction.Reopen)
            return new(ResultId: input.ResultEventId, Reason: Text(input.Reason, nameof(input.Reason), required: true));
        if (input.ResultEventId is null or <= 0)
            throw new EquipmentProblem("Откройте форму для актуального результата.", nameof(input.ResultEventId), 409);
        var returned = action == RepairResultAction.Return;
        return new(ResultId: input.ResultEventId, Notes: Text(input.Notes, nameof(input.Notes), min: returned ? 10 : 1, required: returned));
    }

    private static void ValidateCopySelection(RepairResultAction action, RepairResultInput input, IReadOnlyList<PreparedUpload> files)
    {
        if (action != RepairResultAction.Submit && (files.Count != 0 || input.CopyDocumentIds.Length != 0 || input.Copies.Count != 0))
            throw new EquipmentProblem("Вложения допускаются только при передаче результата.", "Files");
        if (input.CopyDocumentIds.Length == 0 && input.Copies.Count == 0) return;
        if (!input.ConfirmDocumentCopies || !input.CopyDocumentIds.SequenceEqual(input.Copies.Select(copy => copy.SourceId)) ||
            input.CopyDocumentIds.Distinct().Count() != input.CopyDocumentIds.Length ||
            input.Copies.Select(copy => copy.CopyId).Distinct().Count() != input.Copies.Count ||
            input.Copies.Any(copy => !files.Any(file => file.Id == copy.CopyId)))
            throw new EquipmentProblem("Проверьте выбранные документы и подтвердите приложение копий.", "CopyDocumentIds");
    }

    public Task<IReadOnlyList<PreparedUpload>?> RestoreReplayCopiesAsync(EquipmentActor actor, long id,
        RepairResultInput input, CancellationToken ct) => transactions.RunAsync<IReadOnlyList<PreparedUpload>?>(actor, async fresh =>
        {
            await PermissionAsync(fresh.Account, id, RepairResultAction.Submit, ct);
            var command = await transactions.LockCommandAsync(fresh, Operation(RepairResultAction.Submit), input.CommandId, ct);
            if (command == null) return null;
            var repair = await repairs.LockRepairAsync(fresh.Account, id, ct);
            RequirePermission(fresh.Account, repair, RepairResultAction.Submit);
            var receipt = await ReceiptAsync(command.NewValues, id, RepairResultAction.Submit, ct) ?? throw RepairAccess.Missing();
            var details = await RepairWorkflowRules.Events(db, id).Where(row => row.Id == receipt.ResultEventId)
                .Select(row => row.Details).SingleAsync(ct);
            if (details == null || !details.Value.TryGetProperty("document_copies", out var origins))
                throw EquipmentTransactions.Conflict();
            var copies = origins.EnumerateArray().Select(item => new RepairDocumentCopy(
                item.GetProperty("source_id").GetGuid(), item.GetProperty("source_name").GetString()!,
                item.GetProperty("revision").GetString(), item.GetProperty("copy_id").GetGuid())).ToArray();
            if (!input.CopyDocumentIds.SequenceEqual(copies.Select(copy => copy.SourceId)))
                throw new EquipmentProblem("Этот ключ уже использован с другими документами.", "CommandId", 409);
            var ids = copies.Select(copy => copy.CopyId).ToArray();
            var files = await db.Attachments.AsNoTracking().Where(file => file.WorkEventId == receipt.ResultEventId && ids.Contains(file.Id))
                .Select(file => new PreparedUpload(file.Id, file.OriginalName, file.SizeBytes, file.MediaType, file.Sha256))
                .ToDictionaryAsync(file => file.Id, ct);
            if (files.Count != ids.Length) throw EpisodeConflict();
            input.Copies = copies;
            return ids.Select(key => files[key]).ToArray();
        }, ct, write: false);

    private async Task CheckCopySourcesAsync(EquipmentActor actor, long equipmentId, IReadOnlyList<RepairDocumentCopy> copies,
        IReadOnlyList<PreparedUpload> files, CancellationToken ct)
    {
        await transactions.LockEquipmentAsync(actor, equipmentId, null, ct, write: false);
        var sourceIds = copies.Select(copy => copy.SourceId).ToArray();
        var sources = await db.Attachments.AsNoTracking().Where(row => row.EquipmentId == equipmentId && row.DocumentKind != null &&
            row.State == FileState.Ready && row.ReplacedAt == null && sourceIds.Contains(row.Id)).ToDictionaryAsync(row => row.Id, ct);
        foreach (var copy in copies)
        {
            if (!sources.TryGetValue(copy.SourceId, out var source)) throw RepairAccess.Missing();
            var upload = files.SingleOrDefault(file => file.Id == copy.CopyId);
            if (upload == null || source.Id == upload.Id || source.OriginalName != copy.SourceName ||
                source.DocumentRevision != copy.Revision || source.OriginalName != upload.OriginalName ||
                source.SizeBytes != upload.SizeBytes || source.MediaType != upload.MediaType ||
                !CryptographicOperations.FixedTimeEquals(source.Sha256, upload.Sha256))
                throw new EquipmentProblem("Документ изменился. Проверьте выбранную версию.", "CopyDocumentIds", 409);
            await using var original = await storage.OpenAsync(source.Id, source.MediaType, false, ct);
            if (original == null || original.Length != source.SizeBytes ||
                !CryptographicOperations.FixedTimeEquals(await SHA256.HashDataAsync(original, ct), source.Sha256))
                throw new EquipmentProblem("Документ недоступен. Уберите его из выбранных копий или обратитесь к ответственному.",
                    "CopyDocumentIds", 409);
        }
    }

    private async Task<RepairResultReceipt> SubmitAsync(EquipmentActor actor, RepairRequest repair, int episode,
        IQueryable<WorkEvent> events, ResultData data, IReadOnlyList<RepairDocumentCopy> copies,
        IReadOnlyList<PreparedUpload> files, DateTime now, CancellationToken ct)
    {
        if (await events.AnyAsync(item => item.Kind == WorkEventKind.EpisodeFinished || item.Kind == WorkEventKind.ResultSubmitted, ct))
            throw EpisodeConflict();
        var openWait = await events.Where(item => item.Kind == WorkEventKind.WaitingStarted &&
            !events.Any(end => end.Kind == WorkEventKind.WaitingFinished && end.RelatedEventId == item.Id))
            .Select(item => (long?)item.Id).SingleOrDefaultAsync(ct);
        if ((repair.Status == RepairStatus.Waiting) != openWait.HasValue) throw EpisodeConflict();
        if (openWait.HasValue != (data.Waiting is not null))
            throw new EquipmentProblem("Пояснение завершения ожидания необходимо для заявки в ожидании.", "WaitingExplanation");
        if (repair.CategoryConfirmedById == null || repair.FaultCategoryId is not { } categoryId)
            throw new EquipmentProblem("Для передачи результата подтвердите категорию неисправности.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM mars.fault_categories WHERE id = {categoryId} FOR SHARE", ct);
        var category = await db.FaultCategories.AsNoTracking().SingleAsync(row => row.Id == categoryId, ct);
        if (category.Code == "UNDEFINED" || category.Code == "OTHER" && string.IsNullOrWhiteSpace(repair.CategoryNotes))
            throw new EquipmentProblem("Проверьте подтверждение категории и пояснение категории «Другое».");
        var acting = await workflow.ResolveActingAsync(actor.Account, repair, data.Actual, data.ActingReason, data.DifferenceReason, ct);
        await RepairResultFiles.CheckCapacityAsync(db, repair.Id, files, ct);
        await storage.LockForCommitAsync(db, files, ct);
        await workflow.AddParticipantsAsync(actor, repair, episode, acting, now, ct);
        await db.SaveChangesAsync(ct);
        if (openWait != null)
        {
            workflow.Add(actor, repair, WorkEventKind.WaitingFinished, now, next: new { explanation = data.Waiting },
                reason: data.Waiting, episode: episode, related: openWait, subject: acting.Actual.Id, details: acting.Details);
            await db.SaveChangesAsync(ct);
        }

        var participants = await (from participant in events
            join user in db.Users on participant.SubjectUserId equals user.Id
            where participant.Kind == WorkEventKind.Participant
            orderby user.Id
            select new { id = user.Id, name = user.FullName }).ToArrayAsync(ct);
        var result = workflow.Add(actor, repair, WorkEventKind.ResultSubmitted, now, next: new
        {
            cause = data.Cause, work_performed = data.Work, outcome = data.Outcome.ToString(),
            fault_category_id = category.Id, fault_category_code = category.Code, fault_category_name = category.Name,
            category_notes = repair.CategoryNotes, observed_condition = data.Condition.ToString(), recommendations = data.Recommendations,
            participants
        }, episode: episode, subject: acting.Actual.Id, details: new
        {
            assigned_id = acting.Assigned.Id, assigned_name = acting.Assigned.Name, actual_id = acting.Actual.Id,
            actual_name = acting.Actual.Name, delegated = acting.Delegated, acting_reason = acting.Reason,
            difference_reason = acting.Difference, document_copies = copies.Select(copy => new { source_id = copy.SourceId,
                source_name = copy.SourceName, revision = copy.Revision, copy_id = copy.CopyId,
                confirmed_by_id = actor.Account.Id, confirmed_at = now })
        });
        await db.SaveChangesAsync(ct);
        workflow.Add(actor, repair, WorkEventKind.EpisodeFinished, now, next: new { outcome = nameof(EpisodeOutcome.Submitted) },
            episode: episode, subject: acting.Actual.Id, details: acting.Details);
        RepairResultFiles.Attach(db, actor, result.Id, files, now);
        await db.SaveChangesAsync(ct);

        workflow.Add(actor, repair, WorkEventKind.StatusChanged, now, new { status = repair.Status.ToString() },
            new { status = nameof(RepairStatus.Completed) }, data.Waiting, episode, acting.Actual.Id, details: acting.Details);
        repair.Status = RepairStatus.Completed;
        return new(repair.Id, result.Id, result.Id, episode);
    }
}
