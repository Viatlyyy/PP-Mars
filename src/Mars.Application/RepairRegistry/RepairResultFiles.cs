using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

internal static class RepairResultFiles
{
    public static async Task CheckCapacityAsync(MarsDbContext db, long id, IReadOnlyList<PreparedUpload> files,
        CancellationToken ct)
    {
        if (files.Count == 0) return;
        if (files.Count > PrivateFiles.MaximumFiles ||
            files.Any(file => file.SizeBytes is <= 0 or > PrivateFiles.MaximumFileBytes) ||
            files.Sum(file => file.SizeBytes) > PrivateFiles.MaximumBatchBytes)
            throw new EquipmentProblem("Допускаются до 5 файлов, до 20 МиБ каждый и до 50 МиБ за отправку.", "Files");
        var events = RepairWorkflowRules.Events(db, id);
        var visibleEvents = events.Where(item => (item.Kind == WorkEventKind.Comment || item.Kind == WorkEventKind.ResultSubmitted) &&
            !events.Any(hidden => hidden.Kind == WorkEventKind.CommentHidden && hidden.RelatedEventId == item.Id));
        var used = await db.Attachments.Where(file => file.State == FileState.Ready && (file.RepairRequestId == id ||
            visibleEvents.Any(item => item.Id == file.WorkEventId))).SumAsync(file => file.SizeBytes, ct);
        if (used + files.Sum(file => file.SizeBytes) > 100L * 1024 * 1024)
            throw new EquipmentProblem("Совокупный размер доступных вложений заявки превышает 100 МиБ.", "Files");
    }

    public static void Attach(MarsDbContext db, EquipmentActor actor, long eventId,
        IReadOnlyList<PreparedUpload> files, DateTime now)
    {
        foreach (var file in files)
            db.Attachments.Add(new Attachment
            {
                Id = file.Id, OriginalName = file.OriginalName, SizeBytes = file.SizeBytes, MediaType = file.MediaType,
                Sha256 = file.Sha256, UploadedById = actor.Account.Id, UploadedAt = now, State = FileState.Ready,
                WorkEventId = eventId
            });
    }
}
