using Mars.Library.Model;
using Microsoft.EntityFrameworkCore;

namespace Mars.Library;

public sealed partial class MarsDbContext
{
    private static void ConfigureInfrastructure(ModelBuilder model)
    {
        var history = model.Entity<WorkEvent>().ToTable("work_events");
        history.HasOne<RepairRequest>().WithMany(row => row.Events).HasForeignKey(row => row.RepairRequestId);
        history.HasOne<Equipment>().WithMany().HasForeignKey(row => row.EquipmentId);
        history.HasOne<MaintenanceTask>().WithMany().HasForeignKey(row => row.MaintenanceTaskId);
        history.HasOne<WorkEvent>().WithMany().HasForeignKey(row => row.RelatedEventId);
        history.HasOne<Employee>().WithMany().HasForeignKey(row => row.ActorId);
        history.HasOne<Employee>().WithMany().HasForeignKey(row => row.SubjectUserId);
        RequiredText(history, row => row.Kind, "kind", 1, 64);
        history.Property(row => row.ActorName).HasMaxLength(150);
        history.Property(row => row.Reason).HasMaxLength(2000);
        history.Property(row => row.OperationName).HasMaxLength(64);
        history.Property(row => row.OccurredAt).HasDefaultValueSql("statement_timestamp()");
        history.Property(row => row.CorrelationId).HasDefaultValueSql("gen_random_uuid()");
        history.Property<string>("DbTransaction").HasDefaultValueSql("pg_current_xact_id()::text");
        history.HasIndex(row => new { row.RepairRequestId, row.OccurredAt, row.Id });
        history.HasIndex(row => new { row.EquipmentId, row.OccurredAt, row.Id });
        history.HasIndex(row => new { row.MaintenanceTaskId, row.OccurredAt, row.Id });
        history.HasIndex(row => new { row.RepairRequestId, row.EpisodeOrdinal, row.Kind }).IsUnique().HasFilter(
            "kind IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance')");
        history.HasIndex(row => new { row.RepairRequestId, row.EpisodeOrdinal, row.SubjectUserId }).IsUnique()
            .HasFilter("kind = 'Participant'");
        history.HasIndex(row => row.RelatedEventId).IsUnique().HasFilter("kind = 'WaitingFinished'");
        history.HasIndex(row => new { row.ActorId, row.OperationName, row.ClientKey }).IsUnique()
            .HasFilter("kind = 'Command'");
        history.HasIndex(row => row.RepairRequestId).IsUnique()
            .HasFilter("kind = 'Created' AND repair_request_id IS NOT NULL");
        history.HasIndex(row => row.OccurredAt).HasFilter("kind = 'Command'");
        Check(history, "parent", """
            (kind = 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 0)
            OR (kind <> 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 1)
            """);
        Check(history, "command", """
            (kind <> 'Command' AND num_nonnulls(operation_name, client_key, payload_hash) = 0)
            OR (kind = 'Command' AND actor_id IS NOT NULL AND coalesce(char_length(btrim(operation_name)), 0) > 0
                AND client_key IS NOT NULL AND client_key <> '00000000-0000-0000-0000-000000000000'
                AND payload_hash IS NOT NULL AND octet_length(payload_hash) = 32 AND new_values IS NOT NULL)
            """);
        Check(history, "episode", """
            (episode_ordinal IS NULL OR (repair_request_id IS NOT NULL AND episode_ordinal > 0))
            AND (kind NOT IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance', 'Participant',
                'WaitingStarted', 'WaitingFinished') OR episode_ordinal IS NOT NULL)
            AND (kind <> 'Participant' OR subject_user_id IS NOT NULL)
            """);
        Check(history, "json", """
            (previous_values IS NULL OR jsonb_typeof(previous_values) = 'object')
            AND (new_values IS NULL OR jsonb_typeof(new_values) = 'object')
            AND (details IS NULL OR jsonb_typeof(details) = 'object')
            """);

        var file = model.Entity<Attachment>().ToTable("attachments");
        file.Property(row => row.Id).ValueGeneratedNever();
        file.Property(row => row.UploadedAt).HasDefaultValueSql("statement_timestamp()");
        file.Property(row => row.State).HasDefaultValue(FileState.Ready).HasSentinel(FileState.Ready);
        file.Property(row => row.MediaType).HasMaxLength(32);
        file.Property(row => row.HiddenReason).HasMaxLength(2000);
        file.Property(row => row.DocumentTitle).HasMaxLength(200);
        file.Property(row => row.DocumentRevision).HasMaxLength(80);
        file.HasOne<Employee>().WithMany().HasForeignKey(row => row.UploadedById);
        file.HasOne<Employee>().WithMany().HasForeignKey(row => row.HiddenById);
        file.HasOne<RepairRequest>().WithMany().HasForeignKey(row => row.RepairRequestId);
        file.HasOne<MaintenanceTask>().WithMany().HasForeignKey(row => row.MaintenanceTaskId);
        file.HasOne<WorkEvent>().WithMany().HasForeignKey(row => row.WorkEventId);
        file.HasOne<Equipment>().WithMany().HasForeignKey(row => row.EquipmentId);
        file.HasOne<EquipmentSource>().WithMany().HasForeignKey(row => row.EquipmentSourceId);
        file.HasOne<EquipmentSource>().WithMany().HasForeignKey(row => new { row.EquipmentId, row.ConfirmationSourceId })
            .HasPrincipalKey(row => new { row.EquipmentId, row.Id });
        file.HasIndex(row => row.EquipmentSourceId).IsUnique();
        file.HasIndex(row => row.UploadedAt).HasFilter("state = 'Temporary'");
        file.HasIndex(row => new { row.EquipmentId, row.DocumentKind }).IsUnique()
            .HasFilter("replaced_at IS NULL AND document_kind IN ('Passport', 'Photo')");
        RequiredText(file, row => row.OriginalName, "original_name", 1, 180);
        Code(file, row => row.State, "state");
        Code(file, row => row.DocumentKind, "document_kind");
        Check(file, "size", "size_bytes BETWEEN 1 AND 20971520");
        Check(file, "media_type", "media_type IN ('application/pdf', 'image/jpeg', 'image/png')");
        Check(file, "sha256", "octet_length(sha256) = 32");
        Check(file, "parent", """
            num_nonnulls(repair_request_id, maintenance_task_id, work_event_id, equipment_source_id, equipment_id)
                = CASE WHEN state = 'Temporary' THEN 0 ELSE 1 END
            """);
        Check(file, "document", """
            (equipment_id IS NULL AND num_nonnulls(document_kind, document_title, document_revision,
                replaced_at, confirmation_source_id) = 0)
            OR (equipment_id IS NOT NULL AND document_kind IS NOT NULL
                AND coalesce(char_length(btrim(document_title)), 0) >= 3
                AND coalesce(char_length(btrim(document_revision)), 0) >= 1
                AND (document_kind <> 'Photo' OR confirmation_source_id IS NOT NULL))
            """);
        Check(file, "hidden", """
            (state <> 'Hidden' AND num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)
            OR (state = 'Hidden' AND hidden_at IS NOT NULL AND hidden_at >= uploaded_at
                AND hidden_by_id IS NOT NULL AND coalesce(char_length(btrim(hidden_reason)), 0) > 0)
            """);

        var audit = model.Entity<AuditEvent>().ToTable("audit_events");
        audit.HasOne<Employee>().WithMany().HasForeignKey(row => row.ActorId);
        audit.Property(row => row.OccurredAt).HasDefaultValueSql("statement_timestamp()");
        audit.Property(row => row.CorrelationId).HasDefaultValueSql("gen_random_uuid()");
        audit.Property(row => row.ActorName).HasMaxLength(150);
        audit.Property(row => row.ObjectId).HasMaxLength(100);
        RequiredText(audit, row => row.ObjectType, "object_type", 1, 64);
        RequiredText(audit, row => row.Action, "action", 1, 64);
        RequiredText(audit, row => row.Outcome, "outcome", 1, 32);
        audit.HasIndex(row => row.OccurredAt);
        audit.HasIndex(row => row.CorrelationId);
        audit.HasIndex(row => new { row.ObjectType, row.ObjectId, row.OccurredAt });
        Check(audit, "actor", "actor_id IS NULL OR coalesce(char_length(btrim(actor_name)), 0) >= 3");

        var notification = model.Entity<Notification>().ToTable("notifications");
        notification.HasOne<Employee>().WithMany().HasForeignKey(row => row.RecipientId);
        notification.HasOne<RepairRequest>().WithMany().HasForeignKey(row => row.RepairRequestId);
        notification.HasOne<MaintenanceTask>().WithMany().HasForeignKey(row => row.MaintenanceTaskId);
        notification.Property(row => row.CreatedAt).HasDefaultValueSql("statement_timestamp()");
        RequiredText(notification, row => row.Message, "message", 1, 500);
        RequiredText(notification, row => row.EventKey, "event_key", 1, 180);
        RequiredText(notification, row => row.Kind, "kind", 1, 64);
        notification.HasIndex(row => new { row.RecipientId, row.EventKey }).IsUnique();
        notification.HasIndex(row => new { row.RecipientId, row.CreatedAt, row.Id });
        notification.HasIndex(row => row.RecipientId).HasFilter("read_at IS NULL");
        Check(notification, "parent", "num_nonnulls(repair_request_id, maintenance_task_id) = 1");
        Check(notification, "read_at", "read_at >= created_at");
    }
}
