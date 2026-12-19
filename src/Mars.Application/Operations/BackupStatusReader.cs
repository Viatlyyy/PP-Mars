using System.Security;
using System.Text.Json;

namespace Mars.Application.Operations;

public enum BackupState { NotConfigured, Unavailable, Running, Success, Failed, Stale }

public sealed record BackupStatusSnapshot(BackupState State, DateTimeOffset? LastAttemptAt = null,
    DateTimeOffset? LastSuccessAt = null);

public sealed class BackupStatusReader(IConfiguration configuration, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;

    public BackupStatusSnapshot Read()
    {
        var path = configuration["Backup:StatusFile"];
        if (string.IsNullOrWhiteSpace(path)) return new(BackupState.NotConfigured);
        try
        {
            if (!Path.IsPathFullyQualified(path)) return new(BackupState.Unavailable);
            for (var entry = Path.GetFullPath(path); entry is not null; entry = Path.GetDirectoryName(entry))
                if ((File.GetAttributes(entry) & FileAttributes.ReparsePoint) != 0)
                    return new(BackupState.Unavailable);

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (stream.Length is < 2 or > 8192) return new(BackupState.Unavailable);
            using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("schema", out var schema) ||
                !schema.TryGetInt32(out var version) || version != 1 ||
                !root.TryGetProperty("state", out var state) || state.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("attemptedAt", out var attempt) || !attempt.TryGetDateTimeOffset(out var attemptedAt))
                return new(BackupState.Unavailable);
            DateTimeOffset? success = null;
            if (root.TryGetProperty("lastSuccessAt", out var last) && last.ValueKind != JsonValueKind.Null)
            {
                if (!last.TryGetDateTimeOffset(out var successfulAt)) return new(BackupState.Unavailable);
                success = successfulAt;
            }
            var now = time.GetUtcNow();
            if (attemptedAt > now.AddMinutes(1) || success > now.AddMinutes(1) || success > attemptedAt.AddSeconds(1))
                return new(BackupState.Unavailable);
            var parsed = state.GetString() switch
            {
                "running" => now - attemptedAt > TimeSpan.FromHours(2) ? BackupState.Failed : BackupState.Running,
                "failed" => BackupState.Failed,
                "success" when success is not null => now - success > TimeSpan.FromHours(24) ? BackupState.Stale : BackupState.Success,
                _ => BackupState.Unavailable
            };
            return parsed == BackupState.Unavailable ? new(parsed) : new(parsed, attemptedAt, success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
                                      InvalidOperationException or ArgumentException or SecurityException or NotSupportedException)
        {
            return new(BackupState.Unavailable);
        }
    }
}
