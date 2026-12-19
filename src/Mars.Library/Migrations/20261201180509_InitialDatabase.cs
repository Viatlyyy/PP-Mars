using System;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

#pragma warning disable CA1814

namespace Mars.Library.Migrations
{
    public partial class InitialDatabase : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "mars");

            migrationBuilder.CreateTable(
                name: "fault_categories",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_fault_categories", x => x.id);
                    table.CheckConstraint("ck_fault_categories_code", "char_length(btrim(code)) BETWEEN 2 AND 30");
                    table.CheckConstraint("ck_fault_categories_name", "char_length(btrim(name)) BETWEEN 3 AND 100");
                });

            migrationBuilder.CreateTable(
                name: "roles",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    normalized_name = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_roles", x => x.id);
                    table.CheckConstraint("ck_roles_fixed_code", "(id, name) IN ((1, 'SiteMaster'), (2, 'RepairCoordinator'), (3, 'Technician'),\n    (4, 'Manager'), (5, 'Administrator')) AND normalized_name = upper(name COLLATE \"C\")");
                });

            migrationBuilder.CreateTable(
                name: "sites",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sites", x => x.id);
                    table.CheckConstraint("ck_sites_code", "char_length(btrim(code)) BETWEEN 2 AND 20");
                    table.CheckConstraint("ck_sites_name", "char_length(btrim(name)) BETWEEN 3 AND 100");
                });

            migrationBuilder.CreateTable(
                name: "users",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    full_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    must_change_password = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    last_successful_login_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    user_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    normalized_user_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    normalized_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    email_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: true),
                    security_stamp = table.Column<string>(type: "text", nullable: true),
                    concurrency_stamp = table.Column<string>(type: "text", nullable: true),
                    phone_number = table.Column<string>(type: "text", nullable: true),
                    phone_number_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    two_factor_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    lockout_end = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    lockout_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    access_failed_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_users", x => x.id);
                    table.CheckConstraint("ck_users_full_name", "char_length(btrim(full_name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_users_login", "(user_name COLLATE \"C\") ~ '^[A-Za-z0-9._-]{3,64}$'\nAND normalized_user_name = upper(user_name COLLATE \"C\")");
                });

            migrationBuilder.CreateTable(
                name: "role_claims",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    role_id = table.Column<long>(type: "bigint", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_role_claims", x => x.id);
                    table.ForeignKey(
                        name: "FK_role_claims_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "mars",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_templates",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    site_id = table.Column<long>(type: "bigint", nullable: false),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    equipment_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    is_active = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_templates", x => x.id);
                    table.CheckConstraint("ck_maintenance_templates_name", "char_length(btrim(name)) BETWEEN 3 AND 150");
                    table.ForeignKey(
                        name: "FK_maintenance_templates_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "mars",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "audit_events",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    object_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    object_id = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    action = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<long>(type: "bigint", nullable: true),
                    actor_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    details = table.Column<JsonElement>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit_events", x => x.id);
                    table.CheckConstraint("ck_audit_events_action", "char_length(btrim(action)) BETWEEN 1 AND 64");
                    table.CheckConstraint("ck_audit_events_actor", "actor_id IS NULL OR coalesce(char_length(btrim(actor_name)), 0) >= 3");
                    table.CheckConstraint("ck_audit_events_object_type", "char_length(btrim(object_type)) BETWEEN 1 AND 64");
                    table.CheckConstraint("ck_audit_events_outcome", "char_length(btrim(outcome)) BETWEEN 1 AND 32");
                    table.ForeignKey(
                        name: "FK_audit_events_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "equipment",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    inventory_number = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    normalized_inventory_number = table.Column<string>(type: "text", nullable: true, computedColumnSql: "upper(regexp_replace(inventory_number COLLATE pg_catalog.\"und-x-icu\",\n    '^[[:space:]]+|[[:space:]]+$', '', 'g'))", stored: true),
                    model = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    serial_number = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    site_id = table.Column<long>(type: "bigint", nullable: true),
                    location = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    custodian_id = table.Column<long>(type: "bigint", nullable: true),
                    commissioned_on = table.Column<DateOnly>(type: "date", nullable: true),
                    condition = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: true),
                    condition_notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    notes = table.Column<string>(type: "character varying(3000)", maxLength: 3000, nullable: true),
                    is_archived = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                    mode = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: false, defaultValue: "Reference"),
                    reconfirmation_required_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_equipment", x => x.id);
                    table.CheckConstraint("ck_equipment_condition", "condition IN ('Operational', 'Limited', 'Stopped')");
                    table.CheckConstraint("ck_equipment_condition_notes", "condition NOT IN ('Limited', 'Stopped') OR coalesce(char_length(btrim(condition_notes)), 0) >= 10");
                    table.CheckConstraint("ck_equipment_inventory_number", "normalized_inventory_number IS NULL OR char_length(normalized_inventory_number) >= 2");
                    table.CheckConstraint("ck_equipment_mode", "mode IN ('Reference', 'Working')");
                    table.CheckConstraint("ck_equipment_name", "char_length(btrim(name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_equipment_working_fields", "mode <> 'Working' OR (inventory_number IS NOT NULL AND site_id IS NOT NULL AND condition IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_equipment_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "mars",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_equipment_users_custodian_id",
                        column: x => x.custodian_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "operation_keys",
                schema: "mars",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    operation = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    key = table.Column<Guid>(type: "uuid", nullable: false),
                    payload_hash = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, computedColumnSql: "((created_at AT TIME ZONE 'UTC') + interval '24 hours') AT TIME ZONE 'UTC'", stored: true),
                    result = table.Column<JsonElement>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_operation_keys", x => new { x.user_id, x.operation, x.key });
                    table.CheckConstraint("ck_operation_keys_hash", "octet_length(payload_hash) = 32");
                    table.CheckConstraint("ck_operation_keys_key", "key <> '00000000-0000-0000-0000-000000000000'");
                    table.CheckConstraint("ck_operation_keys_operation", "char_length(btrim(operation)) BETWEEN 1 AND 64");
                    table.CheckConstraint("ck_operation_keys_result", "result IS NULL OR jsonb_typeof(result) = 'object'");
                    table.ForeignKey(
                        name: "FK_operation_keys_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "report_snapshots",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_id = table.Column<long>(type: "bigint", nullable: false),
                    format_version = table.Column<int>(type: "integer", nullable: false, defaultValue: 1),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    expires_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, computedColumnSql: "((created_at AT TIME ZONE 'UTC') + interval '30 minutes') AT TIME ZONE 'UTC'", stored: true),
                    filters = table.Column<JsonElement>(type: "jsonb", nullable: false),
                    rows = table.Column<JsonElement>(type: "jsonb", nullable: false),
                    aggregates = table.Column<JsonElement>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_report_snapshots", x => x.id);
                    table.CheckConstraint("ck_report_snapshots_shape", "format_version > 0 AND jsonb_typeof(filters) = 'object'\nAND jsonb_typeof(rows) = 'array' AND jsonb_typeof(aggregates) = 'object'");
                    table.ForeignKey(
                        name: "FK_report_snapshots_users_owner_id",
                        column: x => x.owner_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "stored_files",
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
                    hidden_reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_stored_files", x => x.id);
                    table.CheckConstraint("ck_stored_files_hidden", "(state <> 'Hidden' AND num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)\nOR (state = 'Hidden' AND hidden_at IS NOT NULL AND hidden_at >= uploaded_at\n    AND hidden_by_id IS NOT NULL AND coalesce(char_length(btrim(hidden_reason)), 0) > 0)");
                    table.CheckConstraint("ck_stored_files_media_type", "media_type IN ('application/pdf', 'image/jpeg', 'image/png')");
                    table.CheckConstraint("ck_stored_files_original_name", "char_length(btrim(original_name)) BETWEEN 1 AND 180");
                    table.CheckConstraint("ck_stored_files_sha256", "octet_length(sha256) = 32");
                    table.CheckConstraint("ck_stored_files_size", "size_bytes BETWEEN 1 AND 20971520");
                    table.CheckConstraint("ck_stored_files_state", "state IN ('Temporary', 'Ready', 'Hidden')");
                    table.ForeignKey(
                        name: "FK_stored_files_users_hidden_by_id",
                        column: x => x.hidden_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_stored_files_users_uploaded_by_id",
                        column: x => x.uploaded_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_claims",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    claim_type = table.Column<string>(type: "text", nullable: true),
                    claim_value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_claims", x => x.id);
                    table.ForeignKey(
                        name: "FK_user_claims_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_logins",
                schema: "mars",
                columns: table => new
                {
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    provider_key = table.Column<string>(type: "text", nullable: false),
                    provider_display_name = table.Column<string>(type: "text", nullable: true),
                    user_id = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_logins", x => new { x.login_provider, x.provider_key });
                    table.ForeignKey(
                        name: "FK_user_logins_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_roles",
                schema: "mars",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    role_id = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_roles", x => new { x.user_id, x.role_id });
                    table.ForeignKey(
                        name: "FK_user_roles_roles_role_id",
                        column: x => x.role_id,
                        principalSchema: "mars",
                        principalTable: "roles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_user_roles_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_sites",
                schema: "mars",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    site_id = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_sites", x => new { x.user_id, x.site_id });
                    table.ForeignKey(
                        name: "FK_user_sites_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "mars",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_user_sites_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "user_tokens",
                schema: "mars",
                columns: table => new
                {
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    login_provider = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_tokens", x => new { x.user_id, x.login_provider, x.name });
                    table.ForeignKey(
                        name: "FK_user_tokens_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_template_items",
                schema: "mars",
                columns: table => new
                {
                    template_id = table.Column<long>(type: "bigint", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    description = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_template_items", x => new { x.template_id, x.position });
                    table.CheckConstraint("ck_maintenance_template_items_description", "char_length(btrim(description)) BETWEEN 3 AND 250");
                    table.CheckConstraint("ck_maintenance_template_items_position", "position BETWEEN 1 AND 30");
                    table.ForeignKey(
                        name: "FK_maintenance_template_items_maintenance_templates_template_id",
                        column: x => x.template_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "equipment_events",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    equipment_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<long>(type: "bigint", nullable: false),
                    actor_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    previous_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    new_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    db_transaction = table.Column<string>(type: "text", nullable: true, defaultValueSql: "pg_current_xact_id()::text")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_equipment_events", x => x.id);
                    table.CheckConstraint("ck_equipment_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_equipment_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_equipment_events_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_equipment_events_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "equipment_sources",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    equipment_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    evidence = table.Column<string>(type: "character varying(17)", maxLength: 17, nullable: false),
                    title = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    document_on = table.Column<DateOnly>(type: "date", nullable: true),
                    evidence_on = table.Column<DateOnly>(type: "date", nullable: true),
                    source_url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                    locator = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: false),
                    verified_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    verified_by_id = table.Column<long>(type: "bigint", nullable: false),
                    confirmed_fields = table.Column<JsonElement>(type: "jsonb", nullable: false),
                    verification_notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_equipment_sources", x => x.id);
                    table.UniqueConstraint("AK_equipment_sources_equipment_id_id", x => new { x.equipment_id, x.id });
                    table.CheckConstraint("ck_equipment_sources_confirmed_fields", "jsonb_typeof(confirmed_fields) = 'object' AND confirmed_fields <> '{}'::jsonb");
                    table.CheckConstraint("ck_equipment_sources_evidence", "evidence IN ('HistoricalMention', 'ProcurementNeed', 'CurrentInstance')");
                    table.CheckConstraint("ck_equipment_sources_kind", "kind IN ('FactoryRegister', 'Passport', 'Act', 'StaffAttestation', 'OfficialDocument', 'Procurement')");
                    table.CheckConstraint("ck_equipment_sources_locator", "char_length(btrim(locator)) BETWEEN 1 AND 300");
                    table.CheckConstraint("ck_equipment_sources_procurement", "kind <> 'Procurement' OR evidence <> 'CurrentInstance'");
                    table.CheckConstraint("ck_equipment_sources_title", "char_length(btrim(title)) BETWEEN 3 AND 250");
                    table.CheckConstraint("ck_equipment_sources_url", "source_url IS NULL OR source_url ~ '^https?://[^[:space:]]+$'");
                    table.ForeignKey(
                        name: "FK_equipment_sources_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_equipment_sources_users_verified_by_id",
                        column: x => x.verified_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_tasks",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    equipment_id = table.Column<long>(type: "bigint", nullable: false),
                    site_id = table.Column<long>(type: "bigint", nullable: false),
                    template_id = table.Column<long>(type: "bigint", nullable: true),
                    related_task_id = table.Column<long>(type: "bigint", nullable: true),
                    title = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false, defaultValue: "Scheduled"),
                    planned_start_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    planned_minutes = table.Column<int>(type: "integer", nullable: false, defaultValue: 60),
                    planned_end_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, computedColumnSql: "((planned_start_at AT TIME ZONE 'UTC') + planned_minutes * interval '1 minute') AT TIME ZONE 'UTC'", stored: true),
                    created_by_id = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    assignee_id = table.Column<long>(type: "bigint", nullable: true),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    finished_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    completion_notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    voided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    voided_by_id = table.Column<long>(type: "bigint", nullable: true),
                    void_reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_tasks", x => x.id);
                    table.CheckConstraint("ck_maintenance_tasks_actual_dates", "(started_at IS NULL OR started_at >= created_at)\nAND (finished_at IS NULL OR finished_at >= greatest(created_at, started_at))");
                    table.CheckConstraint("ck_maintenance_tasks_completion", "(status = 'Scheduled' AND started_at IS NULL AND finished_at IS NULL AND completion_notes IS NULL)\nOR (status = 'InProgress' AND started_at IS NOT NULL AND finished_at IS NULL\n    AND assignee_id IS NOT NULL AND completion_notes IS NULL)\nOR (status = 'Completed' AND started_at IS NOT NULL AND finished_at IS NOT NULL\n    AND assignee_id IS NOT NULL AND coalesce(char_length(btrim(completion_notes)), 0) > 0)\nOR (status = 'Cancelled' AND finished_at IS NOT NULL AND completion_notes IS NULL)");
                    table.CheckConstraint("ck_maintenance_tasks_duration", "planned_minutes BETWEEN 15 AND 1440");
                    table.CheckConstraint("ck_maintenance_tasks_related_task", "related_task_id <> id");
                    table.CheckConstraint("ck_maintenance_tasks_status", "status IN ('Scheduled', 'InProgress', 'Completed', 'Cancelled')");
                    table.CheckConstraint("ck_maintenance_tasks_title", "char_length(btrim(title)) BETWEEN 5 AND 150");
                    table.CheckConstraint("ck_maintenance_tasks_void", "num_nonnulls(voided_at, voided_by_id, void_reason) IN (0, 3)\nAND (voided_at IS NULL OR (voided_at >= created_at AND char_length(btrim(void_reason)) > 0))");
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_maintenance_tasks_related_task_id",
                        column: x => x.related_task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_maintenance_templates_template_id",
                        column: x => x.template_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_templates",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "mars",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_users_assignee_id",
                        column: x => x.assignee_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_users_created_by_id",
                        column: x => x.created_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_tasks_users_voided_by_id",
                        column: x => x.voided_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repair_requests",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    number = table.Column<string>(type: "character varying(22)", maxLength: 22, nullable: false, computedColumnSql: "'МР-' || lpad(id::text, greatest(6, length(id::text)), '0')", stored: true),
                    equipment_id = table.Column<long>(type: "bigint", nullable: false),
                    site_id = table.Column<long>(type: "bigint", nullable: false),
                    equipment_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    inventory_number = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    author_id = table.Column<long>(type: "bigint", nullable: false),
                    subject = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    description = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: false),
                    priority = table.Column<string>(type: "character varying(6)", maxLength: 6, nullable: false, defaultValue: "Medium"),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false, defaultValue: "New"),
                    fault_category_id = table.Column<long>(type: "bigint", nullable: true),
                    category_confirmed_by_id = table.Column<long>(type: "bigint", nullable: true),
                    category_notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    assignee_id = table.Column<long>(type: "bigint", nullable: true),
                    deadline_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    deadline_revision = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    related_request_id = table.Column<long>(type: "bigint", nullable: true),
                    distinct_fault_reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    reopen_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_requests", x => x.id);
                    table.CheckConstraint("ck_repair_requests_active_fields", "status NOT IN ('InProgress', 'Waiting', 'Completed', 'Closed') OR\n(assignee_id IS NOT NULL AND deadline_at IS NOT NULL\n    AND fault_category_id IS NOT NULL AND category_confirmed_by_id IS NOT NULL)");
                    table.CheckConstraint("ck_repair_requests_confirmed_category", "category_confirmed_by_id IS NULL OR fault_category_id IS NOT NULL");
                    table.CheckConstraint("ck_repair_requests_counters", "deadline_revision >= 0 AND reopen_count >= 0");
                    table.CheckConstraint("ck_repair_requests_deadline", "deadline_at > created_at");
                    table.CheckConstraint("ck_repair_requests_description", "char_length(btrim(description)) BETWEEN 20 AND 5000");
                    table.CheckConstraint("ck_repair_requests_equipment_name", "char_length(btrim(equipment_name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_repair_requests_inventory_number", "char_length(btrim(inventory_number)) BETWEEN 2 AND 32");
                    table.CheckConstraint("ck_repair_requests_priority", "priority IN ('Medium', 'Low', 'High')");
                    table.CheckConstraint("ck_repair_requests_related_request", "related_request_id <> id");
                    table.CheckConstraint("ck_repair_requests_status", "status IN ('New', 'InProgress', 'Waiting', 'Completed', 'Closed', 'Cancelled')");
                    table.CheckConstraint("ck_repair_requests_subject", "char_length(btrim(subject)) BETWEEN 5 AND 150");
                    table.ForeignKey(
                        name: "FK_repair_requests_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_fault_categories_fault_category_id",
                        column: x => x.fault_category_id,
                        principalSchema: "mars",
                        principalTable: "fault_categories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_repair_requests_related_request_id",
                        column: x => x.related_request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_sites_site_id",
                        column: x => x.site_id,
                        principalSchema: "mars",
                        principalTable: "sites",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_users_assignee_id",
                        column: x => x.assignee_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_users_author_id",
                        column: x => x.author_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_requests_users_category_confirmed_by_id",
                        column: x => x.category_confirmed_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "equipment_documents",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    equipment_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: false),
                    title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    revision = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    is_current = table.Column<bool>(type: "boolean", nullable: false, defaultValue: true),
                    replaced_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    source_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_equipment_documents", x => x.id);
                    table.CheckConstraint("ck_equipment_documents_kind", "kind IN ('Passport', 'Instruction', 'Act', 'Other', 'Photo')");
                    table.CheckConstraint("ck_equipment_documents_photo_source", "kind <> 'Photo' OR source_id IS NOT NULL");
                    table.CheckConstraint("ck_equipment_documents_revision", "char_length(btrim(revision)) BETWEEN 1 AND 80");
                    table.CheckConstraint("ck_equipment_documents_revision_state", "is_current = (replaced_at IS NULL)");
                    table.CheckConstraint("ck_equipment_documents_title", "char_length(btrim(title)) BETWEEN 3 AND 200");
                    table.ForeignKey(
                        name: "FK_equipment_documents_equipment_equipment_id",
                        column: x => x.equipment_id,
                        principalSchema: "mars",
                        principalTable: "equipment",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_equipment_documents_equipment_sources_equipment_id_source_id",
                        columns: x => new { x.equipment_id, x.source_id },
                        principalSchema: "mars",
                        principalTable: "equipment_sources",
                        principalColumns: new[] { "equipment_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_events",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    task_id = table.Column<long>(type: "bigint", nullable: false),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<long>(type: "bigint", nullable: false),
                    actor_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    previous_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    new_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    db_transaction = table.Column<string>(type: "text", nullable: true, defaultValueSql: "pg_current_xact_id()::text")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_events", x => x.id);
                    table.CheckConstraint("ck_maintenance_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_maintenance_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_maintenance_events_maintenance_tasks_task_id",
                        column: x => x.task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_events_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "maintenance_items",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    task_id = table.Column<long>(type: "bigint", nullable: false),
                    position = table.Column<int>(type: "integer", nullable: false),
                    description = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    outcome = table.Column<string>(type: "character varying(13)", maxLength: 13, nullable: true),
                    explanation = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    marked_by_id = table.Column<long>(type: "bigint", nullable: true),
                    marked_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    repair_request_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_maintenance_items", x => x.id);
                    table.CheckConstraint("ck_maintenance_items_description", "char_length(btrim(description)) BETWEEN 3 AND 250");
                    table.CheckConstraint("ck_maintenance_items_explanation", "outcome NOT IN ('NotApplicable', 'Issue') OR coalesce(char_length(btrim(explanation)), 0) > 0");
                    table.CheckConstraint("ck_maintenance_items_issue_link", "repair_request_id IS NULL OR coalesce(outcome = 'Issue', false)");
                    table.CheckConstraint("ck_maintenance_items_mark", "num_nonnulls(outcome, marked_by_id, marked_at) IN (0, 3)");
                    table.CheckConstraint("ck_maintenance_items_outcome", "outcome IN ('Done', 'NotApplicable', 'Issue')");
                    table.CheckConstraint("ck_maintenance_items_position", "position BETWEEN 1 AND 30");
                    table.ForeignKey(
                        name: "FK_maintenance_items_maintenance_tasks_task_id",
                        column: x => x.task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_items_repair_requests_repair_request_id",
                        column: x => x.repair_request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_maintenance_items_users_marked_by_id",
                        column: x => x.marked_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "notification_outbox",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    event_key = table.Column<string>(type: "character varying(180)", maxLength: 180, nullable: false),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    request_id = table.Column<long>(type: "bigint", nullable: true),
                    task_id = table.Column<long>(type: "bigint", nullable: true),
                    actor_id = table.Column<long>(type: "bigint", nullable: true),
                    payload = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    next_attempt_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    attempts = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                    processed_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notification_outbox", x => x.id);
                    table.CheckConstraint("ck_notification_outbox_attempts", "attempts >= 0 AND next_attempt_at >= created_at AND processed_at >= created_at OR attempts >= 0 AND next_attempt_at >= created_at AND processed_at IS NULL");
                    table.CheckConstraint("ck_notification_outbox_event_key", "char_length(btrim(event_key)) BETWEEN 1 AND 180");
                    table.CheckConstraint("ck_notification_outbox_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                    table.CheckConstraint("ck_notification_outbox_parent", "num_nonnulls(request_id, task_id) = 1");
                    table.ForeignKey(
                        name: "FK_notification_outbox_maintenance_tasks_task_id",
                        column: x => x.task_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_notification_outbox_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_notification_outbox_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repair_episodes",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    request_id = table.Column<long>(type: "bigint", nullable: false),
                    ordinal = table.Column<int>(type: "integer", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    actual_assignee_id = table.Column<long>(type: "bigint", nullable: false),
                    ended_by_id = table.Column<long>(type: "bigint", nullable: true),
                    outcome = table.Column<string>(type: "character varying(9)", maxLength: 9, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_episodes", x => x.id);
                    table.UniqueConstraint("AK_repair_episodes_request_id_ordinal", x => new { x.request_id, x.ordinal });
                    table.CheckConstraint("ck_repair_episodes_dates", "ended_at >= started_at");
                    table.CheckConstraint("ck_repair_episodes_end", "num_nonnulls(ended_at, ended_by_id, outcome) IN (0, 3)");
                    table.CheckConstraint("ck_repair_episodes_ordinal", "ordinal > 0");
                    table.CheckConstraint("ck_repair_episodes_outcome", "outcome IN ('Submitted', 'Cancelled')");
                    table.ForeignKey(
                        name: "FK_repair_episodes_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_episodes_users_actual_assignee_id",
                        column: x => x.actual_assignee_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_episodes_users_ended_by_id",
                        column: x => x.ended_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "request_comments",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    request_id = table.Column<long>(type: "bigint", nullable: false),
                    author_id = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    body = table.Column<string>(type: "character varying(3000)", maxLength: 3000, nullable: true),
                    corrects_comment_id = table.Column<long>(type: "bigint", nullable: true),
                    hidden_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    hidden_by_id = table.Column<long>(type: "bigint", nullable: true),
                    hidden_reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_request_comments", x => x.id);
                    table.UniqueConstraint("AK_request_comments_request_id_id", x => new { x.request_id, x.id });
                    table.CheckConstraint("ck_request_comments_correction", "corrects_comment_id <> id");
                    table.CheckConstraint("ck_request_comments_hidden", "num_nonnulls(hidden_at, hidden_by_id, hidden_reason) IN (0, 3)\nAND (hidden_at IS NULL OR (hidden_at >= created_at AND char_length(btrim(hidden_reason)) > 0))");
                    table.ForeignKey(
                        name: "FK_request_comments_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_request_comments_request_comments_request_id_corrects_comme~",
                        columns: x => new { x.request_id, x.corrects_comment_id },
                        principalSchema: "mars",
                        principalTable: "request_comments",
                        principalColumns: new[] { "request_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_request_comments_users_author_id",
                        column: x => x.author_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_request_comments_users_hidden_by_id",
                        column: x => x.hidden_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "request_deadlines",
                schema: "mars",
                columns: table => new
                {
                    request_id = table.Column<long>(type: "bigint", nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    due_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    effective_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    was_overdue = table.Column<bool>(type: "boolean", nullable: true, computedColumnSql: "ended_at > due_at", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_request_deadlines", x => new { x.request_id, x.revision });
                    table.CheckConstraint("ck_request_deadlines_effective_dates", "ended_at >= effective_at");
                    table.CheckConstraint("ck_request_deadlines_revision", "revision > 0");
                    table.ForeignKey(
                        name: "FK_request_deadlines_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "notifications",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    recipient_id = table.Column<long>(type: "bigint", nullable: false),
                    outbox_id = table.Column<long>(type: "bigint", nullable: false),
                    message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    created_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    read_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_notifications", x => x.id);
                    table.CheckConstraint("ck_notifications_message", "char_length(btrim(message)) BETWEEN 1 AND 500");
                    table.CheckConstraint("ck_notifications_read_at", "read_at >= created_at");
                    table.ForeignKey(
                        name: "FK_notifications_notification_outbox_outbox_id",
                        column: x => x.outbox_id,
                        principalSchema: "mars",
                        principalTable: "notification_outbox",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_notifications_users_recipient_id",
                        column: x => x.recipient_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "episode_participants",
                schema: "mars",
                columns: table => new
                {
                    episode_id = table.Column<long>(type: "bigint", nullable: false),
                    user_id = table.Column<long>(type: "bigint", nullable: false),
                    basis = table.Column<string>(type: "character varying(17)", maxLength: 17, nullable: false),
                    first_participated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_episode_participants", x => new { x.episode_id, x.user_id });
                    table.CheckConstraint("ck_episode_participants_basis", "basis IN ('Assigned', 'ActualAssignee', 'ActingCoordinator')");
                    table.ForeignKey(
                        name: "FK_episode_participants_repair_episodes_episode_id",
                        column: x => x.episode_id,
                        principalSchema: "mars",
                        principalTable: "repair_episodes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_episode_participants_users_user_id",
                        column: x => x.user_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "repair_results",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    episode_id = table.Column<long>(type: "bigint", nullable: false),
                    cause = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    work_performed = table.Column<string>(type: "character varying(5000)", maxLength: 5000, nullable: false),
                    outcome = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: false),
                    fault_category_id = table.Column<long>(type: "bigint", nullable: false),
                    observed_condition = table.Column<string>(type: "character varying(11)", maxLength: 11, nullable: false),
                    recommendations = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    author_id = table.Column<long>(type: "bigint", nullable: false),
                    submitted_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repair_results", x => x.id);
                    table.CheckConstraint("ck_repair_results_cause", "char_length(btrim(cause)) BETWEEN 10 AND 2000");
                    table.CheckConstraint("ck_repair_results_observed_condition", "observed_condition IN ('Operational', 'Limited', 'Stopped')");
                    table.CheckConstraint("ck_repair_results_outcome", "outcome IN ('Resolved', 'NotConfirmed')");
                    table.CheckConstraint("ck_repair_results_work_performed", "char_length(btrim(work_performed)) BETWEEN 20 AND 5000");
                    table.ForeignKey(
                        name: "FK_repair_results_fault_categories_fault_category_id",
                        column: x => x.fault_category_id,
                        principalSchema: "mars",
                        principalTable: "fault_categories",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_results_repair_episodes_episode_id",
                        column: x => x.episode_id,
                        principalSchema: "mars",
                        principalTable: "repair_episodes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_repair_results_users_author_id",
                        column: x => x.author_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "request_events",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    request_id = table.Column<long>(type: "bigint", nullable: false),
                    episode_ordinal = table.Column<int>(type: "integer", nullable: true),
                    kind = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    actor_id = table.Column<long>(type: "bigint", nullable: false),
                    actor_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    occurred_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    correlation_id = table.Column<Guid>(type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()"),
                    previous_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    new_values = table.Column<JsonElement>(type: "jsonb", nullable: true),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    db_transaction = table.Column<string>(type: "text", nullable: true, defaultValueSql: "pg_current_xact_id()::text")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_request_events", x => x.id);
                    table.CheckConstraint("ck_request_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");
                    table.CheckConstraint("ck_request_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                    table.ForeignKey(
                        name: "FK_request_events_repair_episodes_request_id_episode_ordinal",
                        columns: x => new { x.request_id, x.episode_ordinal },
                        principalSchema: "mars",
                        principalTable: "repair_episodes",
                        principalColumns: new[] { "request_id", "ordinal" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_request_events_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_request_events_users_actor_id",
                        column: x => x.actor_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "waiting_intervals",
                schema: "mars",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    episode_id = table.Column<long>(type: "bigint", nullable: false),
                    started_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ended_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    reason = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    explanation = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_waiting_intervals", x => x.id);
                    table.CheckConstraint("ck_waiting_intervals_dates", "ended_at >= started_at");
                    table.CheckConstraint("ck_waiting_intervals_explanation", "char_length(btrim(explanation)) BETWEEN 1 AND 2000");
                    table.CheckConstraint("ck_waiting_intervals_reason", "reason IN ('Parts', 'ExternalWork', 'Approval', 'EquipmentAccess', 'Other')");
                    table.ForeignKey(
                        name: "FK_waiting_intervals_repair_episodes_episode_id",
                        column: x => x.episode_id,
                        principalSchema: "mars",
                        principalTable: "repair_episodes",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "acceptances",
                schema: "mars",
                columns: table => new
                {
                    result_id = table.Column<long>(type: "bigint", nullable: false),
                    decision = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    decided_by_id = table.Column<long>(type: "bigint", nullable: false),
                    decided_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false, defaultValueSql: "statement_timestamp()"),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_acceptances", x => x.result_id);
                    table.CheckConstraint("ck_acceptances_decision", "decision IN ('Accepted', 'Returned')");
                    table.CheckConstraint("ck_acceptances_return_reason", "decision <> 'Returned' OR coalesce(char_length(btrim(notes)), 0) >= 10");
                    table.ForeignKey(
                        name: "FK_acceptances_repair_results_result_id",
                        column: x => x.result_id,
                        principalSchema: "mars",
                        principalTable: "repair_results",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_acceptances_users_decided_by_id",
                        column: x => x.decided_by_id,
                        principalSchema: "mars",
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "attachment_links",
                schema: "mars",
                columns: table => new
                {
                    file_id = table.Column<Guid>(type: "uuid", nullable: false),
                    request_id = table.Column<long>(type: "bigint", nullable: true),
                    comment_id = table.Column<long>(type: "bigint", nullable: true),
                    repair_result_id = table.Column<long>(type: "bigint", nullable: true),
                    equipment_document_id = table.Column<long>(type: "bigint", nullable: true),
                    equipment_source_id = table.Column<long>(type: "bigint", nullable: true),
                    maintenance_event_id = table.Column<long>(type: "bigint", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachment_links", x => x.file_id);
                    table.CheckConstraint("ck_attachment_links_one_parent", "num_nonnulls(request_id, comment_id, repair_result_id, equipment_document_id,\n    equipment_source_id, maintenance_event_id) = 1");
                    table.ForeignKey(
                        name: "FK_attachment_links_equipment_documents_equipment_document_id",
                        column: x => x.equipment_document_id,
                        principalSchema: "mars",
                        principalTable: "equipment_documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_equipment_sources_equipment_source_id",
                        column: x => x.equipment_source_id,
                        principalSchema: "mars",
                        principalTable: "equipment_sources",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_maintenance_events_maintenance_event_id",
                        column: x => x.maintenance_event_id,
                        principalSchema: "mars",
                        principalTable: "maintenance_events",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_repair_requests_request_id",
                        column: x => x.request_id,
                        principalSchema: "mars",
                        principalTable: "repair_requests",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_repair_results_repair_result_id",
                        column: x => x.repair_result_id,
                        principalSchema: "mars",
                        principalTable: "repair_results",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_request_comments_comment_id",
                        column: x => x.comment_id,
                        principalSchema: "mars",
                        principalTable: "request_comments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_attachment_links_stored_files_file_id",
                        column: x => x.file_id,
                        principalSchema: "mars",
                        principalTable: "stored_files",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.InsertData(
                schema: "mars",
                table: "roles",
                columns: new[] { "id", "concurrency_stamp", "name", "normalized_name" },
                values: new object[,]
                {
                    { 1L, "role-1", "SiteMaster", "SITEMASTER" },
                    { 2L, "role-2", "RepairCoordinator", "REPAIRCOORDINATOR" },
                    { 3L, "role-3", "Technician", "TECHNICIAN" },
                    { 4L, "role-4", "Manager", "MANAGER" },
                    { 5L, "role-5", "Administrator", "ADMINISTRATOR" }
                });

            migrationBuilder.CreateIndex(
                name: "IX_acceptances_decided_by_id",
                schema: "mars",
                table: "acceptances",
                column: "decided_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_comment_id",
                schema: "mars",
                table: "attachment_links",
                column: "comment_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_equipment_document_id",
                schema: "mars",
                table: "attachment_links",
                column: "equipment_document_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_equipment_source_id",
                schema: "mars",
                table: "attachment_links",
                column: "equipment_source_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_maintenance_event_id",
                schema: "mars",
                table: "attachment_links",
                column: "maintenance_event_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_repair_result_id",
                schema: "mars",
                table: "attachment_links",
                column: "repair_result_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachment_links_request_id",
                schema: "mars",
                table: "attachment_links",
                column: "request_id");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_actor_id",
                schema: "mars",
                table: "audit_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_correlation_id",
                schema: "mars",
                table: "audit_events",
                column: "correlation_id");

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_object_type_object_id_occurred_at",
                schema: "mars",
                table: "audit_events",
                columns: new[] { "object_type", "object_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_audit_events_occurred_at",
                schema: "mars",
                table: "audit_events",
                column: "occurred_at");

            migrationBuilder.CreateIndex(
                name: "IX_episode_participants_user_id",
                schema: "mars",
                table: "episode_participants",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_equipment_custodian_id",
                schema: "mars",
                table: "equipment",
                column: "custodian_id");

            migrationBuilder.CreateIndex(
                name: "IX_equipment_normalized_inventory_number",
                schema: "mars",
                table: "equipment",
                column: "normalized_inventory_number",
                unique: true,
                filter: "normalized_inventory_number IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_equipment_site_id_is_archived_name_id",
                schema: "mars",
                table: "equipment",
                columns: new[] { "site_id", "is_archived", "name", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_equipment_documents_equipment_id_kind",
                schema: "mars",
                table: "equipment_documents",
                columns: new[] { "equipment_id", "kind" },
                unique: true,
                filter: "is_current AND kind IN ('Passport', 'Photo')");

            migrationBuilder.CreateIndex(
                name: "IX_equipment_documents_equipment_id_source_id",
                schema: "mars",
                table: "equipment_documents",
                columns: new[] { "equipment_id", "source_id" });

            migrationBuilder.CreateIndex(
                name: "IX_equipment_events_actor_id",
                schema: "mars",
                table: "equipment_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "IX_equipment_events_equipment_id_occurred_at_id",
                schema: "mars",
                table: "equipment_events",
                columns: new[] { "equipment_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_equipment_sources_verified_by_id",
                schema: "mars",
                table: "equipment_sources",
                column: "verified_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_fault_categories_code",
                schema: "mars",
                table: "fault_categories",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_events_actor_id",
                schema: "mars",
                table: "maintenance_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_events_task_id_occurred_at_id",
                schema: "mars",
                table: "maintenance_events",
                columns: new[] { "task_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_items_marked_by_id",
                schema: "mars",
                table: "maintenance_items",
                column: "marked_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_items_repair_request_id",
                schema: "mars",
                table: "maintenance_items",
                column: "repair_request_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_items_task_id_position",
                schema: "mars",
                table: "maintenance_items",
                columns: new[] { "task_id", "position" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_assignee_id_status",
                schema: "mars",
                table: "maintenance_tasks",
                columns: new[] { "assignee_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_created_by_id",
                schema: "mars",
                table: "maintenance_tasks",
                column: "created_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_equipment_id_planned_start_at_id",
                schema: "mars",
                table: "maintenance_tasks",
                columns: new[] { "equipment_id", "planned_start_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_planned_end_at",
                schema: "mars",
                table: "maintenance_tasks",
                column: "planned_end_at",
                filter: "voided_at IS NULL AND status IN ('Scheduled', 'InProgress')");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_related_task_id",
                schema: "mars",
                table: "maintenance_tasks",
                column: "related_task_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_site_id_planned_start_at_id",
                schema: "mars",
                table: "maintenance_tasks",
                columns: new[] { "site_id", "planned_start_at", "id" },
                filter: "voided_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_template_id",
                schema: "mars",
                table: "maintenance_tasks",
                column: "template_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_tasks_voided_by_id",
                schema: "mars",
                table: "maintenance_tasks",
                column: "voided_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_maintenance_templates_site_id_name",
                schema: "mars",
                table: "maintenance_templates",
                columns: new[] { "site_id", "name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_actor_id",
                schema: "mars",
                table: "notification_outbox",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_event_key",
                schema: "mars",
                table: "notification_outbox",
                column: "event_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_next_attempt_at_id",
                schema: "mars",
                table: "notification_outbox",
                columns: new[] { "next_attempt_at", "id" },
                filter: "processed_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_request_id",
                schema: "mars",
                table: "notification_outbox",
                column: "request_id");

            migrationBuilder.CreateIndex(
                name: "IX_notification_outbox_task_id",
                schema: "mars",
                table: "notification_outbox",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_outbox_id",
                schema: "mars",
                table: "notifications",
                column: "outbox_id");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_recipient_id",
                schema: "mars",
                table: "notifications",
                column: "recipient_id",
                filter: "read_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_notifications_recipient_id_created_at_id",
                schema: "mars",
                table: "notifications",
                columns: new[] { "recipient_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_notifications_recipient_id_outbox_id",
                schema: "mars",
                table: "notifications",
                columns: new[] { "recipient_id", "outbox_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_operation_keys_expires_at",
                schema: "mars",
                table: "operation_keys",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_repair_episodes_actual_assignee_id",
                schema: "mars",
                table: "repair_episodes",
                column: "actual_assignee_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_episodes_ended_by_id",
                schema: "mars",
                table: "repair_episodes",
                column: "ended_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_episodes_request_id",
                schema: "mars",
                table: "repair_episodes",
                column: "request_id",
                unique: true,
                filter: "ended_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_assignee_id_status",
                schema: "mars",
                table: "repair_requests",
                columns: new[] { "assignee_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_author_id",
                schema: "mars",
                table: "repair_requests",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_category_confirmed_by_id",
                schema: "mars",
                table: "repair_requests",
                column: "category_confirmed_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_created_at_id",
                schema: "mars",
                table: "repair_requests",
                columns: new[] { "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_deadline_at",
                schema: "mars",
                table: "repair_requests",
                column: "deadline_at",
                filter: "status IN ('New', 'InProgress', 'Waiting')");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_equipment_id_fault_category_id_status",
                schema: "mars",
                table: "repair_requests",
                columns: new[] { "equipment_id", "fault_category_id", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_equipment_id_status_created_at_id",
                schema: "mars",
                table: "repair_requests",
                columns: new[] { "equipment_id", "status", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_fault_category_id",
                schema: "mars",
                table: "repair_requests",
                column: "fault_category_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_number",
                schema: "mars",
                table: "repair_requests",
                column: "number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_related_request_id",
                schema: "mars",
                table: "repair_requests",
                column: "related_request_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_requests_site_id_status_created_at_id",
                schema: "mars",
                table: "repair_requests",
                columns: new[] { "site_id", "status", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_repair_results_author_id",
                schema: "mars",
                table: "repair_results",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "IX_repair_results_episode_id",
                schema: "mars",
                table: "repair_results",
                column: "episode_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_repair_results_fault_category_id",
                schema: "mars",
                table: "repair_results",
                column: "fault_category_id");

            migrationBuilder.CreateIndex(
                name: "IX_report_snapshots_expires_at",
                schema: "mars",
                table: "report_snapshots",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_report_snapshots_owner_id",
                schema: "mars",
                table: "report_snapshots",
                column: "owner_id");

            migrationBuilder.CreateIndex(
                name: "IX_request_comments_author_id",
                schema: "mars",
                table: "request_comments",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "IX_request_comments_hidden_by_id",
                schema: "mars",
                table: "request_comments",
                column: "hidden_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_request_comments_request_id_corrects_comment_id",
                schema: "mars",
                table: "request_comments",
                columns: new[] { "request_id", "corrects_comment_id" });

            migrationBuilder.CreateIndex(
                name: "IX_request_comments_request_id_created_at_id",
                schema: "mars",
                table: "request_comments",
                columns: new[] { "request_id", "created_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_request_deadlines_request_id",
                schema: "mars",
                table: "request_deadlines",
                column: "request_id",
                unique: true,
                filter: "ended_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_request_events_actor_id",
                schema: "mars",
                table: "request_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "IX_request_events_request_id",
                schema: "mars",
                table: "request_events",
                column: "request_id",
                unique: true,
                filter: "kind = 'Created'");

            migrationBuilder.CreateIndex(
                name: "IX_request_events_request_id_episode_ordinal",
                schema: "mars",
                table: "request_events",
                columns: new[] { "request_id", "episode_ordinal" });

            migrationBuilder.CreateIndex(
                name: "IX_request_events_request_id_occurred_at_id",
                schema: "mars",
                table: "request_events",
                columns: new[] { "request_id", "occurred_at", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_role_claims_role_id",
                schema: "mars",
                table: "role_claims",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "RoleNameIndex",
                schema: "mars",
                table: "roles",
                column: "normalized_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sites_code",
                schema: "mars",
                table: "sites",
                column: "code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_stored_files_hidden_by_id",
                schema: "mars",
                table: "stored_files",
                column: "hidden_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_stored_files_uploaded_at",
                schema: "mars",
                table: "stored_files",
                column: "uploaded_at",
                filter: "state = 'Temporary'");

            migrationBuilder.CreateIndex(
                name: "IX_stored_files_uploaded_by_id",
                schema: "mars",
                table: "stored_files",
                column: "uploaded_by_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_claims_user_id",
                schema: "mars",
                table: "user_claims",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_logins_user_id",
                schema: "mars",
                table: "user_logins",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_roles_role_id",
                schema: "mars",
                table: "user_roles",
                column: "role_id");

            migrationBuilder.CreateIndex(
                name: "IX_user_roles_user_id",
                schema: "mars",
                table: "user_roles",
                column: "user_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_user_sites_site_id",
                schema: "mars",
                table: "user_sites",
                column: "site_id");

            migrationBuilder.CreateIndex(
                name: "EmailIndex",
                schema: "mars",
                table: "users",
                column: "normalized_email");

            migrationBuilder.CreateIndex(
                name: "UserNameIndex",
                schema: "mars",
                table: "users",
                column: "normalized_user_name",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_waiting_intervals_episode_id",
                schema: "mars",
                table: "waiting_intervals",
                column: "episode_id",
                unique: true,
                filter: "ended_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_waiting_intervals_episode_id_started_at",
                schema: "mars",
                table: "waiting_intervals",
                columns: new[] { "episode_id", "started_at" });
            MigrationSql.Apply(migrationBuilder, "01-equipment", "02-repairs", "03-maintenance", "04-files", "05-accounts", "06-idempotency", "07-history");
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "acceptances",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "attachment_links",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "audit_events",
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
                name: "notifications",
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
                name: "role_claims",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "user_claims",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "user_logins",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "user_roles",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "user_sites",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "user_tokens",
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
                name: "notification_outbox",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "roles",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "equipment_sources",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "repair_episodes",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "maintenance_tasks",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "repair_requests",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "maintenance_templates",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "equipment",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "fault_categories",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "sites",
                schema: "mars");

            migrationBuilder.DropTable(
                name: "users",
                schema: "mars");
            MigrationSql.Apply(migrationBuilder, "99-down");
        }
    }
}
