using Mars.Library;
using Microsoft.EntityFrameworkCore;

namespace Mars.Application.MaintenanceRegistry;

public static class MaintenancePlanningLock
{
    public static Task EnterAsync(MarsDbContext db, CancellationToken cancellation) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(9969, 9)", cancellation);
}
