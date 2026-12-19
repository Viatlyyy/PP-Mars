using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.RepairRegistry;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public sealed class MaintenanceFiles(MarsDbContext db, EquipmentTransactions transactions,
    PrivateFiles storage, RepairEventFiles uploads)
{
    internal static IQueryable<WorkEvent> Comments(MarsDbContext db, long taskId) =>
        db.WorkEvents.AsNoTracking().Where(entry =>
            entry.MaintenanceTaskId == taskId && entry.Kind == WorkEventKind.Comment);

    internal static IQueryable<WorkEvent> HiddenComments(MarsDbContext db, long taskId) =>
        db.WorkEvents.AsNoTracking().Where(entry =>
            entry.MaintenanceTaskId == taskId && entry.Kind == WorkEventKind.CommentHidden);

    private IQueryable<Attachment> VisibleFiles(long taskId)
    {
        var hidden = HiddenComments(db, taskId);
        var visibleComments = Comments(db, taskId).Where(comment =>
            !hidden.Any(entry => entry.RelatedEventId == comment.Id));
        return db.Attachments.AsNoTracking().Where(file => file.State == FileState.Ready &&
            (file.MaintenanceTaskId == taskId || visibleComments.Any(entry => entry.Id == file.WorkEventId)));
    }

    public Task<IReadOnlyList<PreparedUpload>> PrepareAsync(IEnumerable<IFormFile> files, CancellationToken ct) =>
        uploads.PrepareAsync(files, ct);

    public static object Fingerprint(IReadOnlyList<PreparedUpload> files) =>
        files.Select(file => new { file.OriginalName, file.MediaType, file.SizeBytes, file.Sha256 }).ToArray();

    public async Task AttachAsync(EquipmentActor actor, long taskId, long? commentEventId,
        IReadOnlyList<PreparedUpload> files, DateTime now, CancellationToken ct)
    {
        if (files.Count == 0)
            return;

        if (files.Count > PrivateFiles.MaximumFiles ||
            files.Any(file => file.SizeBytes is <= 0 or > PrivateFiles.MaximumFileBytes) ||
            files.Sum(file => file.SizeBytes) > PrivateFiles.MaximumBatchBytes)
            throw new EquipmentProblem("Допускаются до 5 файлов, до 20 МиБ каждый и до 50 МиБ за отправку.", "Files");

        var used = await VisibleFiles(taskId).SumAsync(file => file.SizeBytes, ct);
        if (used + files.Sum(file => file.SizeBytes) > 100L * 1024 * 1024)
            throw new EquipmentProblem("Совокупный размер доступных файлов задания превышает 100 МиБ.", "Files");

        await storage.LockForCommitAsync(db, files, ct);
        foreach (var file in files)
        {
            db.Attachments.Add(new Attachment
            {
                Id = file.Id, OriginalName = file.OriginalName, SizeBytes = file.SizeBytes,
                MediaType = file.MediaType, Sha256 = file.Sha256, UploadedById = actor.Account.Id, UploadedAt = now,
                MaintenanceTaskId = commentEventId is null ? taskId : null, WorkEventId = commentEventId
            });
        }
    }

    public Task<RepairFileRead?> ReadAsync(EquipmentActor actor, Guid id, bool preview, bool thumbnailOnly,
        CancellationToken ct) => transactions.RunAsync<RepairFileRead?>(actor, async fresh =>
    {
        var parent = await db.Attachments.AsNoTracking().Where(file => file.Id == id && file.State == FileState.Ready)
            .Select(file => file.MaintenanceTaskId ?? db.WorkEvents.Where(entry => entry.Id == file.WorkEventId &&
                    entry.Kind == WorkEventKind.Comment)
                .Select(entry => entry.MaintenanceTaskId).SingleOrDefault())
            .SingleOrDefaultAsync(ct);
        if (parent is null)
            return null;

        var visible = db.VisibleMaintenance(fresh.Account, includeVoided: true).Where(task => task.Id == parent);
        if (!await visible.AnyAsync(ct))
            return null;
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM mars.maintenance_tasks WHERE id = {parent} FOR SHARE", ct);
        var file = await VisibleFiles(parent.Value).Where(file => file.Id == id && visible.Any())
            .Select(file => new EquipmentFile(file.Id, file.OriginalName, file.MediaType)).SingleOrDefaultAsync(ct);
        if (file is null || thumbnailOnly && !PrivateFiles.IsImage(file.MediaType))
            return null;
        var thumbnail = preview && PrivateFiles.IsImage(file.MediaType);
        return new(file, await storage.OpenAsync(file.Id, file.MediaType, thumbnail, ct), thumbnail);
    }, ct, write: false);
}
