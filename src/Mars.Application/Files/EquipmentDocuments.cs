using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Files;

public sealed class EquipmentDocuments(MarsDbContext db, EquipmentTransactions transactions,
    EquipmentProof proof, PrivateFiles storage)
{
    private const string UploadOperation = "UploadEquipmentDocuments";
    private const string HideOperation = "HideEquipmentDocument";

    public Task CheckWriteAccessAsync(EquipmentActor actor, long id, CancellationToken cancellation) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var machine = await transactions.LockEquipmentAsync(fresh, id, null, cancellation, write: false);
            EnsureEditable(fresh, machine);
            db.Entry(machine).State = EntityState.Detached;
            return true;
        }, cancellation, write: false);

    public async Task UploadAsync(EquipmentActor actor, long id, EquipmentDocumentUploadInput input,
        int multipartFileCount, CancellationToken cancellation)
    {
        if (input.Version is null || input.CommandId == Guid.Empty)
            throw new EquipmentProblem("Обновите страницу и повторите загрузку.", "");
        if (input.Documents.Count is < 1 or > PrivateFiles.MaximumFiles)
            throw new EquipmentProblem("Укажите от одного до пяти документов.", "Documents");

        var drafts = input.Documents.Select(Validate).ToArray();
        var files = drafts.SelectMany(draft => new[] { draft.File, draft.Photo?.File }.OfType<IFormFile>()).ToArray();
        if (files.Length != multipartFileCount)
            throw new EquipmentProblem("Проверьте, что каждый файл выбран только в одном поле формы.", "Documents");
        if (drafts.Where(draft => IsSingleVersionSeries(draft.Kind)).GroupBy(draft => draft.Kind).Any(group => group.Count() > 1))
            throw new EquipmentProblem("В одной отправке можно добавить одну версию паспорта и одну фотографию.", "Documents");
        if (drafts.Where(draft => draft.ReplaceId is not null).GroupBy(draft => draft.ReplaceId).Any(group => group.Count() > 1))
            throw new EquipmentProblem("В одной отправке замените каждую версию только один раз.", "Documents");

        var prepared = await storage.PrepareAsync(files, cancellation);
        var uploads = new List<DocumentUpload>(drafts.Length);
        var next = 0;
        foreach (var draft in drafts)
        {
            var file = prepared[next++];
            if (draft.Kind == EquipmentDocumentKind.Photo && file.MediaType is not (PrivateFiles.PngMediaType or PrivateFiles.JpegMediaType))
                throw new EquipmentProblem("Для фотографии выберите изображение JPEG или PNG.", draft.Field + ".File");
            var evidence = draft.Photo?.File is null ? null : prepared[next++];
            if (evidence is not null && file.Sha256.AsSpan().SequenceEqual(evidence.Sha256))
                throw new EquipmentProblem("Выберите отдельный файл, подтверждающий происхождение снимка и разрешение.", draft.Field + ".PhotoEvidenceFile");
            uploads.Add(new(draft, file, evidence));
        }

        var payload = EquipmentTransactions.Hash(new { id, input.Version, documents = uploads.Select(CommandPayload).ToArray() });
        await transactions.RunAsync(actor, async fresh =>
        {
            var machine = await transactions.LockEquipmentAsync(fresh, id, null, cancellation);
            EnsureEditable(fresh, machine);
            if (await transactions.FindCommandAsync(fresh, UploadOperation, input.CommandId, payload, cancellation) is not null)
                return true;

            EnsureVersion(machine, input.Version);
            var previous = await FindPreviousAsync(id, uploads, cancellation);
            await storage.LockForCommitAsync(db, prepared, cancellation);
            var now = await DatabaseTimeAsync(cancellation);
            var replaced = previous.Values.Select(row => row.Id).ToArray();
            if (replaced.Length > 0)
            {
                await db.Attachments.Where(row => replaced.Contains(row.Id))
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ReplacedAt, now), cancellation);
            }

            foreach (var upload in uploads)
                await AddAsync(fresh, id, upload, previous.GetValueOrDefault(upload.File.Id), now, cancellation);

            await AdvanceVersionAsync(id, cancellation);
            transactions.Audit(fresh, id, UploadOperation, "Succeeded",
                new { attachments = uploads.Select(upload => upload.File.Id).ToArray(), replaced });
            transactions.AddCommand(fresh, UploadOperation, input.CommandId, payload,
                new { equipment_id = id, attachments = uploads.Select(upload => upload.File.Id).ToArray() });
            return true;
        }, cancellation);
    }

    public Task HideAsync(EquipmentActor actor, long id, Guid attachmentId, EquipmentDocumentHideInput input,
        CancellationToken cancellation) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var machine = await transactions.LockEquipmentAsync(fresh, id, null, cancellation);
            EnsureEditable(fresh, machine);
            if (input.Version is null)
                throw new EquipmentProblem("Обновите страницу и повторите скрытие.", "Version");
            EnsureVersion(machine, input.Version);

            var file = await ReadyEquipmentFiles().SingleOrDefaultAsync(row => row.Id == attachmentId &&
                (row.EquipmentId == id || db.EquipmentSources.Any(source =>
                    source.Id == row.EquipmentSourceId && source.EquipmentId == id)), cancellation);
            if (file is null)
                throw new EquipmentProblem("Файл не найден.", "", StatusCodes.Status404NotFound);

            var reason = EquipmentProof.Text(input.Reason, 1, 2000, "Reason", required: true)!;
            if (file.EquipmentSourceId is { } sourceId)
                await EnsureEvidenceAfterHideAsync(machine, file.Id, sourceId, cancellation);

            var previous = HistoryValues(file);
            file.State = FileState.Hidden;
            file.HiddenById = fresh.Account.Id;
            file.HiddenAt = await DatabaseTimeAsync(cancellation);
            file.HiddenReason = reason;
            await AdvanceVersionAsync(id, cancellation);
            transactions.Event(fresh, id, "DocumentHidden", previous, HistoryValues(file), reason);
            transactions.Audit(fresh, id, HideOperation, "Succeeded", new { attachment_id = file.Id, reason });
            return true;
        }, cancellation);

    public Task<EquipmentFile?> ReadAsync(EquipmentActor actor, Guid attachmentId, CancellationToken cancellation) =>
        transactions.RunAsync(actor, async fresh =>
        {
            var parent = await ReadyEquipmentFiles().Where(row => row.Id == attachmentId)
                .Select(row => row.EquipmentId ?? db.EquipmentSources
                    .Where(source => source.Id == row.EquipmentSourceId)
                    .Select(source => (long?)source.EquipmentId).FirstOrDefault())
                .SingleOrDefaultAsync(cancellation);
            if (parent is null)
                return null;

            await transactions.LockEquipmentAsync(fresh, parent.Value, null, cancellation, write: false);
            return await ReadyEquipmentFiles().Where(row => row.Id == attachmentId)
                .Select(row => new EquipmentFile(row.Id, row.OriginalName, row.MediaType))
                .SingleOrDefaultAsync(cancellation);
        }, cancellation, write: false);

    private IQueryable<Attachment> ReadyEquipmentFiles() => db.Attachments.Where(row =>
        row.State == FileState.Ready && row.RepairRequestId == null && row.MaintenanceTaskId == null &&
        row.WorkEventId == null && (row.EquipmentId != null || row.EquipmentSourceId != null));

    private async Task EnsureEvidenceAfterHideAsync(Equipment machine, Guid attachmentId, long sourceId,
        CancellationToken cancellation)
    {
        var sourceUrl = await db.EquipmentSources.Where(row => row.Id == sourceId).Select(row => row.SourceUrl)
            .SingleAsync(cancellation);
        if (EquipmentProof.SafeUrl(sourceUrl) is null && await db.Attachments.AnyAsync(row =>
                row.ConfirmationSourceId == sourceId && row.State == FileState.Ready, cancellation))
            throw new EquipmentProblem("Этот файл подтверждает разрешение на фотографию. Сначала скройте связанные фотографии.", "Reason");

        await proof.EnsureAsync(machine, [], attachmentId, cancellation);
    }

    private async Task<Dictionary<Guid, Attachment>> FindPreviousAsync(long id, List<DocumentUpload> uploads,
        CancellationToken cancellation)
    {
        var versionedKinds = uploads.Select(upload => upload.Draft.Kind).Where(IsSingleVersionSeries)
            .Select(kind => (EquipmentDocumentKind?)kind).ToArray();
        var requested = uploads.Select(upload => upload.Draft.ReplaceId).OfType<Guid>().ToArray();
        var candidates = await db.Attachments.AsNoTracking()
            .Where(row => row.EquipmentId == id && row.State != FileState.Temporary && row.ReplacedAt == null &&
                (versionedKinds.Contains(row.DocumentKind) || requested.Contains(row.Id)))
            .ToArrayAsync(cancellation);
        var previous = new Dictionary<Guid, Attachment>();
        foreach (var upload in uploads)
        {
            var draft = upload.Draft;
            var match = IsSingleVersionSeries(draft.Kind)
                ? candidates.SingleOrDefault(row => row.DocumentKind == draft.Kind)
                : candidates.SingleOrDefault(row => row.Id == draft.ReplaceId && row.DocumentKind == draft.Kind);
            if (draft.ReplaceId is { } explicitId && match?.Id != explicitId)
                throw new EquipmentProblem("Версия для замены не найдена.", draft.Field + ".ReplaceId", StatusCodes.Status404NotFound);
            if (match is not null)
                previous.Add(upload.File.Id, match);
        }
        return previous;
    }

    private async Task AddAsync(EquipmentActor actor, long id, DocumentUpload upload, Attachment? previous,
        DateTime now, CancellationToken cancellation)
    {
        var draft = upload.Draft;
        var file = AttachmentFrom(upload.File, actor.Account.Id, now);
        if (draft.Photo is { } photo)
        {
            var source = new EquipmentSource
            {
                EquipmentId = id, Kind = EquipmentSourceKind.StaffAttestation, Evidence = EquipmentEvidence.HistoricalMention,
                Title = photo.Title, SourceUrl = photo.Url, Locator = photo.Locator, VerificationNotes = photo.Notes,
                VerifiedAt = now, VerifiedById = actor.Account.Id,
                ConfirmedFields = JsonSerializer.SerializeToElement(new { photo_allowed = true })
            };
            db.EquipmentSources.Add(source);
            await db.SaveChangesAsync(cancellation);
            file.ConfirmationSourceId = source.Id;
            if (upload.Evidence is { } evidence)
            {
                var sourceFile = EquipmentProof.SourceAttachment(source.Id, actor, evidence);
                sourceFile.UploadedAt = now;
                db.Attachments.Add(sourceFile);
            }
            transactions.Event(actor, id, "SourceAdded", next: new { title = source.Title, source_id = source.Id });
        }

        file.EquipmentId = id;
        file.DocumentKind = draft.Kind;
        file.DocumentTitle = draft.Title;
        file.DocumentRevision = draft.Revision;
        db.Attachments.Add(file);
        transactions.Event(actor, id, previous is null ? "DocumentAdded" : "DocumentReplaced",
            previous is null ? null : HistoryValues(previous), HistoryValues(file));
    }

    private static Attachment AttachmentFrom(PreparedUpload upload, long actorId, DateTime now) => new()
    {
        Id = upload.Id, OriginalName = upload.OriginalName, SizeBytes = upload.SizeBytes, MediaType = upload.MediaType,
        Sha256 = upload.Sha256, UploadedById = actorId, UploadedAt = now, State = FileState.Ready
    };

    private static object HistoryValues(Attachment file) => new
    {
        attachment_id = file.Id, document_kind = file.DocumentKind?.ToString(), title = file.DocumentTitle ?? file.OriginalName,
        revision = file.DocumentRevision, state = file.State.ToString()
    };

    private Task<DateTime> DatabaseTimeAsync(CancellationToken cancellation) =>
        db.Database.SqlQueryRaw<DateTime>("SELECT statement_timestamp() AS \"Value\"").SingleAsync(cancellation);

    private Task<int> AdvanceVersionAsync(long id, CancellationToken cancellation) =>
        db.Equipment.Where(machine => machine.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(machine => machine.Name, machine => machine.Name), cancellation);

    private static void EnsureEditable(EquipmentActor actor, Equipment machine)
    {
        if (!EquipmentAccess.CanEdit(actor.Account))
            throw EquipmentTransactions.Denied();
        if (machine.IsArchived)
            throw new EquipmentProblem("Восстановите оборудование из архива, чтобы изменить документы.", "", StatusCodes.Status409Conflict);
    }

    private static void EnsureVersion(Equipment machine, uint? version)
    {
        if (machine.Version != version)
            throw EquipmentTransactions.Conflict();
    }

    private static bool IsSingleVersionSeries(EquipmentDocumentKind kind) =>
        kind is EquipmentDocumentKind.Passport or EquipmentDocumentKind.Photo;

    private static DocumentDraft Validate(EquipmentDocumentInput input, int index)
    {
        var field = $"Documents[{index}]";
        if (input.Kind is not { } kind || !Enum.IsDefined(kind))
            throw new EquipmentProblem("Выберите тип документа.", field + ".Kind");
        var title = EquipmentProof.Text(input.Title, 3, 200, field + ".Title", required: true)!;
        var revision = EquipmentProof.Text(input.Revision, 1, 80, field + ".Revision", required: true)!;
        var file = input.File ?? throw new EquipmentProblem("Выберите файл документа.", field + ".File");
        PhotoAttestation? photo = null;
        if (kind == EquipmentDocumentKind.Photo)
        {
            if (!input.PhotoConfirmed)
                throw new EquipmentProblem("Подтвердите происхождение снимка и разрешение на его использование.", field + ".PhotoConfirmed");
            var photoTitle = EquipmentProof.Text(input.PhotoTitle, 3, 250, field + ".PhotoTitle", required: true)!;
            var locator = EquipmentProof.Text(input.PhotoLocator, 1, 300, field + ".PhotoLocator", required: true)!;
            var notes = EquipmentProof.Text(input.PhotoNotes, 1, 2000, field + ".PhotoNotes", required: true)!;
            var url = EquipmentProof.SafeUrl(input.PhotoUrl);
            if ((url is null && input.PhotoEvidenceFile is null) ||
                (url is null && !string.IsNullOrWhiteSpace(input.PhotoUrl)))
                throw new EquipmentProblem("Укажите адрес HTTP/HTTPS источника или приложите отдельный файл основания.", field + ".PhotoUrl");
            photo = new(photoTitle, url, locator, notes, input.PhotoEvidenceFile);
        }
        else if (input.HasPhotoConfirmation)
        {
            throw new EquipmentProblem("Сведения о разрешении предназначены для фотографии.", field + ".PhotoConfirmed");
        }
        return new(field, kind, title, revision, input.ReplaceId, file, photo);
    }

    private static object CommandPayload(DocumentUpload upload) => new
    {
        upload.Draft.Kind, upload.Draft.Title, upload.Draft.Revision, upload.Draft.ReplaceId,
        file = FilePayload(upload.File),
        photo = upload.Draft.Photo is { } photo ? new
        {
            photo.Title, photo.Url, photo.Locator, photo.Notes, evidence = upload.Evidence is { } file ? FilePayload(file) : null
        } : null
    };

    private static object FilePayload(PreparedUpload upload) => new
    {
        upload.OriginalName, upload.MediaType, upload.SizeBytes, sha256 = Convert.ToHexString(upload.Sha256)
    };

    private sealed record DocumentDraft(string Field, EquipmentDocumentKind Kind, string Title, string Revision,
        Guid? ReplaceId, IFormFile File, PhotoAttestation? Photo);
    private sealed record PhotoAttestation(string Title, string? Url, string Locator, string Notes, IFormFile? File);
    private sealed record DocumentUpload(DocumentDraft Draft, PreparedUpload File, PreparedUpload? Evidence);
}

public sealed record EquipmentFile(Guid Id, string OriginalName, string MediaType);
