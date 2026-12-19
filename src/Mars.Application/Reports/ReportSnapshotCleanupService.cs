namespace Mars.Application.Reports;

internal sealed class ReportSnapshotCleanupService(ReportSnapshotStore store, TimeProvider time) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), time);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            store.SweepExpired();
    }
}
