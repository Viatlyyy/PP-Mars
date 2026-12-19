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
    [Migration("20261201180509_InitialDatabase")]
    partial class InitialDatabase
    {
        protected override void BuildTargetModel(ModelBuilder modelBuilder)
        {
#pragma warning disable 612, 618
            modelBuilder
                .HasDefaultSchema("mars")
                .HasAnnotation("ProductVersion", "9.0.23")
                .HasAnnotation("Relational:MaxIdentifierLength", 63);

            NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);

            modelBuilder.Entity("Mars.Library.Model.Acceptance", b =>
                {
                    b.Property<long>("ResultId")
                        .HasColumnType("bigint")
                        .HasColumnName("result_id");

                    b.Property<DateTime>("DecidedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("decided_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<long>("DecidedById")
                        .HasColumnType("bigint")
                        .HasColumnName("decided_by_id");

                    b.Property<string>("Decision")
                        .IsRequired()
                        .HasMaxLength(8)
                        .HasColumnType("character varying(8)")
                        .HasColumnName("decision");

                    b.Property<string>("Notes")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("notes");

                    b.HasKey("ResultId");

                    b.HasIndex("DecidedById");

                    b.ToTable("acceptances", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_acceptances_decision", "decision IN ('Accepted', 'Returned')");

                            t.HasCheckConstraint("ck_acceptances_return_reason", "decision <> 'Returned' OR coalesce(char_length(btrim(notes)), 0) >= 10");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.AttachmentLink", b =>
                {
                    b.Property<Guid>("FileId")
                        .HasColumnType("uuid")
                        .HasColumnName("file_id");

                    b.Property<long?>("CommentId")
                        .HasColumnType("bigint")
                        .HasColumnName("comment_id");

                    b.Property<long?>("EquipmentDocumentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_document_id");

                    b.Property<long?>("EquipmentSourceId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_source_id");

                    b.Property<long?>("MaintenanceEventId")
                        .HasColumnType("bigint")
                        .HasColumnName("maintenance_event_id");

                    b.Property<long?>("RepairResultId")
                        .HasColumnType("bigint")
                        .HasColumnName("repair_result_id");

                    b.Property<long?>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.HasKey("FileId");

                    b.HasIndex("CommentId");

                    b.HasIndex("EquipmentDocumentId")
                        .IsUnique();

                    b.HasIndex("EquipmentSourceId")
                        .IsUnique();

                    b.HasIndex("MaintenanceEventId");

                    b.HasIndex("RepairResultId");

                    b.HasIndex("RequestId");

                    b.ToTable("attachment_links", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_attachment_links_one_parent", "num_nonnulls(request_id, comment_id, repair_result_id, equipment_document_id,\n    equipment_source_id, maintenance_event_id) = 1");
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

                            t.HasCheckConstraint("ck_users_login", "(user_name COLLATE \"C\") ~ '^[A-Za-z0-9._-]{3,64}$'\nAND normalized_user_name = upper(user_name COLLATE \"C\")");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.EpisodeParticipant", b =>
                {
                    b.Property<long>("EpisodeId")
                        .HasColumnType("bigint")
                        .HasColumnName("episode_id");

                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.Property<string>("Basis")
                        .IsRequired()
                        .HasMaxLength(17)
                        .HasColumnType("character varying(17)")
                        .HasColumnName("basis");

                    b.Property<DateTime>("FirstParticipatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("first_participated_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.HasKey("EpisodeId", "UserId");

                    b.HasIndex("UserId");

                    b.ToTable("episode_participants", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_episode_participants_basis", "basis IN ('Assigned', 'ActualAssignee', 'ActingCoordinator')");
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
                        .HasComputedColumnSql("upper(regexp_replace(inventory_number COLLATE pg_catalog.\"und-x-icu\",\n    '^[[:space:]]+|[[:space:]]+$', '', 'g'))", true);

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

            modelBuilder.Entity("Mars.Library.Model.EquipmentDocument", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<bool>("IsCurrent")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("boolean")
                        .HasDefaultValue(true)
                        .HasColumnName("is_current");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(11)
                        .HasColumnType("character varying(11)")
                        .HasColumnName("kind");

                    b.Property<DateTime?>("ReplacedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("replaced_at");

                    b.Property<string>("Revision")
                        .IsRequired()
                        .HasMaxLength(80)
                        .HasColumnType("character varying(80)")
                        .HasColumnName("revision");

                    b.Property<long?>("SourceId")
                        .HasColumnType("bigint")
                        .HasColumnName("source_id");

                    b.Property<string>("Title")
                        .IsRequired()
                        .HasMaxLength(200)
                        .HasColumnType("character varying(200)")
                        .HasColumnName("title");

                    b.HasKey("Id");

                    b.HasIndex("EquipmentId", "Kind")
                        .IsUnique()
                        .HasFilter("is_current AND kind IN ('Passport', 'Photo')");

                    b.HasIndex("EquipmentId", "SourceId");

                    b.ToTable("equipment_documents", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_equipment_documents_kind", "kind IN ('Passport', 'Instruction', 'Act', 'Other', 'Photo')");

                            t.HasCheckConstraint("ck_equipment_documents_photo_source", "kind <> 'Photo' OR source_id IS NOT NULL");

                            t.HasCheckConstraint("ck_equipment_documents_revision", "char_length(btrim(revision)) BETWEEN 1 AND 80");

                            t.HasCheckConstraint("ck_equipment_documents_revision_state", "is_current = (replaced_at IS NULL)");

                            t.HasCheckConstraint("ck_equipment_documents_title", "char_length(btrim(title)) BETWEEN 3 AND 200");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.EquipmentEvent", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<string>("ActorName")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("actor_name");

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

                    b.Property<long>("EquipmentId")
                        .HasColumnType("bigint")
                        .HasColumnName("equipment_id");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("kind");

                    b.Property<JsonElement?>("NewValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("new_values");

                    b.Property<DateTime>("OccurredAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("occurred_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<JsonElement?>("PreviousValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("previous_values");

                    b.Property<string>("Reason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("reason");

                    b.HasKey("Id");

                    b.HasIndex("ActorId");

                    b.HasIndex("EquipmentId", "OccurredAt", "Id");

                    b.ToTable("equipment_events", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_equipment_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_equipment_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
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

            modelBuilder.Entity("Mars.Library.Model.MaintenanceEvent", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<string>("ActorName")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("actor_name");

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

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("kind");

                    b.Property<JsonElement?>("NewValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("new_values");

                    b.Property<DateTime>("OccurredAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("occurred_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<JsonElement?>("PreviousValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("previous_values");

                    b.Property<string>("Reason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("reason");

                    b.Property<long>("TaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("task_id");

                    b.HasKey("Id");

                    b.HasIndex("ActorId");

                    b.HasIndex("TaskId", "OccurredAt", "Id");

                    b.ToTable("maintenance_events", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_maintenance_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_maintenance_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceItem", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<string>("Description")
                        .IsRequired()
                        .HasMaxLength(250)
                        .HasColumnType("character varying(250)")
                        .HasColumnName("description");

                    b.Property<string>("Explanation")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("explanation");

                    b.Property<DateTime?>("MarkedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("marked_at");

                    b.Property<long?>("MarkedById")
                        .HasColumnType("bigint")
                        .HasColumnName("marked_by_id");

                    b.Property<string>("Outcome")
                        .HasMaxLength(13)
                        .HasColumnType("character varying(13)")
                        .HasColumnName("outcome");

                    b.Property<int>("Position")
                        .HasColumnType("integer")
                        .HasColumnName("position");

                    b.Property<long?>("RepairRequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("repair_request_id");

                    b.Property<long>("TaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("task_id");

                    b.HasKey("Id");

                    b.HasIndex("MarkedById");

                    b.HasIndex("RepairRequestId");

                    b.HasIndex("TaskId", "Position")
                        .IsUnique();

                    b.ToTable("maintenance_items", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_maintenance_items_description", "char_length(btrim(description)) BETWEEN 3 AND 250");

                            t.HasCheckConstraint("ck_maintenance_items_explanation", "outcome NOT IN ('NotApplicable', 'Issue') OR coalesce(char_length(btrim(explanation)), 0) > 0");

                            t.HasCheckConstraint("ck_maintenance_items_issue_link", "repair_request_id IS NULL OR coalesce(outcome = 'Issue', false)");

                            t.HasCheckConstraint("ck_maintenance_items_mark", "num_nonnulls(outcome, marked_by_id, marked_at) IN (0, 3)");

                            t.HasCheckConstraint("ck_maintenance_items_outcome", "outcome IN ('Done', 'NotApplicable', 'Issue')");

                            t.HasCheckConstraint("ck_maintenance_items_position", "position BETWEEN 1 AND 30");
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
                            t.HasCheckConstraint("ck_maintenance_tasks_actual_dates", "(started_at IS NULL OR started_at >= created_at)\nAND (finished_at IS NULL OR finished_at >= greatest(created_at, started_at))");

                            t.HasCheckConstraint("ck_maintenance_tasks_completion", "(status = 'Scheduled' AND started_at IS NULL AND finished_at IS NULL AND completion_notes IS NULL)\nOR (status = 'InProgress' AND started_at IS NOT NULL AND finished_at IS NULL\n    AND assignee_id IS NOT NULL AND completion_notes IS NULL)\nOR (status = 'Completed' AND started_at IS NOT NULL AND finished_at IS NOT NULL\n    AND assignee_id IS NOT NULL AND coalesce(char_length(btrim(completion_notes)), 0) > 0)\nOR (status = 'Cancelled' AND finished_at IS NOT NULL AND completion_notes IS NULL)");

                            t.HasCheckConstraint("ck_maintenance_tasks_duration", "planned_minutes BETWEEN 15 AND 1440");

                            t.HasCheckConstraint("ck_maintenance_tasks_related_task", "related_task_id <> id");

                            t.HasCheckConstraint("ck_maintenance_tasks_status", "status IN ('Scheduled', 'InProgress', 'Completed', 'Cancelled')");

                            t.HasCheckConstraint("ck_maintenance_tasks_title", "char_length(btrim(title)) BETWEEN 5 AND 150");

                            t.HasCheckConstraint("ck_maintenance_tasks_void", "num_nonnulls(voided_at, voided_by_id, void_reason) IN (0, 3)\nAND (voided_at IS NULL OR (voided_at >= created_at AND char_length(btrim(void_reason)) > 0))");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplate", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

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
                            t.HasCheckConstraint("ck_maintenance_templates_name", "char_length(btrim(name)) BETWEEN 3 AND 150");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplateItem", b =>
                {
                    b.Property<long>("TemplateId")
                        .HasColumnType("bigint")
                        .HasColumnName("template_id");

                    b.Property<int>("Position")
                        .HasColumnType("integer")
                        .HasColumnName("position");

                    b.Property<string>("Description")
                        .IsRequired()
                        .HasMaxLength(250)
                        .HasColumnType("character varying(250)")
                        .HasColumnName("description");

                    b.HasKey("TemplateId", "Position");

                    b.ToTable("maintenance_template_items", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_maintenance_template_items_description", "char_length(btrim(description)) BETWEEN 3 AND 250");

                            t.HasCheckConstraint("ck_maintenance_template_items_position", "position BETWEEN 1 AND 30");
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

                    b.Property<string>("Message")
                        .IsRequired()
                        .HasMaxLength(500)
                        .HasColumnType("character varying(500)")
                        .HasColumnName("message");

                    b.Property<long>("OutboxId")
                        .HasColumnType("bigint")
                        .HasColumnName("outbox_id");

                    b.Property<DateTime?>("ReadAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("read_at");

                    b.Property<long>("RecipientId")
                        .HasColumnType("bigint")
                        .HasColumnName("recipient_id");

                    b.HasKey("Id");

                    b.HasIndex("OutboxId");

                    b.HasIndex("RecipientId")
                        .HasFilter("read_at IS NULL");

                    b.HasIndex("RecipientId", "OutboxId")
                        .IsUnique();

                    b.HasIndex("RecipientId", "CreatedAt", "Id");

                    b.ToTable("notifications", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_notifications_message", "char_length(btrim(message)) BETWEEN 1 AND 500");

                            t.HasCheckConstraint("ck_notifications_read_at", "read_at >= created_at");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.NotificationOutbox", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long?>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<int>("Attempts")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("integer")
                        .HasDefaultValue(0)
                        .HasColumnName("attempts");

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

                    b.Property<DateTime>("NextAttemptAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("next_attempt_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<JsonElement?>("Payload")
                        .HasColumnType("jsonb")
                        .HasColumnName("payload");

                    b.Property<DateTime?>("ProcessedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("processed_at");

                    b.Property<long?>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.Property<long?>("TaskId")
                        .HasColumnType("bigint")
                        .HasColumnName("task_id");

                    b.HasKey("Id");

                    b.HasIndex("ActorId");

                    b.HasIndex("EventKey")
                        .IsUnique();

                    b.HasIndex("RequestId");

                    b.HasIndex("TaskId");

                    b.HasIndex("NextAttemptAt", "Id")
                        .HasFilter("processed_at IS NULL");

                    b.ToTable("notification_outbox", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_notification_outbox_attempts", "attempts >= 0 AND next_attempt_at >= created_at AND processed_at >= created_at OR attempts >= 0 AND next_attempt_at >= created_at AND processed_at IS NULL");

                            t.HasCheckConstraint("ck_notification_outbox_event_key", "char_length(btrim(event_key)) BETWEEN 1 AND 180");

                            t.HasCheckConstraint("ck_notification_outbox_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_notification_outbox_parent", "num_nonnulls(request_id, task_id) = 1");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.OperationKey", b =>
                {
                    b.Property<long>("UserId")
                        .HasColumnType("bigint")
                        .HasColumnName("user_id");

                    b.Property<string>("Operation")
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("operation");

                    b.Property<Guid>("Key")
                        .HasColumnType("uuid")
                        .HasColumnName("key");

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<DateTime>("ExpiresAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("expires_at")
                        .HasComputedColumnSql("((created_at AT TIME ZONE 'UTC') + interval '24 hours') AT TIME ZONE 'UTC'", true);

                    b.Property<byte[]>("PayloadHash")
                        .IsRequired()
                        .HasColumnType("bytea")
                        .HasColumnName("payload_hash");

                    b.Property<JsonElement?>("Result")
                        .HasColumnType("jsonb")
                        .HasColumnName("result");

                    b.HasKey("UserId", "Operation", "Key");

                    b.HasIndex("ExpiresAt");

                    b.ToTable("operation_keys", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_operation_keys_hash", "octet_length(payload_hash) = 32");

                            t.HasCheckConstraint("ck_operation_keys_key", "key <> '00000000-0000-0000-0000-000000000000'");

                            t.HasCheckConstraint("ck_operation_keys_operation", "char_length(btrim(operation)) BETWEEN 1 AND 64");

                            t.HasCheckConstraint("ck_operation_keys_result", "result IS NULL OR jsonb_typeof(result) = 'object'");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.RepairEpisode", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("ActualAssigneeId")
                        .HasColumnType("bigint")
                        .HasColumnName("actual_assignee_id");

                    b.Property<DateTime?>("EndedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("ended_at");

                    b.Property<long?>("EndedById")
                        .HasColumnType("bigint")
                        .HasColumnName("ended_by_id");

                    b.Property<int>("Ordinal")
                        .HasColumnType("integer")
                        .HasColumnName("ordinal");

                    b.Property<string>("Outcome")
                        .HasMaxLength(9)
                        .HasColumnType("character varying(9)")
                        .HasColumnName("outcome");

                    b.Property<long>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.Property<DateTime>("StartedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("started_at");

                    b.HasKey("Id");

                    b.HasIndex("ActualAssigneeId");

                    b.HasIndex("EndedById");

                    b.HasIndex("RequestId")
                        .IsUnique()
                        .HasFilter("ended_at IS NULL");

                    b.ToTable("repair_episodes", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_repair_episodes_dates", "ended_at >= started_at");

                            t.HasCheckConstraint("ck_repair_episodes_end", "num_nonnulls(ended_at, ended_by_id, outcome) IN (0, 3)");

                            t.HasCheckConstraint("ck_repair_episodes_ordinal", "ordinal > 0");

                            t.HasCheckConstraint("ck_repair_episodes_outcome", "outcome IN ('Submitted', 'Cancelled')");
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
                            t.HasCheckConstraint("ck_repair_requests_active_fields", "status NOT IN ('InProgress', 'Waiting', 'Completed', 'Closed') OR\n(assignee_id IS NOT NULL AND deadline_at IS NOT NULL\n    AND fault_category_id IS NOT NULL AND category_confirmed_by_id IS NOT NULL)");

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

            modelBuilder.Entity("Mars.Library.Model.RepairResult", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("AuthorId")
                        .HasColumnType("bigint")
                        .HasColumnName("author_id");

                    b.Property<string>("Cause")
                        .IsRequired()
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("cause");

                    b.Property<long>("EpisodeId")
                        .HasColumnType("bigint")
                        .HasColumnName("episode_id");

                    b.Property<long>("FaultCategoryId")
                        .HasColumnType("bigint")
                        .HasColumnName("fault_category_id");

                    b.Property<string>("ObservedCondition")
                        .IsRequired()
                        .HasMaxLength(11)
                        .HasColumnType("character varying(11)")
                        .HasColumnName("observed_condition");

                    b.Property<string>("Outcome")
                        .IsRequired()
                        .HasMaxLength(12)
                        .HasColumnType("character varying(12)")
                        .HasColumnName("outcome");

                    b.Property<string>("Recommendations")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("recommendations");

                    b.Property<DateTime>("SubmittedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("submitted_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<string>("WorkPerformed")
                        .IsRequired()
                        .HasMaxLength(5000)
                        .HasColumnType("character varying(5000)")
                        .HasColumnName("work_performed");

                    b.HasKey("Id");

                    b.HasIndex("AuthorId");

                    b.HasIndex("EpisodeId")
                        .IsUnique();

                    b.HasIndex("FaultCategoryId");

                    b.ToTable("repair_results", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_repair_results_cause", "char_length(btrim(cause)) BETWEEN 10 AND 2000");

                            t.HasCheckConstraint("ck_repair_results_observed_condition", "observed_condition IN ('Operational', 'Limited', 'Stopped')");

                            t.HasCheckConstraint("ck_repair_results_outcome", "outcome IN ('Resolved', 'NotConfirmed')");

                            t.HasCheckConstraint("ck_repair_results_work_performed", "char_length(btrim(work_performed)) BETWEEN 20 AND 5000");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.ReportSnapshot", b =>
                {
                    b.Property<Guid>("Id")
                        .HasColumnType("uuid")
                        .HasColumnName("id");

                    b.Property<JsonElement>("Aggregates")
                        .HasColumnType("jsonb")
                        .HasColumnName("aggregates");

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<DateTime>("ExpiresAt")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("expires_at")
                        .HasComputedColumnSql("((created_at AT TIME ZONE 'UTC') + interval '30 minutes') AT TIME ZONE 'UTC'", true);

                    b.Property<JsonElement>("Filters")
                        .HasColumnType("jsonb")
                        .HasColumnName("filters");

                    b.Property<int>("FormatVersion")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("integer")
                        .HasDefaultValue(1)
                        .HasColumnName("format_version");

                    b.Property<long>("OwnerId")
                        .HasColumnType("bigint")
                        .HasColumnName("owner_id");

                    b.Property<JsonElement>("Rows")
                        .HasColumnType("jsonb")
                        .HasColumnName("rows");

                    b.HasKey("Id");

                    b.HasIndex("ExpiresAt");

                    b.HasIndex("OwnerId");

                    b.ToTable("report_snapshots", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_report_snapshots_shape", "format_version > 0 AND jsonb_typeof(filters) = 'object'\nAND jsonb_typeof(rows) = 'array' AND jsonb_typeof(aggregates) = 'object'");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.RequestComment", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("AuthorId")
                        .HasColumnType("bigint")
                        .HasColumnName("author_id");

                    b.Property<string>("Body")
                        .HasMaxLength(3000)
                        .HasColumnType("character varying(3000)")
                        .HasColumnName("body");

                    b.Property<long?>("CorrectsCommentId")
                        .HasColumnType("bigint")
                        .HasColumnName("corrects_comment_id");

                    b.Property<DateTime>("CreatedAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("created_at")
                        .HasDefaultValueSql("statement_timestamp()");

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

                    b.Property<long>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.HasKey("Id");

                    b.HasIndex("AuthorId");

                    b.HasIndex("HiddenById");

                    b.HasIndex("RequestId", "CorrectsCommentId");

                    b.HasIndex("RequestId", "CreatedAt", "Id");

                    b.ToTable("request_comments", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_request_comments_correction", "corrects_comment_id <> id");

                            t.HasCheckConstraint("ck_request_comments_hidden", "num_nonnulls(hidden_at, hidden_by_id, hidden_reason) IN (0, 3)\nAND (hidden_at IS NULL OR (hidden_at >= created_at AND char_length(btrim(hidden_reason)) > 0))");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.RequestDeadline", b =>
                {
                    b.Property<long>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.Property<int>("Revision")
                        .HasColumnType("integer")
                        .HasColumnName("revision");

                    b.Property<DateTime>("DueAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("due_at");

                    b.Property<DateTime>("EffectiveAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("effective_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<DateTime?>("EndedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("ended_at");

                    b.Property<bool?>("WasOverdue")
                        .ValueGeneratedOnAddOrUpdate()
                        .HasColumnType("boolean")
                        .HasColumnName("was_overdue")
                        .HasComputedColumnSql("ended_at > due_at", true);

                    b.HasKey("RequestId", "Revision");

                    b.HasIndex("RequestId")
                        .IsUnique()
                        .HasFilter("ended_at IS NULL");

                    b.ToTable("request_deadlines", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_request_deadlines_effective_dates", "ended_at >= effective_at");

                            t.HasCheckConstraint("ck_request_deadlines_revision", "revision > 0");
                        });
                });

            modelBuilder.Entity("Mars.Library.Model.RequestEvent", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<long>("ActorId")
                        .HasColumnType("bigint")
                        .HasColumnName("actor_id");

                    b.Property<string>("ActorName")
                        .IsRequired()
                        .HasMaxLength(150)
                        .HasColumnType("character varying(150)")
                        .HasColumnName("actor_name");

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

                    b.Property<int?>("EpisodeOrdinal")
                        .HasColumnType("integer")
                        .HasColumnName("episode_ordinal");

                    b.Property<string>("Kind")
                        .IsRequired()
                        .HasMaxLength(64)
                        .HasColumnType("character varying(64)")
                        .HasColumnName("kind");

                    b.Property<JsonElement?>("NewValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("new_values");

                    b.Property<DateTime>("OccurredAt")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("occurred_at")
                        .HasDefaultValueSql("statement_timestamp()");

                    b.Property<JsonElement?>("PreviousValues")
                        .HasColumnType("jsonb")
                        .HasColumnName("previous_values");

                    b.Property<string>("Reason")
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("reason");

                    b.Property<long>("RequestId")
                        .HasColumnType("bigint")
                        .HasColumnName("request_id");

                    b.HasKey("Id");

                    b.HasIndex("ActorId");

                    b.HasIndex("RequestId")
                        .IsUnique()
                        .HasFilter("kind = 'Created'");

                    b.HasIndex("RequestId", "EpisodeOrdinal");

                    b.HasIndex("RequestId", "OccurredAt", "Id");

                    b.ToTable("request_events", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_request_events_actor_name", "char_length(btrim(actor_name)) BETWEEN 3 AND 150");

                            t.HasCheckConstraint("ck_request_events_kind", "char_length(btrim(kind)) BETWEEN 1 AND 64");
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

            modelBuilder.Entity("Mars.Library.Model.StoredFile", b =>
                {
                    b.Property<Guid>("Id")
                        .HasColumnType("uuid")
                        .HasColumnName("id");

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

                    b.HasKey("Id");

                    b.HasIndex("HiddenById");

                    b.HasIndex("UploadedAt")
                        .HasFilter("state = 'Temporary'");

                    b.HasIndex("UploadedById");

                    b.ToTable("stored_files", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_stored_files_hidden", "(state <> 'Hidden' AND num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)\nOR (state = 'Hidden' AND hidden_at IS NOT NULL AND hidden_at >= uploaded_at\n    AND hidden_by_id IS NOT NULL AND coalesce(char_length(btrim(hidden_reason)), 0) > 0)");

                            t.HasCheckConstraint("ck_stored_files_media_type", "media_type IN ('application/pdf', 'image/jpeg', 'image/png')");

                            t.HasCheckConstraint("ck_stored_files_original_name", "char_length(btrim(original_name)) BETWEEN 1 AND 180");

                            t.HasCheckConstraint("ck_stored_files_sha256", "octet_length(sha256) = 32");

                            t.HasCheckConstraint("ck_stored_files_size", "size_bytes BETWEEN 1 AND 20971520");

                            t.HasCheckConstraint("ck_stored_files_state", "state IN ('Temporary', 'Ready', 'Hidden')");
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

            modelBuilder.Entity("Mars.Library.Model.WaitingInterval", b =>
                {
                    b.Property<long>("Id")
                        .ValueGeneratedOnAdd()
                        .HasColumnType("bigint")
                        .HasColumnName("id");

                    NpgsqlPropertyBuilderExtensions.UseIdentityByDefaultColumn(b.Property<long>("Id"));

                    b.Property<DateTime?>("EndedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("ended_at");

                    b.Property<long>("EpisodeId")
                        .HasColumnType("bigint")
                        .HasColumnName("episode_id");

                    b.Property<string>("Explanation")
                        .IsRequired()
                        .HasMaxLength(2000)
                        .HasColumnType("character varying(2000)")
                        .HasColumnName("explanation");

                    b.Property<string>("Reason")
                        .IsRequired()
                        .HasMaxLength(15)
                        .HasColumnType("character varying(15)")
                        .HasColumnName("reason");

                    b.Property<DateTime>("StartedAt")
                        .HasColumnType("timestamp with time zone")
                        .HasColumnName("started_at");

                    b.HasKey("Id");

                    b.HasIndex("EpisodeId")
                        .IsUnique()
                        .HasFilter("ended_at IS NULL");

                    b.HasIndex("EpisodeId", "StartedAt");

                    b.ToTable("waiting_intervals", "mars", t =>
                        {
                            t.HasCheckConstraint("ck_waiting_intervals_dates", "ended_at >= started_at");

                            t.HasCheckConstraint("ck_waiting_intervals_explanation", "char_length(btrim(explanation)) BETWEEN 1 AND 2000");

                            t.HasCheckConstraint("ck_waiting_intervals_reason", "reason IN ('Parts', 'ExternalWork', 'Approval', 'EquipmentAccess', 'Other')");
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
                            t.HasCheckConstraint("ck_roles_fixed_code", "(id, name) IN ((1, 'SiteMaster'), (2, 'RepairCoordinator'), (3, 'Technician'),\n    (4, 'Manager'), (5, 'Administrator')) AND normalized_name = upper(name COLLATE \"C\")");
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

            modelBuilder.Entity("Mars.Library.Model.Acceptance", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("DecidedById")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RepairResult", null)
                        .WithOne()
                        .HasForeignKey("Mars.Library.Model.Acceptance", "ResultId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.AttachmentLink", b =>
                {
                    b.HasOne("Mars.Library.Model.RequestComment", null)
                        .WithMany()
                        .HasForeignKey("CommentId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.EquipmentDocument", null)
                        .WithOne()
                        .HasForeignKey("Mars.Library.Model.AttachmentLink", "EquipmentDocumentId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.EquipmentSource", null)
                        .WithOne()
                        .HasForeignKey("Mars.Library.Model.AttachmentLink", "EquipmentSourceId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.StoredFile", null)
                        .WithOne()
                        .HasForeignKey("Mars.Library.Model.AttachmentLink", "FileId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.MaintenanceEvent", null)
                        .WithMany()
                        .HasForeignKey("MaintenanceEventId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairResult", null)
                        .WithMany()
                        .HasForeignKey("RepairResultId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.AuditEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.EpisodeParticipant", b =>
                {
                    b.HasOne("Mars.Library.Model.RepairEpisode", null)
                        .WithMany()
                        .HasForeignKey("EpisodeId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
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

            modelBuilder.Entity("Mars.Library.Model.EquipmentDocument", b =>
                {
                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.EquipmentSource", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId", "SourceId")
                        .HasPrincipalKey("EquipmentId", "Id")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.EquipmentEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Equipment", null)
                        .WithMany()
                        .HasForeignKey("EquipmentId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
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

            modelBuilder.Entity("Mars.Library.Model.MaintenanceEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("TaskId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceItem", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("MarkedById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RepairRequestId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany("Items")
                        .HasForeignKey("TaskId")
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

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplateItem", b =>
                {
                    b.HasOne("Mars.Library.Model.MaintenanceTemplate", null)
                        .WithMany("Items")
                        .HasForeignKey("TemplateId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.Notification", b =>
                {
                    b.HasOne("Mars.Library.Model.NotificationOutbox", null)
                        .WithMany()
                        .HasForeignKey("OutboxId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("RecipientId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.NotificationOutbox", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.MaintenanceTask", null)
                        .WithMany()
                        .HasForeignKey("TaskId")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.OperationKey", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UserId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.RepairEpisode", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActualAssigneeId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("EndedById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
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

            modelBuilder.Entity("Mars.Library.Model.RepairResult", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("AuthorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RepairEpisode", null)
                        .WithOne()
                        .HasForeignKey("Mars.Library.Model.RepairResult", "EpisodeId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.FaultCategory", null)
                        .WithMany()
                        .HasForeignKey("FaultCategoryId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.ReportSnapshot", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("OwnerId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.RequestComment", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("AuthorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("HiddenById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RequestComment", null)
                        .WithMany()
                        .HasForeignKey("RequestId", "CorrectsCommentId")
                        .HasPrincipalKey("RequestId", "Id")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.RequestDeadline", b =>
                {
                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany()
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
                });

            modelBuilder.Entity("Mars.Library.Model.RequestEvent", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("ActorId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RepairRequest", null)
                        .WithMany("Events")
                        .HasForeignKey("RequestId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();

                    b.HasOne("Mars.Library.Model.RepairEpisode", null)
                        .WithMany()
                        .HasForeignKey("RequestId", "EpisodeOrdinal")
                        .HasPrincipalKey("RequestId", "Ordinal")
                        .OnDelete(DeleteBehavior.Restrict);
                });

            modelBuilder.Entity("Mars.Library.Model.StoredFile", b =>
                {
                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("HiddenById")
                        .OnDelete(DeleteBehavior.Restrict);

                    b.HasOne("Mars.Library.Model.Employee", null)
                        .WithMany()
                        .HasForeignKey("UploadedById")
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

            modelBuilder.Entity("Mars.Library.Model.WaitingInterval", b =>
                {
                    b.HasOne("Mars.Library.Model.RepairEpisode", null)
                        .WithMany()
                        .HasForeignKey("EpisodeId")
                        .OnDelete(DeleteBehavior.Restrict)
                        .IsRequired();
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

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTask", b =>
                {
                    b.Navigation("Items");
                });

            modelBuilder.Entity("Mars.Library.Model.MaintenanceTemplate", b =>
                {
                    b.Navigation("Items");
                });

            modelBuilder.Entity("Mars.Library.Model.RepairRequest", b =>
                {
                    b.Navigation("Events");
                });
#pragma warning restore 612, 618
        }
    }
}
