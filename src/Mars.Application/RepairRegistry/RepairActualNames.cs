using System.Text.Json;
using Mars.Library;
using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.RepairRegistry;

internal static class RepairActualNames
{
    internal sealed record Snapshot(string? Actual, string? Assigned, bool CurrentCycle);

    internal static async Task<Dictionary<long, Snapshot>> ReadAsync(MarsDbContext db, long[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var results = db.WorkEvents.AsNoTracking().Where(e => ids.Contains(e.RepairRequestId!.Value) &&
            e.Kind == WorkEventKind.ResultSubmitted);
        var snapshots = await results.Where(e => !results.Any(later => later.RepairRequestId == e.RepairRequestId &&
                (later.EpisodeOrdinal > e.EpisodeOrdinal || later.EpisodeOrdinal == e.EpisodeOrdinal && later.Id > e.Id)))
            .Select(e => new
            {
                e.RepairRequestId, e.Details,
                CurrentCycle = !db.WorkEvents.Any(later => later.RepairRequestId == e.RepairRequestId &&
                    (later.Kind == WorkEventKind.EpisodeStarted && later.EpisodeOrdinal > e.EpisodeOrdinal ||
                     later.Kind == WorkEventKind.StatusChanged && later.OccurredAt >= e.OccurredAt &&
                        (later.EpisodeOrdinal == null || e.EpisodeOrdinal == null || later.EpisodeOrdinal >= e.EpisodeOrdinal) &&
                        EF.Functions.JsonContains(later.NewValues!, "{\"status\":\"New\"}")))
            }).ToArrayAsync(ct);
        return snapshots.ToDictionary(e => e.RepairRequestId!.Value,
            e => new Snapshot(Name(e.Details, "actual_name"), Name(e.Details, "assigned_name"), e.CurrentCycle));
    }

    private static string? Name(JsonElement? details, string key) => details is { ValueKind: JsonValueKind.Object } json &&
        json.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;
}
