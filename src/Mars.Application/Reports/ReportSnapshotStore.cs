using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Mars.Application.Reports;

public sealed class ReportStorageOptions
{
    public int SnapshotMiB { get; set; } = 64;
    public int TotalMiB { get; set; } = 256;
    public int PerAccount { get; set; } = 3;
    public int ParallelGenerations { get; set; } = 3;
}

public sealed class ReportSnapshotStore(TimeProvider time, IOptions<ReportStorageOptions> configuration)
{
    private const long MiB = 1024 * 1024;
    private readonly Dictionary<string, ReportSnapshot> snapshots = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly SemaphoreSlim generations = new(configuration.Value.ParallelGenerations);
    private long size;
    public long MaxSnapshotBytes => configuration.Value.SnapshotMiB * MiB;

    public Task<bool> TryStartAsync(CancellationToken ct) => generations.WaitAsync(0, ct);
    public void Finish() => generations.Release();

    public string Publish(ReportSnapshot snapshot)
    {
        if (snapshot.EstimateBytes > MaxSnapshotBytes) throw TooLarge();
        lock (gate)
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (snapshot.Expires <= now) throw Expired();
            RemoveExpired(now);
            var prior = snapshots.Where(entry => entry.Value.OwnerId == snapshot.OwnerId)
                .OrderByDescending(entry => entry.Value.At).Skip(configuration.Value.PerAccount - 1).Select(entry => entry.Key).ToArray();
            foreach (var key in prior) Remove(key);
            while (size + snapshot.EstimateBytes > configuration.Value.TotalMiB * MiB)
                Remove(snapshots.MinBy(entry => entry.Value.At).Key);
            var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
            snapshots.Add(token, snapshot);
            size += snapshot.EstimateBytes;
            return token;
        }
    }

    public ReportSnapshot? Read(string token, long owner)
    {
        if (!ValidToken(token)) return null;
        lock (gate)
        {
            if (!snapshots.TryGetValue(token, out var snapshot) || snapshot.OwnerId != owner) return null;
            if (snapshot.Expires <= time.GetUtcNow().UtcDateTime)
            {
                Remove(token);
                throw Expired();
            }
            return snapshot;
        }
    }

    internal void SweepExpired()
    {
        lock (gate) RemoveExpired(time.GetUtcNow().UtcDateTime);
    }

    private void RemoveExpired(DateTime now)
    {
        foreach (var key in snapshots.Where(entry => entry.Value.Expires <= now).Select(entry => entry.Key).ToArray())
            Remove(key);
    }

    private void Remove(string token)
    {
        if (snapshots.Remove(token, out var old)) size -= old.EstimateBytes;
    }

    internal static bool ValidToken(string token) =>
        token.Length == 48 && token.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static EquipmentRegistry.EquipmentProblem TooLarge() =>
        ReportFilter.Invalid("", "Отчёт превышает допустимый объём. Сузьте период или фильтры.");

    internal static EquipmentRegistry.EquipmentProblem Expired() =>
        new("Снимок недоступен. Сформируйте отчёт заново.", status: StatusCodes.Status410Gone);
}
