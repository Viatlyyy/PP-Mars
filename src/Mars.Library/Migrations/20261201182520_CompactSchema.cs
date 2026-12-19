using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Mars.Library.Migrations
{
    public partial class CompactSchema : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            MigrationSql.Apply(migrationBuilder, "10-compact-prepare");

            migrationBuilder.DropForeignKey(
                name: "FK_notifications_notification_outbox_outbox_id",
                schema: "mars",
                table: "notifications");

            migrationBuilder.DropIndex(
                name: "IX_notifications_outbox_id",
                schema: "mars",
                table: "notifications");

            migrationBuilder.DropIndex(
                name: "IX_notifications_recipient_id_outbox_id",
                schema: "mars",
                table: "notifications");

            migrationBuilder.AddColumn<string>(
                name: "event_key",
                schema: "mars",
                table: "notifications",
                type: "character varying(180)",
                maxLength: 180,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "kind",
                schema: "mars",
                table: "notifications",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "maintenance_task_id",
                schema: "mars",
                table: "notifications",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "repair_request_id",
                schema: "mars",
                table: "notifications",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<JsonElement>(
                name: "checklist",
                schema: "mars",
                table: "maintenance_templates",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.AddColumn<JsonElement>(
                name: "checklist",
                schema: "mars",
                table: "maintenance_tasks",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            migrationBuilder.CreateTable(
                name: "work_events",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    equipment_id = table.Column<long>(type: "bigint", nullable: true),
                    repair_request_id = table.Column<long>(type: "bigint", nullable: true),
                    maintenance_task_id = table.Column<long>(type: "bigint", nullable: true),
                    episode_ordinal = table.Column<int>(type: "integer", nullable: true),
                    related_event_id = table.Column<long>(type: "bigint", nullable: true),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<long>(type: "bigint", nullable: true),
                    actor_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    subject_user_id = table.Column<long>(type: "bigint", nullable: true),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    previous_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    new_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    details = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    operation_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    client_key = table.Column<Guid>(type: "uuid", nullable: true),
                    payload_hash = table.Column<byte[]>(type: "bytea", nullable: true),
                    db_transaction = table.Column<string>(type: "text", nullable: true, defaultValueSql: "pg_current_xact_id()::text")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_events", x => x.id);
                    table.CheckConstraint("ck_work_events_command", "(kind <> 'Command' AND num_nonnulls(operation_name, client_key, payload_hash) = 0)\nOR (kind = 'Command' AND actor_id IS NOT NULL AND coalesce(char_length(btrim(operation_name)), 0) > 0\n    AND client_key IS NOT NULL AND client_key <> '00000000-0000-0000-0000-000000000000'\n    AND payload_hash IS NOT NULL AND octet_length(payload_hash) = 32 AND new_values IS NOT NULL)");
                    table.CheckConstraint("ck_work_events_episode", "(episode_ordinal IS NULL OR (repair_request_id IS NOT NULL AND episode_ordinal > 0))\nAND (kind NOT IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance', 'Participant',\n    'WaitingStarted', 'WaitingFinished') OR episode_ordinal IS NOT NULL)\nAND (kind <> 'Participant' OR subject_user_id IS NOT NULL)");
                    table.CheckConstraint("ck_work_events_json", "(previous_values IS NULL OR jsonb_typeof(previous_values) = 'object')\nAND (new_values IS NULL OR jsonb_typeof(new_values) = 'object')\nAND (details IS NULL OR jsonb_typeof(details) = 'object')");
                    table.CheckConstraint("ck_work_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                    table.CheckConstraint("ck_work_events_parent", "(kind = 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 0)\nOR (kind <> 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 1)");
                    table.ForeignKey(
                        name: "FK_work_events_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_work_events_maintenance_tasks_maintenance_task_id",
                        column: x => x.maintenance_task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_work_events_repair_requests_repair_request_id",
                        column: x => x.repair_request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_work_events_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_work_events_users_subject_user_id",
                        column: x => x.subject_user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_work_events_work_events_related_event_id",
                        column: x => x.related_event_id,
                        principalSchema: "mars",
                        principalTable: "work_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "attachments",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    original_name = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    media_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    sha256 = table.Column<byte[]>(type: "bytea", nullable: false),
                    uploaded_by_id = table.Column<long>(type: "bigint", nullable: false),
                    uploaded_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    state = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false, defaultValue: "Ready"),
                    hidden_by_id = table.Column<long>(type: "bigint", nullable: true),
                    hidden_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    hidden_reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    repair_request_id = table.Column<long>(type: "bigint", nullable: true),
                    maintenance_task_id = table.Column<long>(type: "bigint", nullable: true),
                    work_event_id = table.Column<long>(type: "bigint", nullable: true),
                    equipment_source_id = table.Column<long>(type: "bigint", nullable: true),
                    equipment_id = table.Column<long>(type: "bigint", nullable: true),
                    document_kind = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: true),
                    document_title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    document_revision = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    replaced_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    confirmation_source_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachments", x => x.id);
                    table.CheckConstraint("ck_attachments_document", "(equipment_id IS NULL AND num_nonnulls(document_kind, document_title, document_revision,\n    replaced_at, confirmation_source_id) = 0)\nOR (equipment_id IS NOT NULL AND document_kind IS NOT NULL\n    AND coalesce(char_length(btrim(document_title)), 0) >= 3\n    AND coalesce(char_length(btrim(document_revision)), 0) >= 1\n    AND (document_kind <> 'Photo' OR confirmation_source_id IS NOT NULL))");
                    table.CheckConstraint("ck_attachments_document_kind", "document_kind IN ('Passport', 'Instruction', 'Act', 'Other', 'Photo')");
                    table.CheckConstraint("ck_attachments_hidden", "(state <> 'Hidden' AND num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)\nOR (state = 'Hidden' AND hidden_at IS NOT NULL AND hidden_at >= uploaded_at\n    AND hidden_by_id IS NOT NULL AND coalesce(char_length(btrim(hidden_reason)), 0) > 0)");
                    table.CheckConstraint("ck_attachments_media_type", "media_type IN ('application/pdf', 'image/jpeg', 'image/png')");
                    table.CheckConstraint("ck_attachments_original_name", "char_length(btrim(original_name)) BETWEEN 1 AND 180");
                    table.CheckConstraint("ck_attachments_parent", "num_nonnulls(repair_request_id, maintenance_task_id, work_event_id, equipment_source_id, equipment_id)\n    = CASE WHEN state = 'Temporary' THEN 0 ELSE 1 END");
                    table.CheckConstraint("ck_attachments_sha256", "octet_length(sha256) = 32");
                    table.CheckConstraint("ck_attachments_size", "size_bytes BETWEEN 1 AND 20971520");
                    table.CheckConstraint("ck_attachments_state", "state IN ('Temporary', 'Ready', 'Hidden')");
                    table.ForeignKey(
                        name: "FK_attachments_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_equipment_sources_equipment_id_confirmation_sou~",
                        columns: x => new { x.equipment_id, x.confirmation_source_id },
                        principalSchema: "mars",
                        principalTable: "equipment_sources",
                        principalColumns: new[] { "equipment_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_equipment_sources_equipment_source_id",
                        column: x => x.equipment_source_id,
                        principalSchema: "mars",
                        principalTable: "equipment_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_maintenance_tasks_maintenance_task_id",
                        column: x => x.maintenance_task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_repair_requests_repair_request_id",
                        column: x => x.repair_request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_users_hidden_by_id",
                        column: x => x.hidden_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_users_uploaded_by_id",
                        column: x => x.uploaded_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachments_work_events_work_event_id",
                        column: x => x.work_event_id,
                        principalSchema: "mars",
                        principalTable: "work_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            MigrationSql.Apply(migrationBuilder, "11-compact-copy");

            migrationBuilder.DropTable(
                name: "acceptances",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "attachment_links",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "episode_participants",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "equipment_events",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "maintenance_items",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "maintenance_template_items",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "notification_outbox",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "operation_keys",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "report_snapshots",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "request_deadlines",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "request_events",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "waiting_intervals",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "equipment_documents",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "maintenance_events",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "repair_results",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "request_comments",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "stored_files",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "repair_episodes",
                schema: "mars");

            migrationBuilder.DropColumn(
                name: "outbox_id",
                schema: "mars",
                table: "notifications");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_maintenance_task_id",
                schema: "mars",
                table: "notifications",
                column: "maintenance_task_id");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_recipient_id_event_key",
                schema: "mars",
                table: "notifications",
                columns: new[] { "recipient_id", "event_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notifications_repair_request_id",
                schema: "mars",
                table: "notifications",
                column: "repair_request_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notifications_event_key",
                schema: "mars",
                table: "notifications",
                sql: "char_length(btrim(event_key)) BETWEEN 1 AND 180");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notifications_kind",
                schema: "mars",
                table: "notifications",
                sql: "char_length(btrim(kind)) BETWEEN 1 AND 64");

            migrationBuilder.AddCheckConstraint(
                name: "ck_notifications_parent",
                schema: "mars",
                table: "notifications",
                sql: "num_nonnulls(repair_request_id, maintenance_task_id) = 1");

            migrationBuilder.AddCheckConstraint(
                name: "ck_maintenance_templates_checklist",
                schema: "mars",
                table: "maintenance_templates",
                sql: "jsonb_typeof(checklist) = 'array'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_maintenance_tasks_checklist",
                schema: "mars",
                table: "maintenance_tasks",
                sql: "jsonb_typeof(checklist) = 'array'");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_equipment_id_confirmation_source_id",
                schema: "mars",
                table: "attachments",
                columns: new[] { "equipment_id", "confirmation_source_id" });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_equipment_id_document_kind",
                schema: "mars",
                table: "attachments",
                columns: new[] { "equipment_id", "document_kind" },
                unique: true,
                filter: "replaced_at IS NULL AND document_kind IN ('Passport', 'Photo')");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_equipment_source_id",
                schema: "mars",
                table: "attachments",
                column: "equipment_source_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attachments_hidden_by_id",
                schema: "mars",
                table: "attachments",
                column: "hidden_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_maintenance_task_id",
                schema: "mars",
                table: "attachments",
                column: "maintenance_task_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_repair_request_id",
                schema: "mars",
                table: "attachments",
                column: "repair_request_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_uploaded_at",
                schema: "mars",
                table: "attachments",
                column: "uploaded_at",
                filter: "state = 'Temporary'");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_uploaded_by_id",
                schema: "mars",
                table: "attachments",
                column: "uploaded_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_work_event_id",
                schema: "mars",
                table: "attachments",
                column: "work_event_id");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_actor_id_operation_name_client_key",
                schema: "mars",
                table: "work_events",
                columns: new[] { "actor_id", "operation_name", "client_key" },
                unique: true,
                filter: "kind = 'Command'");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_equipment_id_occurred_at_id",
                schema: "mars",
                table: "work_events",
                columns: new[] { "equipment_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_work_events_maintenance_task_id_occurred_at_id",
                schema: "mars",
                table: "work_events",
                columns: new[] { "maintenance_task_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_work_events_occurred_at",
                schema: "mars",
                table: "work_events",
                column: "occurred_at",
                filter: "kind = 'Command'");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_related_event_id",
                schema: "mars",
                table: "work_events",
                column: "related_event_id",
                unique: true,
                filter: "kind = 'WaitingFinished'");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_repair_request_id",
                schema: "mars",
                table: "work_events",
                column: "repair_request_id",
                unique: true,
                filter: "kind = 'Created' AND repair_request_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_repair_request_id_episode_ordinal_kind",
                schema: "mars",
                table: "work_events",
                columns: new[] { "repair_request_id", "episode_ordinal", "kind" },
                unique: true,
                filter: "kind IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance')");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_repair_request_id_episode_ordinal_subject_user_~",
                schema: "mars",
                table: "work_events",
                columns: new[] { "repair_request_id", "episode_ordinal", "subject_user_id" },
                unique: true,
                filter: "kind = 'Participant'");

            migrationBuilder.CreateIndex(
                name: "IX_work_events_repair_request_id_occurred_at_id",
                schema: "mars",
                table: "work_events",
                columns: new[] { "repair_request_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_work_events_subject_user_id",
                schema: "mars",
                table: "work_events",
                column: "subject_user_id");

            migrationBuilder.AddForeignKey(
                name: "FK_notifications_maintenance_tasks_maintenance_task_id",
                schema: "mars",
                table: "notifications",
                column: "maintenance_task_id",
                principalSchema: "mars",
                principalTable: "maintenance_tasks",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "FK_notifications_repair_requests_repair_request_id",
                schema: "mars",
                table: "notifications",
                column: "repair_request_id",
                principalSchema: "mars",
                principalTable: "repair_requests",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            MigrationSql.Apply(migrationBuilder, "12-compact-retire", "13-compact-repairs",
                "14-compact-checklists-and-files", "15-compact-history");
        }

        protected override void Down(MigrationBuilder migrationBuilder) =>
            throw new NotSupportedException("Restore the backup made before compacting the database.");
    }
}
