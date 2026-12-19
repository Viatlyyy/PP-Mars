using Mars.Library.Model;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Mars.Library;

public sealed partial class MarsDbContext
{
    private static void ConfigureAccounts(ModelBuilder model)
    {
        var user = model.Entity<Employee>().ToTable("users");
        RequiredText(user, x => x.FullName, "full_name", 3, 150);
        user.Property(x => x.UserName).IsRequired().HasMaxLength(64);
        user.Property(x => x.NormalizedUserName).IsRequired().HasMaxLength(64);
        user.Property(x => x.IsActive).HasDefaultValue(true);
        user.Property(x => x.MustChangePassword).HasDefaultValue(true);
        user.Property(x => x.Version).IsRowVersion();
        Check(user, "login", """
            (user_name COLLATE "C") ~ '^[A-Za-z0-9._-]{3,64}$'
            AND normalized_user_name = upper(user_name COLLATE "C")
            """);

        var roles = model.Entity<IdentityRole<long>>().ToTable("roles");
        roles.Property(x => x.Name).IsRequired();
        roles.Property(x => x.NormalizedName).IsRequired();
        roles.HasData(
            Role(1, WorkRoles.SiteMaster),
            Role(2, WorkRoles.RepairCoordinator),
            Role(3, WorkRoles.Technician),
            Role(4, WorkRoles.Manager),
            Role(5, WorkRoles.Administrator));
        Check(roles, "fixed_code", """
            (id, name) IN ((1, 'SiteMaster'), (2, 'RepairCoordinator'), (3, 'Technician'),
                (4, 'Manager'), (5, 'Administrator')) AND normalized_name = upper(name COLLATE "C")
            """);

        var userRole = model.Entity<IdentityUserRole<long>>().ToTable("user_roles");
        userRole.HasIndex(x => x.UserId).IsUnique();
        model.Entity<IdentityUserClaim<long>>().ToTable("user_claims");
        model.Entity<IdentityRoleClaim<long>>().ToTable("role_claims");
        model.Entity<IdentityUserLogin<long>>().ToTable("user_logins");
        model.Entity<IdentityUserToken<long>>().ToTable("user_tokens");

        var sites = model.Entity<Site>().ToTable("sites");
        RequiredText(sites, x => x.Name, "name", 3, 100);
        RequiredText(sites, x => x.Code, "code", 2, 20);
        sites.HasIndex(x => x.Code).IsUnique();
        sites.Property(x => x.IsActive).HasDefaultValue(true);

        var scope = model.Entity<UserSite>().ToTable("user_sites");
        scope.HasKey(x => new { x.UserId, x.SiteId });
        scope.HasOne<Employee>().WithMany().HasForeignKey(x => x.UserId);
        scope.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);

        var categories = model.Entity<FaultCategory>().ToTable("fault_categories");
        RequiredText(categories, x => x.Code, "code", 2, 30);
        RequiredText(categories, x => x.Name, "name", 3, 100);
        categories.HasIndex(x => x.Code).IsUnique();
        categories.Property(x => x.IsActive).HasDefaultValue(true);
    }

    private static IdentityRole<long> Role(long id, string name) =>
        new() { Id = id, Name = name, NormalizedName = name.ToUpperInvariant(), ConcurrencyStamp = $"role-{id}" };

    private static void ConfigureEquipment(ModelBuilder model)
    {
        var machine = model.Entity<Equipment>().ToTable("equipment");
        RequiredText(machine, x => x.Name, "name", 3, 150);
        machine.Property(x => x.InventoryNumber).HasMaxLength(32);
        machine.Property(x => x.NormalizedInventoryNumber).HasComputedColumnSql("""
            upper(regexp_replace(inventory_number COLLATE pg_catalog."und-x-icu",
                '^[[:space:]]+|[[:space:]]+$', '', 'g'))
            """.ReplaceLineEndings("\n"), stored: true);
        machine.HasIndex(x => x.NormalizedInventoryNumber).IsUnique().HasFilter("normalized_inventory_number IS NOT NULL");
        machine.Property(x => x.Model).HasMaxLength(100);
        machine.Property(x => x.SerialNumber).HasMaxLength(100);
        machine.Property(x => x.Location).HasMaxLength(200);
        machine.Property(x => x.ConditionNotes).HasMaxLength(1000);
        machine.Property(x => x.Notes).HasMaxLength(3000);
        machine.Property(x => x.IsArchived).HasDefaultValue(false);
        machine.Property(x => x.Version).IsRowVersion();
        machine.Property(x => x.ReconfirmationRequiredAt).ValueGeneratedOnAddOrUpdate();
        machine.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        machine.HasOne<Employee>().WithMany().HasForeignKey(x => x.CustodianId);
        machine.HasIndex(x => new { x.SiteId, x.IsArchived, x.Name, x.Id });
        Code(machine, x => x.Mode, "mode");
        Code(machine, x => x.Condition, "condition");
        machine.Property(x => x.Mode).HasDefaultValue(EquipmentMode.Reference);
        Check(machine, "inventory_number", "normalized_inventory_number IS NULL OR char_length(normalized_inventory_number) >= 2");
        Check(machine, "working_fields", """
            mode <> 'Working' OR (inventory_number IS NOT NULL AND site_id IS NOT NULL AND condition IS NOT NULL)
            """);
        Check(machine, "condition_notes", """
            condition NOT IN ('Limited', 'Stopped') OR coalesce(char_length(btrim(condition_notes)), 0) >= 10
            """);

        var source = model.Entity<EquipmentSource>().ToTable("equipment_sources");
        source.HasAlternateKey(x => new { x.EquipmentId, x.Id });
        source.HasOne<Equipment>().WithMany(x => x.Sources).HasForeignKey(x => x.EquipmentId);
        source.HasOne<Employee>().WithMany().HasForeignKey(x => x.VerifiedById);
        Code(source, x => x.Kind, "kind");
        Code(source, x => x.Evidence, "evidence");
        RequiredText(source, x => x.Title, "title", 3, 250);
        RequiredText(source, x => x.Locator, "locator", 1, 300);
        source.Property(x => x.SourceUrl).HasMaxLength(2048);
        source.Property(x => x.VerificationNotes).HasMaxLength(2000);
        source.Property(x => x.VerifiedAt).HasDefaultValueSql("statement_timestamp()");
        Check(source, "url", "source_url IS NULL OR source_url ~ '^https?://[^[:space:]]+$'");
        Check(source, "confirmed_fields", "jsonb_typeof(confirmed_fields) = 'object' AND confirmed_fields <> '{}'::jsonb");
        Check(source, "procurement", "kind <> 'Procurement' OR evidence <> 'CurrentInstance'");
    }
}
