using Mars.Library;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.Files;

public sealed class PrivateFileCleanupService(
    PrivateFiles storage,
    IDbContextFactory<MarsDbContext> database,
    IConfiguration configuration,
    ILogger<PrivateFileCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("PrivateFiles:EnableCleanup", defaultValue: true))
            return;

        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var db = await database.CreateDbContextAsync(stoppingToken);
                var deleted = await storage.CleanupOnceAsync(db, stoppingToken);
                var spooled = storage.CleanupMultipartTemp(stoppingToken);
                if (deleted != 0 || spooled != 0)
                    logger.LogInformation("Private file cleanup removed {OrphanCount} orphan keys and {SpoolCount} multipart spool files.",
                        deleted, spooled);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogError("Private cleanup stopped without assurance of file state. It will retry ({ErrorType}).",
                    error.GetType().Name);
            }
        }
    }
}
