using System.Text.RegularExpressions;
using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Mars.Library;

public sealed partial class MarsDbContext(DbContextOptions<MarsDbContext> options)
    : IdentityDbContext<Employee, IdentityRole<long>, long>(options)
{
    public const string Schema = "mars";

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<UserSite> UserSites => Set<UserSite>();
    public DbSet<Equipment> Equipment => Set<Equipment>();
    public DbSet<EquipmentSource> EquipmentSources => Set<EquipmentSource>();
    public DbSet<FaultCategory> FaultCategories => Set<FaultCategory>();
    public DbSet<RepairRequest> RepairRequests => Set<RepairRequest>();
    public DbSet<MaintenanceTask> MaintenanceTasks => Set<MaintenanceTask>();
    public DbSet<MaintenanceTemplate> MaintenanceTemplates => Set<MaintenanceTemplate>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<WorkEvent> WorkEvents => Set<WorkEvent>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);
        model.HasDefaultSchema(Schema);

        ConfigureAccounts(model);
        ConfigureEquipment(model);
        ConfigureRepairs(model);
        ConfigureMaintenance(model);
        ConfigureInfrastructure(model);

        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
                property.SetColumnName(SnakeCaseBoundary().Replace(property.Name, "_$1").ToLowerInvariant());

            foreach (var foreignKey in entity.GetForeignKeys())
                foreignKey.DeleteBehavior = DeleteBehavior.Restrict;
        }

        model.Entity<Employee>().Property(x => x.Version).HasColumnName("xmin");
        model.Entity<Equipment>().Property(x => x.Version).HasColumnName("xmin");
        model.Entity<RepairRequest>().Property(x => x.Version).HasColumnName("xmin");
        model.Entity<MaintenanceTask>().Property(x => x.Version).HasColumnName("xmin");
    }

    [GeneratedRegex("(?<!^)([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex SnakeCaseBoundary();

    private static void Check<TEntity>(EntityTypeBuilder<TEntity> row, string name, string sql)
        where TEntity : class =>
        row.ToTable(table => table.HasCheckConstraint($"ck_{row.Metadata.GetTableName()}_{name}", sql.ReplaceLineEndings("\n")));

    private static void RequiredText<TEntity>(EntityTypeBuilder<TEntity> row,
        System.Linq.Expressions.Expression<Func<TEntity, string>> property, string column, int min, int max)
        where TEntity : class
    {
        row.Property(property).HasMaxLength(max);
        Check(row, column, $"char_length(btrim({column})) BETWEEN {min} AND {max}");
    }

    private static void Code<TEntity, TValue>(EntityTypeBuilder<TEntity> row,
        System.Linq.Expressions.Expression<Func<TEntity, TValue>> property, string column)
        where TEntity : class
    {
        var type = Nullable.GetUnderlyingType(typeof(TValue)) ?? typeof(TValue);
        var names = Enum.GetNames(type);
        row.Property(property).HasConversion<string>().HasMaxLength(names.Max(name => name.Length));
        Check(row, column, $"{column} IN ({string.Join(", ", names.Select(name => $"'{name}'"))})");
    }
}
