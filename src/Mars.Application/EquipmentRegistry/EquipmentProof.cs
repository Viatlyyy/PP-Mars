using System.Globalization;
using System.Text;
using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Mars.Application.Files;
using Mars.Application.ViewModels;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.EquipmentRegistry;

public sealed class EquipmentProof(MarsDbContext db, PrivateFiles files)
{
    private static readonly HashSet<string> CurrentFacts =
        ["inventory_number", "site_id", "condition", "custodian_id", "location"];

    public static Dictionary<string, object?> Facts(Equipment machine) => new(StringComparer.Ordinal)
    {
        ["name"] = machine.Name, ["inventory_number"] = machine.InventoryNumber, ["site_id"] = machine.SiteId,
        ["condition"] = machine.Condition?.ToString(), ["model"] = machine.Model, ["serial_number"] = machine.SerialNumber,
        ["location"] = machine.Location, ["custodian_id"] = machine.CustodianId,
        ["commissioned_on"] = machine.CommissionedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    };

    public static string? SafeUrl(string? value)
    {
        var text = value?.Trim();
        if (text is not { Length: > 0 and <= 2048 } || text.Any(char.IsWhiteSpace) || text.Any(char.IsControl) ||
            !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
            url.UserInfo.Length != 0 || url.Host.Length == 0)
            return null;
        return url.AbsoluteUri.Length <= 2048 ? url.AbsoluteUri : null;
    }

    public static string? Text(string? value, int min, int max, string field, bool required = false)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text) && !required)
            return null;
        if (text is null || text.EnumerateRunes().Count() < min || text.EnumerateRunes().Count() > max ||
            text.Any(character => char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
            throw new EquipmentProblem($"Введите от {min} до {max} символов.", field);
        return text;
    }

    public async Task<EquipmentSource> BuildAsync(EquipmentActor actor, Equipment machine, EquipmentSourceInput input,
        PreparedUpload? file, CancellationToken cancellation)
    {
        if (!input.Confirmed)
            throw new EquipmentProblem("Подтвердите, что первичный документ проверен и относится к этому оборудованию.",
                "Source.Confirmed");
        if (input.Kind is not { } kind || !Enum.IsDefined(kind))
            throw new EquipmentProblem("Укажите допустимый вид источника.", "Source.Kind");
        if (input.Evidence is not { } evidence || !Enum.IsDefined(evidence) ||
            (kind == EquipmentSourceKind.Procurement) != (evidence == EquipmentEvidence.ProcurementNeed))
            throw new EquipmentProblem("Укажите подходящий характер доказательства. Закупка подтверждает только потребность.",
                "Source.Evidence");
        var url = SafeUrl(input.SourceUrl);
        if (!string.IsNullOrWhiteSpace(input.SourceUrl) && url is null)
            throw new EquipmentProblem("Укажите действительную ссылку HTTP или HTTPS без учётных данных.", "Source.SourceUrl");
        if (url is null && file is null)
            throw new EquipmentProblem("Добавьте ссылку на первичный документ или приложите файл источника.", "Source.SourceUrl");
        var facts = Facts(machine);
        var selected = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var field in input.Fields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            if (field == "instance" && evidence == EquipmentEvidence.CurrentInstance)
                selected[field] = true;
            else if (field is not null && facts.TryGetValue(field, out var fact) && fact is not null &&
                (evidence != EquipmentEvidence.ProcurementNeed || field == "name") &&
                (evidence == EquipmentEvidence.CurrentInstance || !CurrentFacts.Contains(field)))
                selected[field] = fact;
            else
                throw new EquipmentProblem("Выберите заполненные поля, которые этот вид источника может подтверждать.",
                    "Source.Fields");
        }
        if (selected.Count == 0)
            throw new EquipmentProblem("Выберите проверенные поля.", "Source.Fields");

        var verifiedAt = await db.Database.SqlQuery<DateTime>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(cancellation);
        return new EquipmentSource
        {
            EquipmentId = machine.Id, Kind = kind, Evidence = evidence,
            Title = Text(input.Title, 3, 250, "Source.Title", required: true)!,
            DocumentOn = input.DocumentOn, EvidenceOn = input.EvidenceOn, SourceUrl = url,
            Locator = Text(input.Locator, 1, 300, "Source.Locator", required: true)!,
            VerifiedById = actor.Account.Id, VerifiedAt = verifiedAt,
            VerificationNotes = Text(input.VerificationNotes, 1, 2000, "Source.VerificationNotes"),
            ConfirmedFields = JsonSerializer.SerializeToElement(selected)
        };
    }

    public async Task EnsureAsync(Equipment machine, IReadOnlyCollection<EquipmentSource> pending, Guid? excludingFileId,
        CancellationToken cancellation)
    {
        var sources = new List<EquipmentSource>(pending);
        if (machine.Id != 0)
            sources.AddRange(await ReadBackedAsync(machine.Id, excludingFileId, cancellation));
        if (machine.Mode == EquipmentMode.Working && !sources.Any(source => ActiveCurrent(source, machine) &&
            source.ConfirmedFields.TryGetProperty("instance", out var confirmed) && confirmed.ValueKind == JsonValueKind.True))
            throw new EquipmentProblem("Для рабочего паспорта подтвердите конкретный актуальный экземпляр оборудования.",
                "Source.Fields");
        var missing = Facts(machine).Where(field => field.Value is not null && !sources.Any(source =>
            CanProve(source, machine, field.Key) && Matches(source, field.Key, field.Value)))
            .Select(field => EquipmentText.Facts[field.Key]).ToArray();
        if (missing.Length > 0)
            throw new EquipmentProblem($"Нет действующего подтверждения для полей: {string.Join(", ", missing)}.", "Source.Fields");
    }

    public static void RequireChangedFacts(IReadOnlyDictionary<string, object?> before, Equipment updated, EquipmentSource? source)
    {
        var missing = Facts(updated).Where(field => field.Value is not null && !Equals(before[field.Key], field.Value) &&
            (source is null || !CanProve(source, updated, field.Key) || !Matches(source, field.Key, field.Value)))
            .Select(field => EquipmentText.Facts[field.Key]).ToArray();
        if (missing.Length > 0)
            throw new EquipmentProblem($"Подтвердите изменённые поля: {string.Join(", ", missing)}.", "Source.Fields");
    }

    public static Attachment SourceAttachment(long sourceId, EquipmentActor actor, PreparedUpload file) => new()
    {
        Id = file.Id, OriginalName = file.OriginalName, SizeBytes = file.SizeBytes, MediaType = file.MediaType,
        Sha256 = file.Sha256, UploadedById = actor.Account.Id, State = FileState.Ready, EquipmentSourceId = sourceId
    };

    private async Task<List<EquipmentSource>> ReadBackedAsync(long id, Guid? excludingFileId, CancellationToken cancellation)
    {
        var rows = await db.EquipmentSources.AsNoTracking().Where(row => row.EquipmentId == id).Select(row => new
        {
            Source = row,
            File = db.Attachments.Where(file => file.EquipmentSourceId == row.Id && file.Id != excludingFileId &&
                file.State == FileState.Ready).Select(file => new { file.Id, file.MediaType }).FirstOrDefault()
        }).ToListAsync(cancellation);
        var result = new List<EquipmentSource>(rows.Count);
        foreach (var row in rows)
        {
            if (SafeUrl(row.Source.SourceUrl) is not null)
                result.Add(row.Source);
            else if (row.File is { } file)
            {
                await using var stream = await files.OpenAsync(file.Id, file.MediaType, false, cancellation);
                if (stream is not null)
                    result.Add(row.Source);
            }
        }
        return result;
    }

    private static bool Matches(EquipmentSource source, string key, object? value) =>
        source.ConfirmedFields.TryGetProperty(key, out var actual) &&
        JsonElement.DeepEquals(actual, JsonSerializer.SerializeToElement(value));

    private static bool ActiveCurrent(EquipmentSource source, Equipment machine) =>
        source.Evidence == EquipmentEvidence.CurrentInstance &&
        (machine.ReconfirmationRequiredAt is null || source.VerifiedAt > machine.ReconfirmationRequiredAt);

    private static bool CanProve(EquipmentSource source, Equipment machine, string key)
    {
        if (source.Evidence == EquipmentEvidence.ProcurementNeed)
            return machine.Mode == EquipmentMode.Reference && key == "name";
        if (!CurrentFacts.Contains(key))
            return true;
        return machine.Mode == EquipmentMode.Working ? ActiveCurrent(source, machine) :
            source.Evidence == EquipmentEvidence.CurrentInstance;
    }
}
