using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.Configuration;

namespace Mars.Library;

public sealed class MarsDesignTimeContextFactory : IDesignTimeDbContextFactory<MarsDbContext>
{
    public MarsDbContext CreateDbContext(string[] args)
    {
        var configuration = new ConfigurationBuilder()
            .AddUserSecrets<MarsDesignTimeContextFactory>(optional: true)
            .AddEnvironmentVariables()
            .Build();
        var connection = configuration.GetConnectionString("Mars")
            ?? "Host=127.0.0.1;Port=1;Database=mars_unconfigured;Username=mars;Timeout=2";
        var options = new DbContextOptionsBuilder<MarsDbContext>();
        MarsDataRegistration.Configure(options, connection);
        return new MarsDbContext(options.Options);
    }
}
