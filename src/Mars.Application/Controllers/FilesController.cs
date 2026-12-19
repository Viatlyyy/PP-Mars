using Mars.Application.Auth;
using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.RepairRegistry;
using Mars.Application.MaintenanceRegistry;
using Mars.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;

namespace Mars.Application.Controllers;

[Authorize]
[Route("files/{id:guid}")]
public sealed class FilesController(EquipmentDocuments documents, EquipmentTransactions transactions, PrivateFiles storage,
    MarsDbContext db, RepairCommands repairs, MaintenanceFiles maintenance,
    RequestCorrelation correlation, ILogger<FilesController> logger) : Controller
{
    [HttpGet("download")]
    public Task<IActionResult> Download(Guid id, CancellationToken cancellation) =>
        ReadAsync(id, FileRendition.Download, cancellation);

    [HttpGet("preview")]
    public Task<IActionResult> Preview(Guid id, CancellationToken cancellation) =>
        ReadAsync(id, FileRendition.Preview, cancellation);

    [HttpGet("thumbnail")]
    public Task<IActionResult> Thumbnail(Guid id, CancellationToken cancellation) =>
        ReadAsync(id, FileRendition.Thumbnail, cancellation);

    private async Task<IActionResult> ReadAsync(Guid id, FileRendition rendition, CancellationToken cancellation)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";
        Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        Response.Headers["Referrer-Policy"] = "no-referrer";

        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null)
            return Challenge();

        EquipmentFile? file;
        RepairFileRead? privateRead = null;
        try
        {
            var parent = await db.Attachments.Where(row => row.Id == id).Select(row =>
                row.MaintenanceTaskId != null || db.WorkEvents.Any(entry =>
                    entry.Id == row.WorkEventId && entry.MaintenanceTaskId != null)
                    ? FileParent.Maintenance
                    : row.RepairRequestId != null || row.WorkEventId != null
                        ? FileParent.Repair
                        : row.EquipmentId != null || row.EquipmentSourceId != null
                            ? FileParent.Equipment
                            : FileParent.Missing).SingleOrDefaultAsync(cancellation);
            var preview = rendition != FileRendition.Download;
            var thumbnailOnly = rendition == FileRendition.Thumbnail;
            privateRead = parent switch
            {
                FileParent.Maintenance => await maintenance.ReadAsync(actor, id, preview, thumbnailOnly, cancellation),
                FileParent.Repair => await repairs.ReadFileAsync(actor, id, preview, thumbnailOnly, cancellation),
                _ => null
            };
            file = parent == FileParent.Equipment ? await documents.ReadAsync(actor, id, cancellation) : privateRead?.File;
        }
        catch (EquipmentProblem problem) when (problem.Status == StatusCodes.Status401Unauthorized)
        {
            return Challenge();
        }
        catch (EquipmentProblem problem) when (problem.Status is StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
        {
            return NotFound();
        }
        if (file is null)
            return NotFound();

        var image = file.MediaType is PrivateFiles.JpegMediaType or PrivateFiles.PngMediaType;
        if (rendition == FileRendition.Thumbnail && !image)
            return NotFound();
        var thumbnail = privateRead?.Thumbnail ?? (rendition != FileRendition.Download && image);
        var stream = privateRead is null ? await storage.OpenAsync(file.Id, file.MediaType, thumbnail, cancellation) : privateRead.Stream;
        if (stream is null)
        {
            logger.LogWarning("Ready private file unavailable. Attachment {AttachmentId}, request {Correlation}, rendition {Thumbnail}.",
                file.Id, correlation.Id, thumbnail);
            return NotFound($"Файл временно недоступен. Если ошибка повторяется, обратитесь к администратору. Код обращения {correlation.Id:N}.");
        }

        if (!thumbnail)
            return File(stream, file.MediaType, file.OriginalName);
        var disposition = new ContentDispositionHeaderValue("inline");
        disposition.SetHttpFileName(file.OriginalName);
        Response.Headers.ContentDisposition = disposition.ToString();
        return File(stream, file.MediaType);
    }

    private enum FileParent { Missing, Equipment, Repair, Maintenance }
    private enum FileRendition { Download, Preview, Thumbnail }
}
