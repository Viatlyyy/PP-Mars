using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.RepairRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Files;

public sealed class RepairEventFiles(MarsDbContext db, EquipmentTransactions transactions, PrivateFiles storage,
    RepairResultCommands results)
{
    public Task<IReadOnlyList<PreparedUpload>> PrepareAsync(IEnumerable<IFormFile> files, CancellationToken ct)
    {
        foreach (var file in files)
        {
            var type = Path.GetExtension(file.FileName).ToLowerInvariant() switch
            {
                ".png" => PrivateFiles.PngMediaType, ".jpg" or ".jpeg" => PrivateFiles.JpegMediaType,
                ".pdf" => PrivateFiles.PdfMediaType, _ => null
            };
            if (type != null && !string.IsNullOrEmpty(file.ContentType) && file.ContentType != "application/octet-stream" &&
                !string.Equals(file.ContentType, type, StringComparison.OrdinalIgnoreCase))
                throw new EquipmentProblem("Тип файла не соответствует расширению.", "Files");
        }
        return storage.PrepareAsync(files, ct);
    }

    public async Task<IReadOnlyList<PreparedUpload>> PrepareResultAsync(EquipmentActor actor, long id,
        RepairResultInput input, CancellationToken ct)
    {
        if (input.Files.Count + input.CopyDocumentIds.Length > PrivateFiles.MaximumFiles ||
            input.CopyDocumentIds.Distinct().Count() != input.CopyDocumentIds.Length)
            throw new EquipmentProblem("Выберите до пяти различных файлов и копий документов.", "Files");
        if (input.CopyDocumentIds.Length > 0 && !input.ConfirmDocumentCopies)
            throw new EquipmentProblem("Подтвердите копирование документов оборудования в результат.", "ConfirmDocumentCopies");
        var uploads = await PrepareAsync(input.Files, ct);
        if (input.CopyDocumentIds.Length == 0) return uploads;
        var replay = await results.RestoreReplayCopiesAsync(actor, id, input, ct);
        if (replay != null) return uploads.Concat(replay).ToArray();
        var copies = await transactions.RunAsync(actor, async fresh =>
        {
            var repair = await db.VisibleRepairs(fresh.Account).SingleOrDefaultAsync(r => r.Id == id, ct) ?? throw RepairAccess.Missing();
            if (!RepairResultRules.CanReplay(fresh.Account, repair, RepairResultAction.Submit)) throw EquipmentTransactions.Denied();
            await transactions.LockEquipmentAsync(fresh, repair.EquipmentId, null, ct, write: false);
            var prepared = new List<PreparedUpload>();
            var origins = new List<RepairDocumentCopy>();
            foreach (var selected in input.CopyDocumentIds)
            {
                var source = await db.Attachments.AsNoTracking().SingleOrDefaultAsync(f => f.Id == selected &&
                    f.EquipmentId == repair.EquipmentId && f.State == FileState.Ready && f.ReplacedAt == null && f.DocumentKind != null, ct)
                    ?? throw new EquipmentProblem("Выбранный документ паспорта недоступен. Уберите его или выберите актуальную версию.", "CopyDocumentIds", 409);
                await using var stream = await storage.OpenAsync(source.Id, source.MediaType, false, ct)
                    ?? throw new EquipmentProblem("Исходный документ временно недоступен. Уберите его из выбранных копий.", "CopyDocumentIds", 409);
                var upload = new FormFile(stream, 0, stream.Length, "Files", source.OriginalName)
                    { Headers = new HeaderDictionary(), ContentType = source.MediaType };
                var copy = (await PrepareAsync([upload], ct)).Single();
                prepared.Add(copy);
                origins.Add(new(source.Id, source.OriginalName, source.DocumentRevision, copy.Id));
            }
            input.Copies = origins;
            return prepared;
        }, ct, write: false);
        return uploads.Concat(copies).ToArray();
    }
}
