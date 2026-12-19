using Mars.Application.EquipmentRegistry;
using Mars.Application.Files;
using Mars.Application.ViewModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Mars.Application.Controllers;

[Authorize]
[Route("equipment/{id:long}/documents")]
public sealed class EquipmentDocumentsController(EquipmentDocuments documents, EquipmentTransactions transactions,
    EquipmentQueries queries) : Controller
{
    [HttpPost("upload")]
    [RequestSizeLimit(54 * 1024 * 1024)]
    [RequestFormLimits(MultipartBodyLengthLimit = 21 * 1024 * 1024, ValueCountLimit = 128, ValueLengthLimit = 4096)]
    public async Task<IActionResult> Upload(long id, [FromQuery] string? back, [FromQuery] EquipmentDetailQuery query,
        [FromForm] EquipmentDocumentUploadInput input, CancellationToken cancellation)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null)
            return Challenge();
        try
        {
            await documents.CheckWriteAccessAsync(actor, id, cancellation);
            EnsureModel();
            var submittedFiles = Request.Form.Files.Count(file => file.Length > 0 || !string.IsNullOrEmpty(file.FileName));
            await documents.UploadAsync(actor, id, input, submittedFiles, cancellation);
            query.Tab = "documents";
            return Saved(id, back, query, "Документы сохранены.");
        }
        catch (PrivateFileValidationException error)
        {
            return await RenderProblemAsync(actor, id, back, query, input, null, null,
                new EquipmentProblem(error.Message, "Documents"), cancellation);
        }
        catch (EquipmentProblem problem)
        {
            return await RenderProblemAsync(actor, id, back, query, input, null, null, problem, cancellation);
        }
    }

    [HttpPost("{attachmentId:guid}/hide")]
    [RequestSizeLimit(32768)]
    [RequestFormLimits(ValueCountLimit = 16, ValueLengthLimit = 4096)]
    public async Task<IActionResult> Hide(long id, Guid attachmentId, [FromQuery] string? back, [FromQuery] EquipmentDetailQuery query,
        [FromForm] EquipmentDocumentHideInput input, CancellationToken cancellation)
    {
        var actor = await transactions.ReadActorAsync(HttpContext);
        if (actor is null)
            return Challenge();
        try
        {
            if (!ModelState.IsValid)
                await documents.CheckWriteAccessAsync(actor, id, cancellation);
            EnsureModel();
            await documents.HideAsync(actor, id, attachmentId, input, cancellation);
            return Saved(id, back, query, "Файл скрыт.");
        }
        catch (EquipmentProblem problem)
        {
            return await RenderProblemAsync(actor, id, back, query, null, input, attachmentId, problem, cancellation);
        }
    }

    private async Task<IActionResult> RenderProblemAsync(EquipmentActor actor, long id, string? back,
        EquipmentDetailQuery query, EquipmentDocumentUploadInput? upload, EquipmentDocumentHideInput? hide,
        Guid? attachmentId, EquipmentProblem problem, CancellationToken cancellation)
    {
        if (AccessProblem(problem) is { } denied)
            return denied;

        query.Tab = upload is not null || query.Tab != "sources" ? "documents" : "sources";
        query.Normalize();
        var basePath = Url.Content("~/equipment");
        EquipmentDetailPage? page;
        try
        {
            page = await transactions.RunAsync(actor, async fresh =>
            {
                await transactions.LockEquipmentAsync(fresh, id, null, cancellation, write: false);
                return await queries.DetailAsync(fresh.Account, id, basePath, Back(basePath, back), query, cancellation);
            }, cancellation, write: false);
        }
        catch (EquipmentProblem rejection) when (rejection.Status is 401 or 403 or 404)
        {
            return AccessProblem(rejection)!;
        }
        if (page is null)
            return NotFound();

        foreach (var entry in ModelState.Values.Where(entry => entry.Errors.Count > 0))
        {
            entry.Errors.Clear();
            entry.Errors.Add("Проверьте значение поля.");
        }
        ModelState.AddModelError(problem.Field, problem.Message);
        page.Panel = upload is not null ? "documents-upload" : "documents-hide";
        page.UploadInput = upload;
        page.HideInput = hide;
        page.HideAttachmentId = attachmentId;
        Response.StatusCode = problem.Status;
        return View("~/Views/Equipment/Detail.cshtml", page);
    }

    private IActionResult Saved(long id, string? back, EquipmentDetailQuery query, string feedback)
    {
        var basePath = Url.Content("~/equipment");
        var location = QueryHelpers.AddQueryString($"{basePath}/{id}", new Dictionary<string, string?>
        {
            ["tab"] = query.Tab == "sources" ? "sources" : "documents",
            ["older"] = query.Older ? "true" : null,
            ["back"] = Back(basePath, back)
        });
        TempData["EquipmentFeedback"] = feedback;
        Response.Headers.Location = location;
        return StatusCode(StatusCodes.Status303SeeOther);
    }

    private string Back(string basePath, string? back) =>
        back is { Length: <= 4096 } && Url.IsLocalUrl(back) && !back.Contains('#') &&
        (back.Split('?', 2)[0] == basePath || back.Split('?', 2)[0] == basePath + "/references")
            ? back
            : basePath;

    private IActionResult? AccessProblem(EquipmentProblem problem) => problem.Status switch
    {
        StatusCodes.Status401Unauthorized => Challenge(),
        StatusCodes.Status403Forbidden => Forbid(),
        StatusCodes.Status404NotFound => NotFound(),
        _ => null
    };

    private void EnsureModel()
    {
        if (!ModelState.IsValid || !Request.HasFormContentType)
            throw new EquipmentProblem("Проверьте заполнение формы.", "");
    }
}
