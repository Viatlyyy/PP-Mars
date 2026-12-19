using Mars.Data.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Mars.Data;

public static class MarsDataRegistration
{
    public static IdentityBuilder AddMarsData(this IServiceCollection services, IConfiguration configuration)
    {
        var connection = configuration.GetConnectionString("Mars")
            ?? throw new InvalidOperationException("Set the ConnectionStrings:Mars configuration value.");

        services.AddDbContextFactory<MarsDbContext>(options => Configure(options, connection));
        services.AddSingleton<IdempotentCommands>();
        return services.AddIdentity<Employee, IdentityRole<long>>(options =>
        {
            options.User.AllowedUserNameCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._";
            options.SignIn.RequireConfirmedAccount = false;
            options.Password.RequiredLength = 12;
            options.Lockout.MaxFailedAccessAttempts = 5;
            options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        })
        .AddEntityFrameworkStores<MarsDbContext>()
        .AddDefaultTokenProviders();
    }

    internal static void Configure(DbContextOptionsBuilder options, string connection) =>
        options.UseNpgsql(connection, provider => provider
            .SetPostgresVersion(17, 0)
            .MigrationsHistoryTable("__ef_migrations_history", MarsDbContext.Schema));
}
