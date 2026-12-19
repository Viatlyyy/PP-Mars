using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;

namespace Mars.Library;

public sealed partial class MarsDbContext
{
    private static void ConfigureRepairs(ModelBuilder model)
    {
        var request = model.Entity<RepairRequest>().ToTable("repair_requests");
        request.Property(x => x.Number).HasMaxLength(22).HasComputedColumnSql(
            "'МР-' || lpad(id::text, greatest(6, length(id::text)), '0')", stored: true);
        request.HasIndex(x => x.Number).IsUnique();
        request.Property(x => x.CreatedAt).HasDefaultValueSql("statement_timestamp()");
        request.Property(x => x.Version).IsRowVersion();
        request.Property(x => x.DeadlineRevision).HasDefaultValue(0).ValueGeneratedOnAddOrUpdate();
        request.Property(x => x.ReopenCount).HasDefaultValue(0).ValueGeneratedOnAddOrUpdate();
        RequiredText(request, x => x.Subject, "subject", 5, 150);
        RequiredText(request, x => x.Description, "description", 20, 5000);
        RequiredText(request, x => x.EquipmentName, "equipment_name", 3, 150);
        RequiredText(request, x => x.InventoryNumber, "inventory_number", 2, 32);
        request.Property(x => x.CategoryNotes).HasMaxLength(2000);
        request.Property(x => x.DistinctFaultReason).HasMaxLength(1000);
        Code(request, x => x.Status, "status");
        Code(request, x => x.Priority, "priority");
        request.Property(x => x.Status).HasDefaultValue(RepairStatus.New);
        request.Property(x => x.Priority).HasDefaultValue(RepairPriority.Medium);
        request.HasOne<Equipment>().WithMany().HasForeignKey(x => x.EquipmentId);
        request.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        request.HasOne<Employee>().WithMany().HasForeignKey(x => x.AuthorId);
        request.HasOne<Employee>().WithMany().HasForeignKey(x => x.AssigneeId);
        request.HasOne<Employee>().WithMany().HasForeignKey(x => x.CategoryConfirmedById);
        request.HasOne<FaultCategory>().WithMany().HasForeignKey(x => x.FaultCategoryId);
        request.HasOne<RepairRequest>().WithMany().HasForeignKey(x => x.RelatedRequestId);
        request.HasIndex(x => new { x.CreatedAt, x.Id });
        request.HasIndex(x => new { x.SiteId, x.Status, x.CreatedAt, x.Id });
        request.HasIndex(x => new { x.AssigneeId, x.Status });
        request.HasIndex(x => new { x.EquipmentId, x.Status, x.CreatedAt, x.Id });
        request.HasIndex(x => new { x.EquipmentId, x.FaultCategoryId, x.Status });
        request.HasIndex(x => x.DeadlineAt).HasFilter("status IN ('New', 'InProgress', 'Waiting')");
        Check(request, "active_fields", """
            status NOT IN ('InProgress', 'Waiting', 'Completed', 'Closed') OR
            (assignee_id IS NOT NULL AND deadline_at IS NOT NULL
                AND fault_category_id IS NOT NULL AND category_confirmed_by_id IS NOT NULL)
            """);
        Check(request, "counters", "deadline_revision >= 0 AND reopen_count >= 0");
        Check(request, "related_request", "related_request_id <> id");
        Check(request, "deadline", "deadline_at > created_at");
        Check(request, "confirmed_category", "category_confirmed_by_id IS NULL OR fault_category_id IS NOT NULL");
    }
}
