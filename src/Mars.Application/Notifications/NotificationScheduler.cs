using System.Collections.Concurrent;
using Microsoft.Extensions.Options;

namespace Mars.Application.Notifications;

public static class NotificationServices
{
    public static IServiceCollection AddNotifications(this IServiceCollection services)
    {
        services.AddOptions<NotificationOptions>().BindConfiguration("Notifications")
            .Validate(options => options.IntervalSeconds is >= 1 and <= 300 && options.BatchSize is >= 1 and <= 100,
                "Notifications requires IntervalSeconds between 1–300 and BatchSize between 1–100.")
            .ValidateOnStart();
        services.AddSingleton<NotificationBackoff>();
        services.AddSingleton<NotificationOverdueScan>();
        services.AddScoped<NotificationInbox>();
        services.AddScoped<NotificationDelivery>();
        services.AddScoped<NotificationOverdue>();
        services.AddHostedService<NotificationScheduler>();
        return services;
    }
}

public sealed class NotificationOptions
{
    public bool Enabled { get; set; } = true;
    public int IntervalSeconds { get; set; } = 20;
    public int BatchSize { get; set; } = 60;
}

public sealed class NotificationBackoff(TimeProvider time)
{
    private readonly ConcurrentDictionary<long, DateTimeOffset> deferred = new();

    public long[] DeferredIds()
    {
        var now = time.GetUtcNow();
        foreach (var entry in deferred)
            if (entry.Value <= now) deferred.TryRemove(entry);
        return deferred.Keys.ToArray();
    }

    public void Defer(long id)
    {
        if (deferred.Count < 4096)
            deferred[id] = time.GetUtcNow().AddSeconds(Random.Shared.Next(35, 75));
    }
}

internal sealed class NotificationScheduler(IServiceScopeFactory scopes, IOptions<NotificationOptions> options, TimeProvider time,
    ILogger<NotificationScheduler> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        var intervalSeconds = options.Value.IntervalSeconds;
        var delay = TimeSpan.FromSeconds(intervalSeconds);
        var nextBacklogReport = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(delay, stoppingToken);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                budget.CancelAfter(TimeSpan.FromSeconds(15));
                await using var scope = scopes.CreateAsyncScope();
                var elapsed = System.Diagnostics.Stopwatch.StartNew();
                var delivery = scope.ServiceProvider.GetRequiredService<NotificationDelivery>();
                var batch = await delivery.RunOneBatchAsync(options.Value.BatchSize, budget.Token);
                log.LogDebug("Notification cycle in {ElapsedMs} ms: pending sample {Pending}, age {Oldest}, " +
                    "dispatched {Dispatched}, skipped {Skipped}, quarantined {Quarantined}, deferred {Failed}, " +
                    "overdue {Overdue}", elapsed.ElapsedMilliseconds, batch.PendingSample, batch.OldestPendingAge,
                    batch.Dispatched, batch.SkippedRecipients, batch.Quarantined, batch.Failed, batch.OverdueCreated);
                var finished = time.GetUtcNow();
                if (finished >= nextBacklogReport)
                {
                    var backlog = await delivery.ReadBacklogAsync(budget.Token);
                    log.LogInformation("Notification backlog: pending {Count}, oldest age {Oldest}, last successful cycle {Finished}",
                        backlog.Count, backlog.OldestAge, finished);
                    nextBacklogReport = finished.AddMinutes(5);
                }
                delay = TimeSpan.FromSeconds(intervalSeconds);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception error)
            {
                var root = error.GetBaseException();
                log.LogWarning("Notification cycle deferred ({ErrorType}, {SqlState})", root.GetType().Name,
                    (root as Npgsql.NpgsqlException)?.SqlState);
                delay = TimeSpan.FromSeconds(Math.Min(120, delay.TotalSeconds * 2) + Random.Shared.Next(1, 5));
            }
        }
    }
}
