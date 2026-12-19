using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mars.Library.Model;
using Mars.Application.EquipmentRegistry;

namespace Mars.Application.MaintenanceRegistry;

public sealed record MaintenanceChecklistItem(
    [property: JsonPropertyName("position")] int Position,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("outcome")] MaintenanceItemOutcome? Outcome = null,
    [property: JsonPropertyName("explanation")] string? Explanation = null,
    [property: JsonPropertyName("marked_by_id")] long? MarkedById = null,
    [property: JsonPropertyName("marked_at")] DateTime? MarkedAt = null,
    [property: JsonPropertyName("repair_request_id")] long? RepairRequestId = null,
    [property: JsonPropertyName("shared_issue_confirmation")] MaintenanceSharedIssueConfirmation? SharedIssueConfirmation = null)
{
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? HistoricalFields { get; init; }
}

public sealed record MaintenanceSharedIssueConfirmation(
    [property: JsonPropertyName("repair_request_id")] long RepairRequestId,
    [property: JsonPropertyName("positions")] int[] Positions,
    [property: JsonPropertyName("explanation")] string Explanation,
    [property: JsonPropertyName("confirmed_by_id")] long ConfirmedById,
    [property: JsonPropertyName("confirmed_at")] DateTime ConfirmedAt);

internal sealed record MaintenanceSharedIssueGroup(int[] Positions, MaintenanceSharedIssueConfirmation? Confirmation);

public static class MaintenanceChecklist
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter<MaintenanceItemOutcome>(allowIntegerValues: false) }
    };

    public static MaintenanceChecklistItem[] Parse(JsonElement checklist, bool allowEmpty = false)
    {
        if (checklist.ValueKind != JsonValueKind.Array || checklist.GetArrayLength() > 30 ||
            !allowEmpty && checklist.GetArrayLength() == 0)
            throw InvalidChecklist();
        var result = new List<MaintenanceChecklistItem>(checklist.GetArrayLength());
        var positions = new HashSet<int>();
        try
        {
            foreach (var raw in checklist.EnumerateArray())
            {
                if (raw.ValueKind != JsonValueKind.Object)
                    throw InvalidChecklist();
                var item = raw.Deserialize<MaintenanceChecklistItem>(Options) ?? throw InvalidChecklist();
                if (item.Position is < 1 or > 30 || !positions.Add(item.Position) ||
                    item.Description is null || item.Description.Trim().EnumerateRunes().Count() is < 3 or > 250 ||
                    item.Explanation?.EnumerateRunes().Count() > 2000 ||
                    item.RepairRequestId is <= 0 ||
                    item.RepairRequestId is not null && item.Outcome != MaintenanceItemOutcome.Issue)
                    throw InvalidChecklist();

                if (item.Outcome is { } outcome)
                {
                    if (raw.GetProperty("outcome").GetString() != outcome.ToString() ||
                        item.MarkedById is null or <= 0 || item.MarkedAt is null ||
                        !raw.GetProperty("marked_at").TryGetDateTimeOffset(out var timestamp) ||
                        !HasOffset(raw.GetProperty("marked_at").GetString()!) ||
                        outcome is MaintenanceItemOutcome.Issue or MaintenanceItemOutcome.NotApplicable &&
                        string.IsNullOrWhiteSpace(item.Explanation))
                        throw InvalidChecklist();
                    item = item with { MarkedAt = timestamp.UtcDateTime };
                }
                else if (item.MarkedById is not null || item.MarkedAt is not null)
                    throw InvalidChecklist();

                result.Add(item);
            }
        }
        catch (JsonException)
        {
            throw InvalidChecklist();
        }
        return result.OrderBy(item => item.Position).ToArray();
    }

    public static MaintenanceChecklistItem[] New(IReadOnlyList<string> descriptions, bool confirmDuplicates)
    {
        if (descriptions.Count is < 1 or > 30)
            throw new EquipmentProblem("Добавьте от 1 до 30 пунктов чек-листа.", "Items");
        var items = descriptions.Select((description, index) =>
            new MaintenanceChecklistItem(index + 1, EquipmentProof.Text(description, 3, 250, "Items", required: true)!)).ToArray();
        if (!confirmDuplicates && items.Select(item => item.Description).Distinct(StringComparer.OrdinalIgnoreCase).Count() != items.Length)
            throw new EquipmentProblem("Проверьте повторяющиеся пункты и подтвердите их сохранение.", "ConfirmDuplicateItems");
        return items;
    }

    internal static JsonElement? ReplaceDraft(JsonElement current, MaintenanceChecklistItem[] proposed, bool allowEmpty = false)
    {
        var existing = Parse(current, allowEmpty);
        var sameDescriptions = existing.Select(item => item.Description)
            .SequenceEqual(proposed.Select(item => item.Description), StringComparer.Ordinal);
        if (!sameDescriptions)
            return Serialize(proposed);
        if (existing.Select(item => item.Position).SequenceEqual(proposed.Select(item => item.Position)))
            return null;

        return Serialize(existing.Select((item, index) => item with { Position = index + 1 }));
    }

    public static JsonElement Serialize(IEnumerable<MaintenanceChecklistItem> items) =>
        JsonSerializer.SerializeToElement(items, Options);

    internal static IEnumerable<MaintenanceSharedIssueGroup> SharedIssueGroups(IEnumerable<MaintenanceChecklistItem> checklist)
    {
        foreach (var group in checklist.Where(item => item.Outcome == MaintenanceItemOutcome.Issue && item.RepairRequestId != null)
                     .GroupBy(item => item.RepairRequestId!.Value))
        {
            var positions = group.Select(item => item.Position).Order().ToArray();
            if (positions.Length < 2) continue;

            var stored = group.Select(item => item.SharedIssueConfirmation).OfType<MaintenanceSharedIssueConfirmation>().ToArray();
            var confirmation = stored.Length == 1 ? stored[0] : null;
            if (confirmation is { } proof &&
                (proof.RepairRequestId != group.Key || proof.Positions == null || !positions.SequenceEqual(proof.Positions) ||
                 string.IsNullOrWhiteSpace(proof.Explanation) || proof.Explanation.EnumerateRunes().Count() > 2000 ||
                 proof.ConfirmedById <= 0 || proof.ConfirmedAt == default))
                confirmation = null;
            yield return new(positions, confirmation);
        }
    }

    private static bool HasOffset(string value) =>
        value.EndsWith('Z') || value.Length >= 6 && value[^6] is '+' or '-' && value[^3] == ':';

    private static EquipmentProblem InvalidChecklist() =>
        new("Не удалось проверить сохранённые пункты. Обратитесь к администратору.", "Items", StatusCodes.Status409Conflict);
}
