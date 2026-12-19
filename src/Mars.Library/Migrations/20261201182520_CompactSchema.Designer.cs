using System;
using System.Text.Json;
using Mars.Library;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Mars.Library.Migrations
{
    [DbContext(typeof(MarsDbContext))]
    [Migration("20261201182520_CompactSchema")]
    partial class CompactSchema
    {
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
#pragma warning disable 612, 618
            modelBuilder
                .HasDefaultSchema("mars")
                .HasAnnotation("ProductVersion", "9.0.23")
                .HasAnnotation("Relational:MaxIdentifierLength", 63);

            NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

            modelBuilder.Entity("Mars.Library.Model.Attachment", b =>
                {
                    b.Property<Guid>("Id")
                        .HasColumnType("uuid")
                        .HasColumnName("id");

                    b.Property<long?>("ConfirmationSourceId")
                        .HasColumnType("bigint")
                        .HasColumnName("confirmation_source_id");

                    b.Property<string>("DocumentKind")
                        .HasMaxLength(11)
                        .HasColumnType("character varying(11)")
                        .HasColumnName("document_kind");

                    b.Property<string>("DocumentRevision")
                        .HasMaxLength(80)
                        .HasColumnType("character varying(80)")
                        .HasColumnName("document_revision");

                    b.Property<string>("DocumentTitle")
                        .HasMaxLength(200)
                        .HasColumnType("character varying(200)")
                        .HasColumnName("document_title");

                    b.Property<long?>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<long?>("EquipmentSourceId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_source_id");

                    b.Property<DateTime?>("HiddenAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("hidden_at");

                    b.Property<long?>("HiddenById")
                        .HasColumnType("bigint")
                        .HasColumnName("hidden_by_id");

                    b.Property<string>("HiddenReason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("hidden_reason");

                    b.Property<long?>("MaintenanceTaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("maintenance_task_id");

                    b.Property<string>("MediaType")
                        .IsRequired()
                        .HasMaxLength(32)
                        .HasColumnType("character varying(32)")
                        .HasColumnName("media_type");

                    b.Property<string>("OriginalName")
                        .IsRequired()
                        .HasMaxLength(180)
                        .HasColumnType("character varying(180)")
                        .HasColumnName("original_name");

                    b.Property<long?>("RepairRequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("repair_request_id");

                    b.Property<DateTime?>("ReplacedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("replaced_at");

                    b.Property<byte[]>("Sha256")
                        .IsRequired()
                        .HasColumnType("bytea")
                        .HasColumnName("sha256");

                    b.Property<long>("SizeBytes")
                        .HasColumnType("bigint")
                        .HasColumnName("size_bytes");

                    b.Property<string>("State")
                        .IsRequired()
                        .ValueGeneratedOnAdd()
                        .HasMaxLength(9)
                        .HasColumnType("character varying(9)")
                        .HasDefaultValue("Ready")
                        .HasColumnName("state");

                    b.Property<DateTime>("UploadedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("uploaded_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<long>("UploadedById")
                        .HasColumnType("bigint")
                        .HasColumnName("uploaded_by_id");

                    b.Property<long?>("WorkEventId")
                        .HasColumnType("bigint")
                        .HasColumnName("work_event_id");

                    b.HasKey("Id");

                    b.HasIndex("EquipmentSourceId")
                        .IsUnique();

                    b.HasIndex("HiddenById");

                    b.HasIndex("MaintenanceTaskId");

                    b.HasIndex("RepairRequestId");

                    b.HasIndex("UploadedAt")
                        .HasFilter("state = 'Temporary'");

                    b.HasIndex("UploadedById");

                    b.HasIndex("WorkEventId");

                    b.HasIndex("EquipmentId", "ConfirmationSourceId");

                    b.HasIndex("EquipmentId", "DocumentKind")
                        .IsUnique()
                        .HasFilter("replaced_at IS NULL AND document_kind IN ('Passport', 'Photo')");

                    b.ToTable("attachments", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_attachments_document", "(equipment_id IS NULL AND num_nonnulls(document_kind, document_title, document_revision,\n    replaced_at, confirmation_source_id) = 0)\nOR (equipment_id IS NOT NULL AND document_kind IS NOT NULL\n    AND coalesce(char_length(btrim(document_title)), 0) >= 3\n    AND coalesce(char_length(btrim(document_revision)), 0) >= 1\n    AND (document_kind <> 'Photo' OR confirmation_source_id IS NOT NULL))");

                            t.HasCheckConstraint("ck_attachments_document_kind", "document_kind IN ('Passport', 'Instruction', 'Act', 'Other', 'Photo')");

                            t.HasCheckConstraint("ck_attachments_hidden", "(state <> 'Hidden' AND num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)\nOR (state = 'Hidden' AND hidden_at IS NOT NULL AND hidden_at >= uploaded_at\n    AND hidden_by_id IS NOT NULL AND coalesce(char_length(btrim(hidden_reason)), 0) > 0)");

                            t.HasCheckConstraint("ck_attachments_media_type", "media_type IN ('application/pdf', 'image/jpeg', 'image/png')");

                            t.HasCheckConstraint("ck_attachments_original_name", "char_length(btrim(original_name)) BETWEEN 1 AND 180");

                            t.HasCheckConstraint("ck_attachments_parent", "num_nonnulls(repair_request_id, maintenance_task_id, work_event_id, equipment_source_id, equipment_id)\n    = CASE WHEN state = 'Temporary' THEN 0 ELSE 1 END");

                            t.HasCheckConstraint("ck_attachments_sha256", "octet_length(sha256) = 32");

                            t.HasCheckConstraint("ck_attachments_size", "size_bytes BETWEEN 1 AND 20971520");

                            t.HasCheckConstraint("ck_attachments_state", "state IN ('Temporary', 'Ready', 'Hidden')");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.AuditEvent", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<string>("Action")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("action");

                    b.Property<long?>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<string>("ActorName")
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("actor_name");

                    b.Property<Guid>("CorrelationId")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("uuid")
                        .HasColumnName("correlation_id")
                        .HasDefaultValueSql("gen_random_uuid()");

                    b.Property<JsonElement?>("Details")
                        .HasColumnType("jsonb")
                        .HasColumnName("details");

                    b.Property<string>("ObjectId")
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("object_id");

                    b.Property<string>("ObjectType")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("object_type");

                    b.Property<DateTime>("OccurredAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("occurred_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<string>("Outcome")
                        .IsRequired()
                        .HasMaxLength(32)
                        .HasColumnType("character varying(32)")
                        .HasColumnName("outcome");

                    b.HasKey("Id");

                    b.HasIndex("ActorId");

                    b.HasIndex("CorrelationId");

                    b.HasIndex("OccurredAt");

                    b.HasIndex("ObjectType", "ObjectId", "OccurredAt");

                    b.ToTable("audit_events", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_audit_events_action", "char_length(btrim(action)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_audit_events_actor", "actor_id IS NULL OR coalesce(char_length(btrim(actor_name)), 0) >= 3");

                            t.HasCheckConstraint("ck_audit_events_object_type", "char_length(btrim(object_type)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_audit_events_outcome", "char_length(btrim(outcome)) BETWEEN 1 AND 32");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.Employee", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<int>("AccessFailedCount")
                        .HasColumnType("integer")
                        .HasColumnName("access_failed_count");

                    b.Property<string>("ConcurrencyStamp")
                        .IsConcurrencyToken()
                        .HasColumnType("text")
                        .HasColumnName("concurrency_stamp");

                    b.Property<string>("Email")
                        .HasMaxLength(256)
                        .HasColumnType("character varying(256)")
                        .HasColumnName("email");

                    b.Property<bool>("EmailConfirmed")
                        .HasColumnType("boolean")
                        .HasColumnName("email_confirmed");

                    b.Property<string>("FullName")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("full_name");

                    b.Property<bool>("IsActive")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("is_active");

                    b.Property<DateTime?>("LastSuccessfulLoginAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("last_successful_login_at");

                    b.Property<bool>("LockoutEnabled")
                        .HasColumnType("boolean")
                        .HasColumnName("lockout_enabled");

                    b.Property<DateTimeOffset?>("LockoutEnd")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("lockout_end");

                    b.Property<bool>("MustChangePassword")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("must_change_password");

                    b.Property<string>("NormalizedEmail")
                        .HasMaxLength(256)
                        .HasColumnType("character varying(256)")
                        .HasColumnName("normalized_email");

                    b.Property<string>("NormalizedUserName")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("normalized_user_name");

                    b.Property<string>("PasswordHash")
                        .HasColumnType("text")
                        .HasColumnName("password_hash");

                    b.Property<string>("PhoneNumber")
                        .HasColumnType("text")
                        .HasColumnName("phone_number");

                    b.Property<bool>("PhoneNumberConfirmed")
                        .HasColumnType("boolean")
                        .HasColumnName("phone_number_confirmed");

                    b.Property<string>("SecurityStamp")
                        .HasColumnType("text")
                        .HasColumnName("security_stamp");

                    b.Property<bool>("TwoFactorEnabled")
                        .HasColumnType("boolean")
                        .HasColumnName("two_factor_enabled");

                    b.Property<string>("UserName")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("user_name");

                    b.Property<uint>("Version")
                        .IsConcurrencyToken()
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("xid")
                        .HasColumnName("xmin");

                    b.HasKey("Id");

                    b.HasIndex("NormalizedEmail")
                        .HasDatabaseName("EmailIndex");

                    b.HasIndex("NormalizedUserName")
                        .IsUnique()
                        .HasDatabaseName("UserNameIndex");

                    b.ToTable("users", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_users_full_name", "char_length(btrim(full_name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_users_login", "(user_name COLLATE \"C\") ~ '^[A-Za-z0-9._-]{3,64}$'\r\nAND normalized_user_name = upper(user_name COLLATE \"C\")");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.Equipment", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<DateOnly?>("CommissionedOn")
                        .HasColumnType("date")
                        .HasColumnName("commissioned_on");

                    b.Property<string>("Condition")
                        .HasMaxLength(11)
                        .HasColumnType("character varying(11)")
                        .HasColumnName("condition");

                    b.Property<string>("ConditionNotes")
                        .HasMaxLength(1000)
                        .HasColumnType("character varying(1000)")
                        .HasColumnName("condition_notes");

                    b.Property<long?>("CustodianId")
                        .HasColumnType("bigint")
                        .HasColumnName("custodian_id");

                    b.Property<string>("InventoryNumber")
                        .HasMaxLength(32)
                        .HasColumnType("character varying(32)")
                        .HasColumnName("inventory_number");

                    b.Property<bool>("IsArchived")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(false)
                        .HasColumnName("is_archived");

                    b.Property<string>("Location")
                        .HasMaxLength(200)
                        .HasColumnType("character varying(200)")
                        .HasColumnName("location");

                    b.Property<string>("Mode")
                        .IsRequired()
                        .ValueGeneratedOnAdd()
                        .HasMaxLength(9)
                        .HasColumnType("character varying(9)")
                        .HasDefaultValue("Reference")
                        .HasColumnName("mode");

                    b.Property<string>("Model")
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("model");

                    b.Property<string>("Name")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("name");

                    b.Property<string>("NormalizedInventoryNumber")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("text")
                        .HasColumnName("normalized_inventory_number")
                        .HasComputedColumnSql("upper(regexp_replace(inventory_number COLLATE pg_catalog.\"und-x-icu\",\r\n    '^[[:space:]]+|[[:space:]]+$', '', 'g'))", true);

                    b.Property<string>("Notes")
                        .HasMaxLength(3000)
                        .HasColumnType("character varying(3000)")
                        .HasColumnName("notes");

                    b.Property<DateTime?>("ReconfirmationRequiredAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("reconfirmation_required_at");

                    b.Property<string>("SerialNumber")
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("serial_number");

                    b.Property<long?>("SiteId")
                        .HasColumnType("bigint")
                        .HasColumnName("site_id");

                    b.Property<uint>("Version")
                        .IsConcurrencyToken()
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("xid")
                        .HasColumnName("xmin");

                    b.HasKey("Id");

                    b.HasIndex("CustodianId");

                    b.HasIndex("NormalizedInventoryNumber")
                        .IsUnique()
                        .HasFilter("normalized_inventory_number IS NOT NULL");

                    b.HasIndex("SiteId", "IsArchived", "Name", "Id");

                    b.ToTable("equipment", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_equipment_condition", "condition IN ('Operational', 'Limited', 'Stopped')");

                            t.HasCheckConstraint("ck_equipment_condition_notes", "condition NOT IN ('Limited', 'Stopped') OR coalesce(char_length(btrim(condition_notes)), 0) >= 10");

                            t.HasCheckConstraint("ck_equipment_inventory_number", "normalized_inventory_number IS NULL OR char_length(normalized_inventory_number) >= 2");

                            t.HasCheckConstraint("ck_equipment_mode", "mode IN ('Reference', 'Working')");

                            t.HasCheckConstraint("ck_equipment_name", "char_length(btrim(name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_equipment_working_fields", "mode <> 'Working' OR (inventory_number IS NOT NULL AND site_id IS NOT NULL AND condition IS NOT NULL)");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.EquipmentSource", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<JsonElement>("ConfirmedFields")
                        .HasColumnType("jsonb")
                        .HasColumnName("confirmed_fields");

                    b.Property<DateOnly?>("DocumentOn")
                        .HasColumnType("date")
                        .HasColumnName("document_on");

                    b.Property<long>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<string>("Evidence")
                        .IsRequired()
                        .HasMaxLength(17)
                        .HasColumnType("character varying(17)")
                        .HasColumnName("evidence");

                    b.Property<DateOnly?>("EvidenceOn")
                        .HasColumnType("date")
                        .HasColumnName("evidence_on");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(16)
                        .HasColumnType("character varying(16)")
                        .HasColumnName("kind");

                    b.Property<string>("Locator")
                        .IsRequired()
                        .HasMaxLength(300)
                        .HasColumnType("character varying(300)")
                        .HasColumnName("locator");

                    b.Property<string>("SourceUrl")
                        .HasMaxLength(2048)
                        .HasColumnType("character varying(2048)")
                        .HasColumnName("source_url");

                    b.Property<string>("Title")
                        .IsRequired()
                        .HasMaxLength(250)
                        .HasColumnType("character varying(250)")
                        .HasColumnName("title");

                    b.Property<string>("VerificationNotes")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("verification_notes");

                    b.Property<DateTime>("VerifiedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("verified_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<long>("VerifiedById")
                        .HasColumnType("bigint")
                        .HasColumnName("verified_by_id");

                    b.HasKey("Id");

                    b.HasIndex("VerifiedById");

                    b.ToTable("equipment_sources", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_equipment_sources_confirmed_fields", "jsonb_typeof(confirmed_fields) = 'object' AND confirmed_fields <> '{}'::jsonb");

                            t.HasCheckConstraint("ck_equipment_sources_evidence", "evidence IN ('HistoricalMention', 'ProcurementNeed', 'CurrentInstance')");

                            t.HasCheckConstraint("ck_equipment_sources_kind", "kind IN ('FactoryRegister', 'Passport', 'Act', 'StaffAttestation', 'OfficialDocument', 'Procurement')");

                            t.HasCheckConstraint("ck_equipment_sources_locator", "char_length(btrim(locator)) BETWEEN 1 AND 300");

                            t.HasCheckConstraint("ck_equipment_sources_procurement", "kind <> 'Procurement' OR evidence <> 'CurrentInstance'");

                            t.HasCheckConstraint("ck_equipment_sources_title", "char_length(btrim(title)) BETWEEN 3 AND 250");

                            t.HasCheckConstraint("ck_equipment_sources_url", "source_url IS NULL OR source_url ~ '^https?://[^[:space:]]+$'");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.FaultCategory", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<string>("Code")
                        .IsRequired()
                        .HasMaxLength(30)
                        .HasColumnType("character varying(30)")
                        .HasColumnName("code");

                    b.Property<bool>("IsActive")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("is_active");

                    b.Property<string>("Name")
                        .IsRequired()
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("name");

                    b.HasKey("Id");

                    b.HasIndex("Code")
                        .IsUnique();

                    b.ToTable("fault_categories", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_fault_categories_code", "char_length(btrim(code)) BETWEEN 2 AND 30");

                            t.HasCheckConstraint("ck_fault_categories_name", "char_length(btrim(name)) BETWEEN 3 AND 100");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTask", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long?>("AssigneeId")
                        .HasColumnType("bigint")
                        .HasColumnName("assignee_id");

                    b.Property<JsonElement>("Checklist")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("jsonb")
                        .HasColumnName("checklist")
                        .HasDefaultValueSql("'[]'::jsonb");

                    b.Property<string>("CompletionNotes")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("completion_notes");

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<long>("CreatedById")
                        .HasColumnType("bigint")
                        .HasColumnName("created_by_id");

                    b.Property<long>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<DateTime?>("FinishedAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("finished_at");

                    b.Property<string>("Notes")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("notes");

                    b.Property<DateTime>("PlannedEndAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("planned_end_at")
                        .HasComputedColumnSql("((planned_start_at AT TIME ZONE 'UTC') + planned_minutes * interval '1 minute') AT TIME ZONE 'UTC'", true);

                    b.Property<int>("PlannedMinutes")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("integer")
                        .HasDefaultValue(60)
                        .HasColumnName("planned_minutes");

                    b.Property<DateTime>("PlannedStartAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("planned_start_at");

                    b.Property<long?>("RelatedTaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("related_task_id");

                    b.Property<long>("SiteId")
                        .HasColumnType("bigint")
                        .HasColumnName("site_id");

                    b.Property<DateTime?>("StartedAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("started_at");

                    b.Property<string>("Status")
                        .IsRequired()
                        .ValueGeneratedOnAdd()
                        .HasMaxLength(10)
                        .HasColumnType("character varying(10)")
                        .HasDefaultValue("Scheduled")
                        .HasColumnName("status");

                    b.Property<long?>("TemplateId")
                        .HasColumnType("bigint")
                        .HasColumnName("template_id");

                    b.Property<string>("Title")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("title");

                    b.Property<uint>("Version")
                        .IsConcurrencyToken()
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("xid")
                        .HasColumnName("xmin");

                    b.Property<string>("VoidReason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("void_reason");

                    b.Property<DateTime?>("VoidedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("voided_at");

                    b.Property<long?>("VoidedById")
                        .HasColumnType("bigint")
                        .HasColumnName("voided_by_id");

                    b.HasKey("Id");

                    b.HasIndex("CreatedById");

                    b.HasIndex("PlannedEndAt")
                        .HasFilter("voided_at IS NULL AND status IN ('Scheduled', 'InProgress')");

                    b.HasIndex("RelatedTaskId");

                    b.HasIndex("TemplateId");

                    b.HasIndex("VoidedById");

                    b.HasIndex("AssigneeId", "Status");

                    b.HasIndex("EquipmentId", "PlannedStartAt", "Id");

                    b.HasIndex("SiteId", "PlannedStartAt", "Id")
                        .HasFilter("voided_at IS NULL");

                    b.ToTable("maintenance_tasks", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_maintenance_tasks_actual_dates", "(started_at IS NULL OR started_at >= created_at)\r\nAND (finished_at IS NULL OR finished_at >= greatest(created_at, started_at))");

                            t.HasCheckConstraint("ck_maintenance_tasks_checklist", "jsonb_typeof(checklist) = 'array'");

                            t.HasCheckConstraint("ck_maintenance_tasks_completion", "(status = 'Scheduled' AND started_at IS NULL AND finished_at IS NULL AND completion_notes IS NULL)\r\nOR (status = 'InProgress' AND started_at IS NOT NULL AND finished_at IS NULL\r\n    AND assignee_id IS NOT NULL AND completion_notes IS NULL)\r\nOR (status = 'Completed' AND started_at IS NOT NULL AND finished_at IS NOT NULL\r\n    AND assignee_id IS NOT NULL AND coalesce(char_length(btrim(completion_notes)), 0) > 0)\r\nOR (status = 'Cancelled' AND finished_at IS NOT NULL AND completion_notes IS NULL)");

                            t.HasCheckConstraint("ck_maintenance_tasks_duration", "planned_minutes BETWEEN 15 AND 1440");

                            t.HasCheckConstraint("ck_maintenance_tasks_related_task", "related_task_id <> id");

                            t.HasCheckConstraint("ck_maintenance_tasks_status", "status IN ('Scheduled', 'InProgress', 'Completed', 'Cancelled')");

                            t.HasCheckConstraint("ck_maintenance_tasks_title", "char_length(btrim(title)) BETWEEN 5 AND 150");

                            t.HasCheckConstraint("ck_maintenance_tasks_void", "num_nonnulls(voided_at, voided_by_id, void_reason) IN (0, 3)\r\nAND (voided_at IS NULL OR (voided_at >= created_at AND char_length(btrim(void_reason)) > 0))");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplate", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<JsonElement>("Checklist")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("jsonb")
                        .HasColumnName("checklist")
                        .HasDefaultValueSql("'[]'::jsonb");

                    b.Property<string>("EquipmentType")
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("equipment_type");

                    b.Property<bool>("IsActive")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("is_active");

                    b.Property<string>("Name")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("name");

                    b.Property<long>("SiteId")
                        .HasColumnType("bigint")
                        .HasColumnName("site_id");

                    b.HasKey("Id");

                    b.HasIndex("SiteId", "Name")
                        .IsUnique();

                    b.ToTable("maintenance_templates", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_maintenance_templates_checklist", "jsonb_typeof(checklist) = 'array'");

                            t.HasCheckConstraint("ck_maintenance_templates_name", "char_length(btrim(name)) BETWEEN 3 AND 150");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.Notification", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<string>("EventKey")
                        .IsRequired()
                        .HasMaxLength(180)
                        .HasColumnType("character varying(180)")
                        .HasColumnName("event_key");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("kind");

                    b.Property<long?>("MaintenanceTaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("maintenance_task_id");

                    b.Property<string>("Message")
                        .IsRequired()
                        .HasMaxLength(500)
                        .HasColumnType("character varying(500)")
                        .HasColumnName("message");

                    b.Property<DateTime?>("ReadAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("read_at");

                    b.Property<long>("RecipientId")
                        .HasColumnType("bigint")
                        .HasColumnName("recipient_id");

                    b.Property<long?>("RepairRequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("repair_request_id");

                    b.HasKey("Id");

                    b.HasIndex("MaintenanceTaskId");

                    b.HasIndex("RecipientId")
                        .HasFilter("read_at IS NULL");

                    b.HasIndex("RepairRequestId");

                    b.HasIndex("RecipientId", "EventKey")
                        .IsUnique();

                    b.HasIndex("RecipientId", "CreatedAt", "Id");

                    b.ToTable("notifications", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_notifications_event_key", "char_length(btrim(event_key)) BETWEEN 1 AND 180");

                            t.HasCheckConstraint("ck_notifications_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_notifications_message", "char_length(btrim(message)) BETWEEN 1 AND 500");

                            t.HasCheckConstraint("ck_notifications_parent", "num_nonnulls(repair_request_id, maintenance_task_id) = 1");

                            t.HasCheckConstraint("ck_notifications_read_at", "read_at >= created_at");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.RepairRequest", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long?>("AssigneeId")
                        .HasColumnType("bigint")
                        .HasColumnName("assignee_id");

                    b.Property<long>("AuthorId")
                        .HasColumnType("bigint")
                        .HasColumnName("author_id");

                    b.Property<long?>("CategoryConfirmedById")
                        .HasColumnType("bigint")
                        .HasColumnName("category_confirmed_by_id");

                    b.Property<string>("CategoryNotes")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("category_notes");

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<DateTime?>("DeadlineAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("deadline_at");

                    b.Property<int>("DeadlineRevision")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("integer")
                        .HasDefaultValue(0)
                        .HasColumnName("deadline_revision");

                    b.Property<string>("Description")
                        .IsRequired()
                        .HasMaxLength(5000)
                        .HasColumnType("character varying(5000)")
                        .HasColumnName("description");

                    b.Property<string>("DistinctFaultReason")
                        .HasMaxLength(1000)
                        .HasColumnType("character varying(1000)")
                        .HasColumnName("distinct_fault_reason");

                    b.Property<long>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<string>("EquipmentName")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("equipment_name");

                    b.Property<long?>("FaultCategoryId")
                        .HasColumnType("bigint")
                        .HasColumnName("fault_category_id");

                    b.Property<string>("InventoryNumber")
                        .IsRequired()
                        .HasMaxLength(32)
                        .HasColumnType("character varying(32)")
                        .HasColumnName("inventory_number");

                    b.Property<string>("Number")
                        .IsRequired()
                        .ValueGeneratedOnAddOrUpdate()
                        .HasMaxLength(22)
                        .HasColumnType("character varying(22)")
                        .HasColumnName("number")
                        .HasComputedColumnSql("'МР-' || lpad(id::text, greatest(6, length(id::text)), '0')", true);

                    b.Property<string>("Priority")
                        .IsRequired()
                        .ValueGeneratedOnAdd()
                        .HasMaxLength(6)
                        .HasColumnType("character varying(6)")
                        .HasDefaultValue("Medium")
                        .HasColumnName("priority");

                    b.Property<long?>("RelatedRequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("related_request_id");

                    b.Property<int>("ReopenCount")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("integer")
                        .HasDefaultValue(0)
                        .HasColumnName("reopen_count");

                    b.Property<long>("SiteId")
                        .HasColumnType("bigint")
                        .HasColumnName("site_id");

                    b.Property<string>("Status")
                        .IsRequired()
                        .ValueGeneratedOnAdd()
                        .HasMaxLength(10)
                        .HasColumnType("character varying(10)")
                        .HasDefaultValue("New")
                        .HasColumnName("status");

                    b.Property<string>("Subject")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("subject");

                    b.Property<uint>("Version")
                        .IsConcurrencyToken()
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("xid")
                        .HasColumnName("xmin");

                    b.HasKey("Id");

                    b.HasIndex("AuthorId");

                    b.HasIndex("CategoryConfirmedById");

                    b.HasIndex("DeadlineAt")
                        .HasFilter("status IN ('New', 'InProgress', 'Waiting')");

                    b.HasIndex("FaultCategoryId");

                    b.HasIndex("Number")
                        .IsUnique();

                    b.HasIndex("RelatedRequestId");

                    b.HasIndex("AssigneeId", "Status");

                    b.HasIndex("CreatedAt", "Id");

                    b.HasIndex("EquipmentId", "FaultCategoryId", "Status");

                    b.HasIndex("EquipmentId", "Status", "CreatedAt", "Id");

                    b.HasIndex("SiteId", "Status", "CreatedAt", "Id");

                    b.ToTable("repair_requests", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_repair_requests_active_fields", "status NOT IN ('InProgress', 'Waiting', 'Completed', 'Closed') OR\r\n(assignee_id IS NOT NULL AND deadline_at IS NOT NULL\r\n    AND fault_category_id IS NOT NULL AND category_confirmed_by_id IS NOT NULL)");

                            t.HasCheckConstraint("ck_repair_requests_confirmed_category", "category_confirmed_by_id IS NULL OR fault_category_id IS NOT NULL");

                            t.HasCheckConstraint("ck_repair_requests_counters", "deadline_revision >= 0 AND reopen_count >= 0");

                            t.HasCheckConstraint("ck_repair_requests_deadline", "deadline_at > created_at");

                            t.HasCheckConstraint("ck_repair_requests_description", "char_length(btrim(description)) BETWEEN 20 AND 5000");

                            t.HasCheckConstraint("ck_repair_requests_equipment_name", "char_length(btrim(equipment_name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_repair_requests_inventory_number", "char_length(btrim(inventory_number)) BETWEEN 2 AND 32");

                            t.HasCheckConstraint("ck_repair_requests_priority", "priority IN ('Medium', 'Low', 'High')");

                            t.HasCheckConstraint("ck_repair_requests_related_request", "related_request_id <> id");

                            t.HasCheckConstraint("ck_repair_requests_status", "status IN ('New', 'InProgress', 'Waiting', 'Completed', 'Closed', 'Cancelled')");

                            t.HasCheckConstraint("ck_repair_requests_subject", "char_length(btrim(subject)) BETWEEN 5 AND 150");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.Site", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<string>("Code")
                        .IsRequired()
                        .HasMaxLength(20)
                        .HasColumnType("character varying(20)")
                        .HasColumnName("code");

                    b.Property<bool>("IsActive")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("is_active");

                    b.Property<string>("Name")
                        .IsRequired()
                        .HasMaxLength(100)
                        .HasColumnType("character varying(100)")
                        .HasColumnName("name");

                    b.HasKey("Id");

                    b.HasIndex("Code")
                        .IsUnique();

                    b.ToTable("sites", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_sites_code", "char_length(btrim(code)) BETWEEN 2 AND 20");

                            t.HasCheckConstraint("ck_sites_name", "char_length(btrim(name)) BETWEEN 3 AND 100");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.UserSite", b =>
                {
                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.Property<long>("SiteId")
                        .HasColumnType("bigint")
                        .HasColumnName("site_id");

                    b.HasKey("UserId", "SiteId");

                    b.HasIndex("SiteId");

                    b.ToTable("user_sites", "mars");
                });

            modelBuilder.Entity("Mars.Library.Model.WorkEvent", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long?>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<string>("ActorName")
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("actor_name");

                    b.Property<Guid?>("ClientKey")
                        .HasColumnType("uuid")
                        .HasColumnName("client_key");

                    b.Property<Guid>("CorrelationId")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("uuid")
                        .HasColumnName("correlation_id")
                        .HasDefaultValueSql("gen_random_uuid()");

                    b.Property<string>("DbTransaction")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("text")
                        .HasColumnName("db_transaction")
                        .HasDefaultValueSql("pg_current_xact_id()::text");

                    b.Property<JsonElement?>("Details")
                        .HasColumnType("jsonb")
                        .HasColumnName("details");

                    b.Property<int?>("EpisodeOrdinal")
                        .HasColumnType("integer")
                        .HasColumnName("episode_ordinal");

                    b.Property<long?>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("kind");

                    b.Property<long?>("MaintenanceTaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("maintenance_task_id");

                    b.Property<JsonElement?>("NewValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("new_values");

                    b.Property<DateTime>("OccurredAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("occurred_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<string>("OperationName")
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("operation_name");

                    b.Property<byte[]>("PayloadHash")
                        .HasColumnType("bytea")
                        .HasColumnName("payload_hash");

                    b.Property<JsonElement?>("PreviousValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("previous_values");

                    b.Property<string>("Reason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("reason");

                    b.Property<long?>("RelatedEventId")
                        .HasColumnType("bigint")
                        .HasColumnName("related_event_id");

                    b.Property<long?>("RepairRequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("repair_request_id");

                    b.Property<long?>("SubjectUserId")
                        .HasColumnType("bigint")
                        .HasColumnName("subject_user_id");

                    b.HasKey("Id");

                    b.HasIndex("OccurredAt")
                        .HasFilter("kind = 'Command'");

                    b.HasIndex("RelatedEventId")
                        .IsUnique()
                        .HasFilter("kind = 'WaitingFinished'");

                    b.HasIndex("RepairRequestId")
                        .IsUnique()
                        .HasFilter("kind = 'Created' AND repair_request_id IS NOT NULL");

                    b.HasIndex("SubjectUserId");

                    b.HasIndex("ActorId", "OperationName", "ClientKey")
                        .IsUnique()
                        .HasFilter("kind = 'Command'");

                    b.HasIndex("EquipmentId", "OccurredAt", "Id");

                    b.HasIndex("MaintenanceTaskId", "OccurredAt", "Id");

                    b.HasIndex("RepairRequestId", "EpisodeOrdinal", "Kind")
                        .IsUnique()
                        .HasFilter("kind IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance')");

                    b.HasIndex("RepairRequestId", "EpisodeOrdinal", "SubjectUserId")
                        .IsUnique()
                        .HasFilter("kind = 'Participant'");

                    b.HasIndex("RepairRequestId", "OccurredAt", "Id");

                    b.ToTable("work_events", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_work_events_command", "(kind <> 'Command' AND num_nonnulls(operation_name, client_key, payload_hash) = 0)\nOR (kind = 'Command' AND actor_id IS NOT NULL AND coalesce(char_length(btrim(operation_name)), 0) > 0\n    AND client_key IS NOT NULL AND client_key <> '00000000-0000-0000-0000-000000000000'\n    AND payload_hash IS NOT NULL AND octet_length(payload_hash) = 32 AND new_values IS NOT NULL)");

                            t.HasCheckConstraint("ck_work_events_episode", "(episode_ordinal IS NULL OR (repair_request_id IS NOT NULL AND episode_ordinal > 0))\nAND (kind NOT IN ('EpisodeStarted', 'EpisodeFinished', 'ResultSubmitted', 'Acceptance', 'Participant',\n    'WaitingStarted', 'WaitingFinished') OR episode_ordinal IS NOT NULL)\nAND (kind <> 'Participant' OR subject_user_id IS NOT NULL)");

                            t.HasCheckConstraint("ck_work_events_json", "(previous_values IS NULL OR jsonb_typeof(previous_values) = 'object')\nAND (new_values IS NULL OR jsonb_typeof(new_values) = 'object')\nAND (details IS NULL OR jsonb_typeof(details) = 'object')");

                            t.HasCheckConstraint("ck_work_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_work_events_parent", "(kind = 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 0)\nOR (kind <> 'Command' AND num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 1)");
                        });
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityRole<long>", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<string>("ConcurrencyStamp")
                        .IsConcurrencyToken()
                        .HasColumnType("text")
                        .HasColumnName("concurrency_stamp");

                    b.Property<string>("Name")
                        .IsRequired()
                        .HasMaxLength(256)
                        .HasColumnType("character varying(256)")
                        .HasColumnName("name");

                    b.Property<string>("NormalizedName")
                        .IsRequired()
                        .HasMaxLength(256)
                        .HasColumnType("character varying(256)")
                        .HasColumnName("normalized_name");

                    b.HasKey("Id");

                    b.HasIndex("NormalizedName")
                        .IsUnique()
                        .HasDatabaseName("RoleNameIndex");

                    b.ToTable("roles", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_roles_fixed_code", "(id, name) IN ((1, 'SiteMaster'), (2, 'RepairCoordinator'), (3, 'Technician'),\r\n    (4, 'Manager'), (5, 'Administrator')) AND normalized_name = upper(name COLLATE \"C\")");
                        });

                    b.HasData(
                        new
                        {
                            Id = 1L,
                            ConcurrencyStamp = "role-1",
                            Name = "SiteMaster",
                            NormalizedName = "SITEMASTER"
                        },
                        new
                        {
                            Id = 2L,
                            ConcurrencyStamp = "role-2",
                            Name = "RepairCoordinator",
                            NormalizedName = "REPAIRCOORDINATOR"
                        },
                        new
                        {
                            Id = 3L,
                            ConcurrencyStamp = "role-3",
                            Name = "Technician",
                            NormalizedName = "TECHNICIAN"
                        },
                        new
                        {
                            Id = 4L,
                            ConcurrencyStamp = "role-4",
                            Name = "Manager",
                            NormalizedName = "MANAGER"
                        },
                        new
                        {
                            Id = 5L,
                            ConcurrencyStamp = "role-5",
                            Name = "Administrator",
                            NormalizedName = "ADMINISTRATOR"
                        });
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityRoleClaim<long>", b =>
                {
                    b.Property<int>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("integer")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<int>("Id"));

                    b.Property<string>("ClaimType")
                        .HasColumnType("text")
                        .HasColumnName("claim_type");

                    b.Property<string>("ClaimValue")
                        .HasColumnType("text")
                        .HasColumnName("claim_value");

                    b.Property<long>("RoleId")
                        .HasColumnType("bigint")
                        .HasColumnName("role_id");

                    b.HasKey("Id");

                    b.HasIndex("RoleId");

                    b.ToTable("role_claims", "mars");
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserClaim<long>", b =>
                {
                    b.Property<int>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("integer")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<int>("Id"));

                    b.Property<string>("ClaimType")
                        .HasColumnType("text")
                        .HasColumnName("claim_type");

                    b.Property<string>("ClaimValue")
                        .HasColumnType("text")
                        .HasColumnName("claim_value");

                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.HasKey("Id");

                    b.HasIndex("UserId");

                    b.ToTable("user_claims", "mars");
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserLogin<long>", b =>
                {
                    b.Property<string>("LoginProvider")
                        .HasColumnType("text")
                        .HasColumnName("login_provider");

                    b.Property<string>("ProviderKey")
                        .HasColumnType("text")
                        .HasColumnName("provider_key");

                    b.Property<string>("ProviderDisplayName")
                        .HasColumnType("text")
                        .HasColumnName("provider_display_name");

                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.HasKey("LoginProvider", "ProviderKey");

                    b.HasIndex("UserId");

                    b.ToTable("user_logins", "mars");
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserRole<long>", b =>
                {
                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.Property<long>("RoleId")
                        .HasColumnType("bigint")
                        .HasColumnName("role_id");

                    b.HasKey("UserId", "RoleId");

                    b.HasIndex("RoleId");

                    b.HasIndex("UserId")
                        .IsUnique();

                    b.ToTable("user_roles", "mars");
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserToken<long>", b =>
                {
                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.Property<string>("LoginProvider")
                        .HasColumnType("text")
                        .HasColumnName("login_provider");

                    b.Property<string>("Name")
                        .HasColumnType("text")
                        .HasColumnName("name");

                    b.Property<string>("Value")
                        .HasColumnType("text")
                        .HasColumnName("value");

                    b.HasKey("UserId", "LoginProvider", "Name");

                    b.ToTable("user_tokens", "mars");
                });

            modelBuilder.Entity("Mars.Library.Model.Attachment", b =>
                {
                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.EquipmentSource", null)
                        .WithMany()
                        .HasForeignKey("EquipmentSourceId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("HiddenById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("MaintenanceTaskId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RepairRequestId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UploadedById")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.WorkEvent", null)
                        .WithMany()
                        .HasForeignKey("WorkEventId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.EquipmentSource", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId", "ConfirmationSourceId")
                        .HasPrincipalKey("EquipmentId", "Id")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.AuditEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.Equipment", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("CustodianId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Site", null)
                        .WithMany()
                        .HasForeignKey("SiteId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.EquipmentSource", b =>
                {
                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany("Sources")
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("VerifiedById")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTask", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("AssigneeId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("CreatedById")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("RelatedTaskId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Site", null)
                        .WithMany()
                        .HasForeignKey("SiteId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.MaintenanceTemplate", null)
                        .WithMany()
                        .HasForeignKey("TemplateId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("VoidedById")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplate", b =>
                {
                    b.HasOne("Mars.Library.Model.Site", null)
                        .WithMany()
                        .HasForeignKey("SiteId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.Notification", b =>
                {
                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("MaintenanceTaskId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("RecipientId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RepairRequestId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.RepairRequest", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("AssigneeId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("AuthorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("CategoryConfirmedById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.FaultCategory", null)
                        .WithMany()
                        .HasForeignKey("FaultCategoryId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RelatedRequestId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Site", null)
                        .WithMany()
                        .HasForeignKey("SiteId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.UserSite", b =>
                {
                    b.HasOne("Mars.Library.Model.Site", null)
                        .WithMany()
                        .HasForeignKey("SiteId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.WorkEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("MaintenanceTaskId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.WorkEvent", null)
                        .WithMany()
                        .HasForeignKey("RelatedEventId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany("Events")
                        .HasForeignKey("RepairRequestId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("SubjectUserId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityRoleClaim<long>", b =>
                {
                    b.HasOne("Microsoft.AspNetCore.Identity.IdentityRole<long>", null)
                        .WithMany()
                        .HasForeignKey("RoleId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserClaim<long>", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserLogin<long>", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserRole<long>", b =>
                {
                    b.HasOne("Microsoft.AspNetCore.Identity.IdentityRole<long>", null)
                        .WithMany()
                        .HasForeignKey("RoleId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Microsoft.AspNetCore.Identity.IdentityUserToken<long>", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.Equipment", b =>
                {
                    b.Navigation("Sources");
                });

            modelBuilder.Entity("Mars.Library.Model.RepairRequest", b =>
                {
                    b.Navigation("Events");
                });
#pragma warning restore 612, 618
        }
    }
}
