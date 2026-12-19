using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;

namespace Mars.Library;

public sealed partial class MarsDbContext
{
    private static void ConfigureMaintenance(ModelBuilder model)
    {
        var template = model.Entity<MaintenanceTemplate>().ToTable("maintenance_templates");
        template.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        RequiredText(template, x => x.Name, "name", 3, 150);
        template.Property(x => x.EquipmentType).HasMaxLength(100);
        template.Property(x => x.IsActive).HasDefaultValue(true);
        template.HasIndex(x => new { x.SiteId, x.Name }).IsUnique();

        ConfigureChecklist(template.Property(row => row.Checklist));
        Check(template, "checklist", "jsonb_typeof(checklist) = 'array'");

        var task = model.Entity<MaintenanceTask>().ToTable("maintenance_tasks");
        task.HasOne<Equipment>().WithMany().HasForeignKey(x => x.EquipmentId);
        task.HasOne<Site>().WithMany().HasForeignKey(x => x.SiteId);
        task.HasOne<MaintenanceTemplate>().WithMany().HasForeignKey(x => x.TemplateId);
        task.HasOne<MaintenanceTask>().WithMany().HasForeignKey(x => x.RelatedTaskId);
        task.HasOne<Employee>().WithMany().HasForeignKey(x => x.CreatedById);
        task.HasOne<Employee>().WithMany().HasForeignKey(x => x.AssigneeId);
        task.HasOne<Employee>().WithMany().HasForeignKey(x => x.VoidedById);
        task.Property(x => x.Version).IsRowVersion();
        task.Property(x => x.CreatedAt).HasDefaultValueSql("statement_timestamp()");
        task.Property(x => x.StartedAt).ValueGeneratedOnAddOrUpdate();
        task.Property(x => x.FinishedAt).ValueGeneratedOnAddOrUpdate();
        task.Property(x => x.PlannedMinutes).HasDefaultValue(60);
        task.Property(x => x.PlannedEndAt).HasComputedColumnSql("""
            ((planned_start_at AT TIME ZONE 'UTC') + planned_minutes * interval '1 minute') AT TIME ZONE 'UTC'
            """, stored: true);
        task.Property(x => x.Notes).HasMaxLength(2000);
        task.Property(x => x.VoidReason).HasMaxLength(2000);
        task.Property(x => x.CompletionNotes).HasMaxLength(2000);
        RequiredText(task, x => x.Title, "title", 5, 150);
        Code(task, x => x.Status, "status");
        task.Property(x => x.Status).HasDefaultValue(MaintenanceStatus.Scheduled);
        task.HasIndex(x => new { x.SiteId, x.PlannedStartAt, x.Id }).HasFilter("voided_at IS NULL");
        task.HasIndex(x => new { x.EquipmentId, x.PlannedStartAt, x.Id });
        task.HasIndex(x => new { x.AssigneeId, x.Status });
        task.HasIndex(x => x.PlannedEndAt).HasFilter("voided_at IS NULL AND status IN ('Scheduled', 'InProgress')");
        Check(task, "duration", "planned_minutes BETWEEN 15 AND 1440");
        Check(task, "related_task", "related_task_id <> id");
        Check(task, "actual_dates", """
            (started_at IS NULL OR started_at >= created_at)
            AND (finished_at IS NULL OR finished_at >= greatest(created_at, started_at))
            """);
        Check(task, "completion", """
            (status = 'Scheduled' AND started_at IS NULL AND finished_at IS NULL AND completion_notes IS NULL)
            OR (status = 'InProgress' AND started_at IS NOT NULL AND finished_at IS NULL
                AND assignee_id IS NOT NULL AND completion_notes IS NULL)
            OR (status = 'Completed' AND started_at IS NOT NULL AND finished_at IS NOT NULL
                AND assignee_id IS NOT NULL AND coalesce(char_length(btrim(completion_notes)), 0) > 0)
            OR (status = 'Cancelled' AND finished_at IS NOT NULL AND completion_notes IS NULL)
            """);
        Check(task, "void", """
            num_nonnulls(voided_at, voided_by_id, void_reason) IN (0, 3)
            AND (voided_at IS NULL OR (voided_at >= created_at AND char_length(btrim(void_reason)) > 0))
            """);
        ConfigureChecklist(task.Property(row => row.Checklist));
        Check(task, "checklist", "jsonb_typeof(checklist) = 'array'");
    }

    private static void ConfigureChecklist(
        Microsoft.EntityFrameworkCore.Metadata.Builders.PropertyBuilder<System.Text.Json.JsonElement> property) =>
        property.HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
}
