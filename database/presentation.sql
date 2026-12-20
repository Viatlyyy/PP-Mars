SET LOCAL search_path = pg_catalog;
DO $target$
BEGIN
 IF current_database() <> 'mars_presentation' THEN
  RAISE EXCEPTION 'Choose the new database mars_presentation. Wrong database: %', current_database();
 END IF;
 IF current_setting('server_version_num')::int < 170000 THEN
  RAISE EXCEPTION 'Use PostgreSQL 17 or 18 for this restore.';
 END IF;
 IF current_setting('server_encoding') <> 'UTF8' THEN
  RAISE EXCEPTION 'Choose a new UTF8 database.';
 END IF;
 IF to_regnamespace('mars') IS NOT NULL OR EXISTS(
  SELECT 1 FROM pg_namespace WHERE nspname NOT IN ('pg_catalog', 'information_schema','public') AND nspname NOT LIKE 'pg_%'
 ) OR EXISTS (SELECT 1 FROM pg_class WHERE relnamespace='public'::regnamespace)
 OR EXISTS (SELECT 1 FROM pg_proc WHERE pronamespace='public'::regnamespace)
 OR EXISTS (SELECT 1 FROM pg_type WHERE typnamespace='public'::regnamespace)
 OR EXISTS (SELECT 1 FROM pg_largeobject_metadata) THEN
  RAISE EXCEPTION 'Database is not empty. Import refused.';
 END IF;
END $target$;

SET LOCAL client_encoding = 'UTF8';
SET LOCAL standard_conforming_strings = on;
SELECT pg_catalog.set_config('search_path', '', true);
SET LOCAL check_function_bodies = false;
SET LOCAL xmloption = content;
SET LOCAL client_min_messages = warning;

CREATE SCHEMA mars;

CREATE FUNCTION mars.assert_change_history() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    old_data jsonb := to_jsonb(OLD);
    new_data jsonb := to_jsonb(NEW);
    transaction_id text := pg_current_xact_id()::text;
    equipment_key bigint := CASE WHEN TG_TABLE_NAME = 'equipment' THEN NEW.id END;
    repair_key bigint := CASE WHEN TG_TABLE_NAME = 'repair_requests' THEN NEW.id END;
    task_key bigint := CASE WHEN TG_TABLE_NAME = 'maintenance_tasks' THEN NEW.id END;
    change record;
BEGIN
    FOR change IN
        SELECT * FROM (VALUES
            ('equipment', 'ModeChanged', 'mode',
                CASE WHEN new_data ->> 'mode' = 'Reference' THEN 1 ELSE 0 END, 2000, true),
            ('equipment', 'ArchiveChanged', 'is_archived', 1, 2000, true),
            ('equipment', 'SiteChanged', 'site_id',
                CASE WHEN old_data ->> 'site_id' IS NOT NULL THEN 1 ELSE 0 END, 2000,
                old_data ->> 'site_id' IS NOT NULL OR old_data ->> 'mode' = 'Working'),
            ('equipment', 'InventoryChanged', 'inventory_number', 1, 2000,
                old_data ->> 'inventory_number' IS NOT NULL),
            ('equipment', 'ConditionChanged', 'condition', 0, 2000,
                old_data ->> 'mode' = 'Working'),
            ('repair_requests', 'StatusChanged', 'status',
                CASE WHEN new_data ->> 'status' = 'Cancelled'
                    OR (old_data ->> 'status', new_data ->> 'status') IN (('Closed', 'New'), ('Waiting', 'Completed'))
                    THEN 1 ELSE 0 END, 2000, true),
            ('repair_requests', 'AssignmentChanged', 'assignee_id', 1, 2000,
                old_data ->> 'assignee_id' IS NOT NULL AND new_data ->> 'assignee_id' IS NOT NULL),
            ('repair_requests', 'DeadlineChanged', 'deadline_at', 10, 1000,
                old_data ->> 'deadline_at' IS NOT NULL AND new_data ->> 'deadline_at' IS NOT NULL),
            ('repair_requests', 'CategoryChanged', 'fault_category_id', 1, 2000,
                old_data ->> 'status' IN ('InProgress', 'Waiting')),
            ('maintenance_tasks', 'StatusChanged', 'status',
                CASE WHEN new_data ->> 'status' = 'Cancelled' THEN 1 ELSE 0 END, 2000, true),
            ('maintenance_tasks', 'PlanChanged', 'planned_start_at', 1, 2000, true),
            ('maintenance_tasks', 'PlanChanged', 'planned_minutes', 1, 2000, true),
            ('maintenance_tasks', 'AssignmentChanged', 'assignee_id', 1, 2000,
                old_data ->> 'assignee_id' IS NOT NULL),
            ('maintenance_tasks', 'Voided', 'voided_at', 1, 2000, true)
        ) AS required(entity, kind, changed_field, min_reason, max_reason, applies)
        WHERE entity = TG_TABLE_NAME AND applies
          AND (old_data -> changed_field) IS DISTINCT FROM (new_data -> changed_field)
    LOOP
        IF NOT EXISTS (
            SELECT FROM work_events event
            WHERE (event.equipment_id = equipment_key OR event.repair_request_id = repair_key
                OR event.maintenance_task_id = task_key)
                AND event.kind = change.kind AND event.db_transaction = transaction_id
                AND event.occurred_at >= transaction_timestamp()
                AND jsonb_typeof(event.previous_values) = 'object' AND jsonb_typeof(event.new_values) = 'object'
                AND event.previous_values ? change.changed_field AND event.new_values ? change.changed_field
                AND CASE WHEN change.changed_field IN ('deadline_at', 'planned_start_at', 'voided_at') THEN
                    (event.previous_values ->> change.changed_field)::timestamptz
                        IS NOT DISTINCT FROM (old_data ->> change.changed_field)::timestamptz
                    AND (event.new_values ->> change.changed_field)::timestamptz
                        IS NOT DISTINCT FROM (new_data ->> change.changed_field)::timestamptz
                ELSE event.previous_values -> change.changed_field = old_data -> change.changed_field
                    AND event.new_values -> change.changed_field = new_data -> change.changed_field END
                AND coalesce(char_length(btrim(event.reason)), 0) BETWEEN change.min_reason AND change.max_reason
        ) THEN
            RAISE EXCEPTION 'Change of % requires a matching % history event', change.changed_field, change.kind
                USING ERRCODE = '23514';
        END IF;
    END LOOP;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.assert_compact_content() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    IF TG_TABLE_NAME = 'equipment_sources' THEN
        IF NEW.source_url IS NULL AND NOT EXISTS (SELECT FROM attachments WHERE equipment_source_id = NEW.id) THEN
            RAISE EXCEPTION 'Evidence requires a URL or a confirmed file' USING ERRCODE = '23514';
        END IF;
    ELSE
        IF NEW.kind = 'Comment' AND coalesce(char_length(btrim(NEW.new_values ->> 'body')), 0) = 0
            AND NOT EXISTS (SELECT FROM attachments WHERE work_event_id = NEW.id) THEN
            RAISE EXCEPTION 'A comment without text needs a confirmed attachment' USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.assert_compact_repair() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    request_id_check bigint;
    current_status text;
    author bigint;
    latest integer;
    ended work_events%ROWTYPE;
    result work_events%ROWTYPE;
    decision text;
    waiting boolean;
    active boolean;
BEGIN
    IF TG_TABLE_NAME = 'repair_requests' THEN
        request_id_check := NEW.id;
    ELSE
        request_id_check := NEW.repair_request_id;
    END IF;
    IF request_id_check IS NULL THEN RETURN NULL; END IF;

    SELECT status, author_id INTO current_status, author FROM repair_requests WHERE id = request_id_check FOR NO KEY UPDATE;
    IF NOT EXISTS (SELECT FROM work_events WHERE repair_request_id = request_id_check
        AND kind = 'Created' AND actor_id = author) THEN
        RAISE EXCEPTION 'Repair request requires its initial creation event' USING ERRCODE = '23514';
    END IF;

    SELECT max(episode_ordinal) INTO latest FROM work_events
        WHERE repair_request_id = request_id_check AND kind = 'EpisodeStarted';
    IF latest IS NULL AND current_status IN ('New', 'Cancelled') AND TG_TABLE_NAME = 'repair_requests' THEN
        IF TG_OP = 'INSERT' OR OLD.status IN ('New', 'Cancelled') THEN
            RETURN NULL;
        END IF;
    END IF;
    IF TG_TABLE_NAME = 'work_events' THEN
        IF NEW.episode_ordinal IS NOT NULL AND NEW.episode_ordinal IS DISTINCT FROM latest THEN
            SELECT * INTO ended FROM work_events WHERE repair_request_id = request_id_check
                AND kind = 'EpisodeFinished' AND episode_ordinal = NEW.episode_ordinal;
            SELECT * INTO result FROM work_events WHERE repair_request_id = request_id_check
                AND kind = 'ResultSubmitted' AND episode_ordinal = NEW.episode_ordinal;
            IF ended.id IS NULL OR (result.id IS NOT NULL) <> coalesce(ended.new_values ->> 'outcome' = 'Submitted', false)
                OR (result.id IS NOT NULL AND result.occurred_at <> ended.occurred_at)
                OR EXISTS (SELECT FROM work_events started WHERE started.repair_request_id = request_id_check
                    AND started.kind = 'WaitingStarted' AND started.episode_ordinal = NEW.episode_ordinal
                    AND NOT EXISTS (SELECT FROM work_events finished WHERE finished.related_event_id = started.id
                        AND finished.kind = 'WaitingFinished' AND finished.occurred_at <= ended.occurred_at)) THEN
                RAISE EXCEPTION 'The previous repair episode has inconsistent results or waiting intervals'
                    USING ERRCODE = '23514';
            END IF;
        END IF;
    END IF;
    SELECT * INTO ended FROM work_events WHERE repair_request_id = request_id_check
        AND kind = 'EpisodeFinished' AND episode_ordinal = latest;
    SELECT * INTO result FROM work_events WHERE repair_request_id = request_id_check
        AND kind = 'ResultSubmitted' AND episode_ordinal = latest;
    SELECT new_values ->> 'decision' INTO decision FROM work_events WHERE repair_request_id = request_id_check
        AND kind = 'Acceptance' AND episode_ordinal = latest;
    SELECT EXISTS (
        SELECT FROM work_events started WHERE started.repair_request_id = request_id_check
            AND started.kind = 'WaitingStarted' AND started.episode_ordinal = latest
            AND NOT EXISTS (SELECT FROM work_events finished
                WHERE finished.related_event_id = started.id AND finished.kind = 'WaitingFinished'))
    INTO waiting;
    active := latest IS NOT NULL AND ended.id IS NULL;

    IF (current_status IN ('InProgress', 'Waiting')) <> active OR (current_status = 'Waiting') <> waiting
        OR (result.id IS NOT NULL) <> coalesce(ended.new_values ->> 'outcome' = 'Submitted', false)
        OR (result.id IS NOT NULL AND result.occurred_at <> ended.occurred_at)
        OR (current_status IN ('Completed', 'Closed') AND result.id IS NULL)
        OR (current_status = 'Completed' AND decision IS NOT NULL)
        OR (current_status = 'Closed' AND decision IS DISTINCT FROM 'Accepted')
        OR (ended.id IS NOT NULL AND EXISTS (SELECT FROM work_events WHERE repair_request_id = request_id_check
            AND kind = 'WaitingFinished' AND episode_ordinal = latest AND occurred_at > ended.occurred_at)) THEN
        RAISE EXCEPTION 'Repair status, episode history, waiting intervals or acceptance are inconsistent' USING ERRCODE = '23514';
    END IF;
    IF TG_TABLE_NAME = 'repair_requests' AND TG_OP = 'UPDATE' THEN
        IF NEW.status = 'Cancelled' AND (
            (OLD.status IN ('InProgress', 'Waiting') AND ended.new_values ->> 'outcome' IS DISTINCT FROM 'Cancelled')
            OR (OLD.status = 'Completed' AND decision IS NOT NULL)) THEN
            RAISE EXCEPTION 'Cancellation must preserve history and close ongoing work as cancelled' USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.assert_eligible_assignee(employee_id bigint, work_site bigint) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    PERFORM id FROM users WHERE id = employee_id AND is_active FOR SHARE;
    IF NOT FOUND OR NOT EXISTS (
        SELECT FROM user_sites s JOIN user_roles r ON r.user_id = s.user_id
        WHERE s.user_id = employee_id AND s.site_id = work_site AND r.role_id IN (2, 3)) THEN
        RAISE EXCEPTION 'Assignee must be active, have a repair role and belong to the work site'
            USING ERRCODE = '23514';
    END IF;
END
$$;

CREATE FUNCTION mars.assert_equipment_evidence() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    machine equipment%ROWTYPE;
    field record;
BEGIN
    SELECT * INTO machine FROM equipment WHERE id = NEW.id;
    IF NOT FOUND THEN
        RETURN NULL;
    END IF;

    FOR field IN SELECT key, value FROM jsonb_each(jsonb_strip_nulls(jsonb_build_object(
        'name', machine.name,
        'inventory_number', machine.inventory_number,
        'site_id', machine.site_id,
        'condition', machine.condition,
        'model', machine.model,
        'serial_number', machine.serial_number,
        'location', machine.location,
        'custodian_id', machine.custodian_id,
        'commissioned_on', machine.commissioned_on)))
    LOOP
        IF NOT EXISTS (SELECT FROM equipment_sources s WHERE s.equipment_id = machine.id
            AND (s.evidence <> 'ProcurementNeed' OR (machine.mode = 'Reference' AND field.key = 'name'))
            AND (machine.mode <> 'Working' OR field.key NOT IN ('inventory_number', 'site_id', 'condition', 'custodian_id', 'location')
                OR (s.evidence = 'CurrentInstance'
                    AND (machine.reconfirmation_required_at IS NULL OR s.verified_at > machine.reconfirmation_required_at)))
            AND s.confirmed_fields -> field.key = field.value) THEN
            RAISE EXCEPTION 'Equipment field % lacks matching evidence', field.key USING ERRCODE = '23514';
        END IF;
    END LOOP;

    IF machine.mode = 'Working' AND NOT EXISTS (
        SELECT FROM equipment_sources s WHERE s.equipment_id = machine.id
        AND s.evidence = 'CurrentInstance' AND s.confirmed_fields @> '{"instance":true}'::jsonb
        AND (machine.reconfirmation_required_at IS NULL OR s.verified_at > machine.reconfirmation_required_at)) THEN
        RAISE EXCEPTION 'Working equipment requires current verification of the specific unit' USING ERRCODE = '23514';
    END IF;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.assert_user_work() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    employee_id bigint;
    site_id_check bigint;
    removing_administrator boolean := false;
BEGIN
    PERFORM mars.assert_write_isolation();
    IF TG_TABLE_NAME = 'users' THEN
        employee_id := OLD.id;
        removing_administrator := OLD.is_active AND NOT NEW.is_active AND
            EXISTS (SELECT FROM user_roles WHERE user_id = employee_id AND role_id = 5);
    ELSE
        employee_id := OLD.user_id;
        IF TG_TABLE_NAME = 'user_roles' THEN
            removing_administrator := OLD.role_id = 5;
        END IF;
    END IF;

    IF removing_administrator THEN
        PERFORM pg_advisory_xact_lock(9969, 5);
        IF NOT EXISTS (SELECT FROM users u JOIN user_roles r ON r.user_id = u.id
            WHERE u.is_active AND r.role_id = 5) THEN
            RAISE EXCEPTION 'The last active administrator cannot lose access' USING ERRCODE = '23514';
        END IF;
    END IF;

    FOR site_id_check IN
        SELECT site_id FROM repair_requests WHERE assignee_id = employee_id AND status IN ('New', 'InProgress', 'Waiting')
        UNION
        SELECT site_id FROM maintenance_tasks WHERE assignee_id = employee_id AND voided_at IS NULL
            AND status IN ('Scheduled', 'InProgress')
    LOOP
        PERFORM mars.assert_eligible_assignee(employee_id, site_id_check);
    END LOOP;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.assert_write_isolation() RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    IF current_setting('transaction_isolation') = 'repeatable read' THEN
        RAISE EXCEPTION 'Business writes require READ COMMITTED or SERIALIZABLE isolation' USING ERRCODE = '25000';
    END IF;
END
$$;

CREATE FUNCTION mars.check_compact_checklist(checklist jsonb, minimum_items integer) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    IF jsonb_typeof(checklist) <> 'array' OR jsonb_array_length(checklist) NOT BETWEEN minimum_items AND 30 THEN
        RAISE EXCEPTION 'Checklist has an invalid number of items' USING ERRCODE = '23514';
    END IF;
    IF EXISTS (SELECT FROM jsonb_array_elements(checklist) entry WHERE jsonb_typeof(entry) <> 'object'
        OR coalesce(jsonb_typeof(entry -> 'position'), '') <> 'number'
        OR coalesce(jsonb_typeof(entry -> 'description'), '') <> 'string') THEN
        RAISE EXCEPTION 'Checklist entries require numbered positions and descriptions' USING ERRCODE = '23514';
    END IF;
    IF EXISTS (SELECT FROM jsonb_to_recordset(checklist) AS item(position numeric, description text)
        WHERE item.position NOT BETWEEN 1 AND 30 OR item.position <> trunc(item.position)
        OR char_length(btrim(item.description)) NOT BETWEEN 3 AND 250)
        OR (SELECT count(DISTINCT entry -> 'position') FROM jsonb_array_elements(checklist) entry)
            <> jsonb_array_length(checklist) THEN
        RAISE EXCEPTION 'Checklist entries have invalid or duplicate positions or descriptions' USING ERRCODE = '23514';
    END IF;
END
$$;

CREATE FUNCTION mars.check_equipment_change() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    IF NEW.commissioned_on > (statement_timestamp() AT TIME ZONE 'Europe/Moscow')::date THEN
        RAISE EXCEPTION 'Equipment commissioning date is in the future' USING ERRCODE = '23514';
    END IF;

    IF TG_OP = 'UPDATE' THEN
        IF OLD.mode = 'Working' AND NEW.mode = 'Reference' THEN
            NEW.reconfirmation_required_at := clock_timestamp();
        ELSE
            NEW.reconfirmation_required_at := OLD.reconfirmation_required_at;
        END IF;

        IF (NEW.site_id IS DISTINCT FROM OLD.site_id OR (NEW.is_archived AND NOT OLD.is_archived)
                OR (NEW.mode = 'Reference' AND OLD.mode = 'Working'))
            AND (EXISTS (SELECT FROM repair_requests WHERE equipment_id = OLD.id
                        AND status IN ('New', 'InProgress', 'Waiting', 'Completed'))
                OR EXISTS (SELECT FROM maintenance_tasks WHERE equipment_id = OLD.id
                        AND voided_at IS NULL AND status IN ('Scheduled', 'InProgress'))) THEN
            RAISE EXCEPTION 'Resolve outstanding repairs and maintenance before moving, archiving or demoting equipment'
                USING ERRCODE = '23514';
        END IF;
    END IF;

    IF NEW.site_id IS NOT NULL AND NOT NEW.is_archived THEN
        PERFORM id FROM sites WHERE id = NEW.site_id AND is_active FOR SHARE;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Active equipment requires an active site' USING ERRCODE = '23514';
        END IF;
    END IF;
    IF NEW.custodian_id IS NOT NULL AND NOT NEW.is_archived
        AND (TG_OP = 'INSERT' OR NEW.custodian_id IS DISTINCT FROM OLD.custodian_id
            OR NEW.site_id IS DISTINCT FROM OLD.site_id OR OLD.is_archived) THEN
        PERFORM id FROM users WHERE id = NEW.custodian_id AND is_active FOR SHARE;
        IF NOT FOUND OR NOT EXISTS (SELECT FROM user_sites
            WHERE user_id = NEW.custodian_id AND site_id = NEW.site_id) THEN
            RAISE EXCEPTION 'Equipment custodian must be active and belong to the site' USING ERRCODE = '23514';
        END IF;
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.check_maintenance_change() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'Scheduled' OR NEW.voided_at IS NOT NULL THEN
            RAISE EXCEPTION 'Maintenance starts as a valid scheduled task' USING ERRCODE = '23514';
        END IF;
        PERFORM mars.lock_working_equipment(NEW.equipment_id, NEW.site_id);
        IF NEW.related_task_id IS NOT NULL AND NOT EXISTS (
            SELECT FROM maintenance_tasks WHERE id = NEW.related_task_id AND equipment_id = NEW.equipment_id
                AND (status IN ('Completed', 'Cancelled') OR voided_at IS NOT NULL)) THEN
            RAISE EXCEPTION 'Follow-up maintenance must relate to previous work on the same equipment' USING ERRCODE = '23514';
        END IF;
    ELSE
        IF ROW(NEW.id, NEW.equipment_id, NEW.site_id, NEW.created_by_id, NEW.created_at, NEW.related_task_id)
            IS DISTINCT FROM ROW(OLD.id, OLD.equipment_id, OLD.site_id, OLD.created_by_id, OLD.created_at, OLD.related_task_id)
            OR (OLD.voided_at IS NOT NULL AND ROW(NEW.voided_at, NEW.voided_by_id, NEW.void_reason)
                IS DISTINCT FROM ROW(OLD.voided_at, OLD.voided_by_id, OLD.void_reason)) THEN
            RAISE EXCEPTION 'Original maintenance references and void history are immutable' USING ERRCODE = '23514';
        END IF;
        IF (OLD.voided_at IS NOT NULL OR NEW.voided_at IS NOT NULL OR OLD.status IN ('Completed', 'Cancelled'))
            AND ROW(NEW.status, NEW.title, NEW.planned_start_at, NEW.planned_minutes, NEW.assignee_id, NEW.template_id,
                NEW.started_at, NEW.finished_at, NEW.completion_notes, NEW.notes)
                IS DISTINCT FROM ROW(OLD.status, OLD.title, OLD.planned_start_at, OLD.planned_minutes, OLD.assignee_id,
                    OLD.template_id, OLD.started_at, OLD.finished_at, OLD.completion_notes, OLD.notes) THEN
            RAISE EXCEPTION 'Finished or voided maintenance is immutable' USING ERRCODE = '23514';
        END IF;
        IF OLD.status = 'InProgress' AND ROW(NEW.started_at, NEW.planned_start_at, NEW.template_id, NEW.title, NEW.notes)
            IS DISTINCT FROM ROW(OLD.started_at, OLD.planned_start_at, OLD.template_id, OLD.title, OLD.notes) THEN
            RAISE EXCEPTION 'Only the planned end or assignment can change after maintenance has started' USING ERRCODE = '23514';
        END IF;
        IF NEW.status <> OLD.status THEN
            IF (OLD.status, NEW.status) NOT IN (
                ('Scheduled', 'InProgress'), ('Scheduled', 'Cancelled'),
                ('InProgress', 'Completed'), ('InProgress', 'Cancelled')) THEN
                RAISE EXCEPTION 'Invalid maintenance status transition' USING ERRCODE = '23514';
            END IF;
            IF NEW.status = 'InProgress' THEN
                PERFORM mars.lock_working_equipment(NEW.equipment_id, NEW.site_id);
            END IF;
        END IF;
    END IF;

    IF TG_OP = 'INSERT' OR NEW.planned_start_at IS DISTINCT FROM OLD.planned_start_at THEN
        IF NEW.planned_start_at < statement_timestamp() THEN
            RAISE EXCEPTION 'Maintenance cannot be planned in the past' USING ERRCODE = '23514';
        END IF;
    END IF;
    IF NEW.template_id IS NOT NULL AND (TG_OP = 'INSERT' OR NEW.template_id IS DISTINCT FROM OLD.template_id)
        AND NOT EXISTS (SELECT FROM maintenance_templates WHERE id = NEW.template_id
            AND site_id = NEW.site_id AND is_active) THEN
        RAISE EXCEPTION 'Maintenance template must be active in the task site' USING ERRCODE = '23514';
    END IF;
    IF NEW.assignee_id IS NOT NULL AND NEW.voided_at IS NULL AND NEW.status IN ('Scheduled', 'InProgress')
        AND (TG_OP = 'INSERT' OR NEW.assignee_id IS DISTINCT FROM OLD.assignee_id
            OR (NEW.status = 'InProgress' AND OLD.status = 'Scheduled')) THEN
        PERFORM mars.assert_eligible_assignee(NEW.assignee_id, NEW.site_id);
    END IF;
    IF TG_OP = 'UPDATE' AND NEW.status <> OLD.status THEN
        IF NEW.status = 'InProgress' THEN
            NEW.started_at := clock_timestamp();
            IF NEW.started_at < NEW.planned_start_at - interval '24 hours' THEN
                RAISE EXCEPTION 'Maintenance cannot start more than 24 hours early' USING ERRCODE = '23514';
            END IF;
        ELSIF NEW.status IN ('Completed', 'Cancelled') THEN
            NEW.finished_at := clock_timestamp();
        END IF;
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.check_request_change() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    IF TG_OP = 'INSERT' THEN
        IF NEW.status <> 'New' OR NEW.assignee_id IS NOT NULL OR NEW.deadline_at IS NOT NULL THEN
            RAISE EXCEPTION 'A repair request starts new and unassigned' USING ERRCODE = '23514';
        END IF;
        PERFORM mars.lock_working_equipment(NEW.equipment_id, NEW.site_id);
        IF NOT EXISTS (SELECT FROM equipment e WHERE e.id = NEW.equipment_id
            AND e.name = NEW.equipment_name AND e.inventory_number = NEW.inventory_number) THEN
            RAISE EXCEPTION 'Repair equipment snapshot must match the current passport' USING ERRCODE = '23514';
        END IF;
    ELSE
        IF ROW(NEW.id, NEW.created_at, NEW.author_id, NEW.site_id, NEW.inventory_number, NEW.equipment_name,
                NEW.equipment_id, NEW.related_request_id)
            IS DISTINCT FROM ROW(OLD.id, OLD.created_at, OLD.author_id, OLD.site_id, OLD.inventory_number,
                OLD.equipment_name, OLD.equipment_id, OLD.related_request_id) THEN
            RAISE EXCEPTION 'Original repair references and snapshots are immutable' USING ERRCODE = '23514';
        END IF;
        IF (OLD.status <> 'New' OR OLD.reopen_count > 0) AND ROW(NEW.subject, NEW.description, NEW.distinct_fault_reason)
            IS DISTINCT FROM ROW(OLD.subject, OLD.description, OLD.distinct_fault_reason) THEN
            RAISE EXCEPTION 'Original repair description is immutable after starting work' USING ERRCODE = '23514';
        END IF;
        IF OLD.status IN ('Completed', 'Closed', 'Cancelled')
            AND ROW(NEW.assignee_id, NEW.deadline_at, NEW.fault_category_id,
                NEW.category_confirmed_by_id, NEW.category_notes, NEW.priority)
                IS DISTINCT FROM ROW(OLD.assignee_id, OLD.deadline_at, OLD.fault_category_id,
                    OLD.category_confirmed_by_id, OLD.category_notes, OLD.priority)
            AND NOT (NEW.status = 'New' AND NEW.assignee_id IS NULL AND NEW.deadline_at IS NULL
                AND ROW(NEW.fault_category_id, NEW.category_confirmed_by_id, NEW.category_notes, NEW.priority)
                    IS NOT DISTINCT FROM ROW(OLD.fault_category_id, OLD.category_confirmed_by_id, OLD.category_notes, OLD.priority)) THEN
            RAISE EXCEPTION 'A submitted, closed or cancelled request cannot be edited' USING ERRCODE = '23514';
        END IF;

        IF NEW.status <> OLD.status THEN
            IF (OLD.status, NEW.status) NOT IN (
                ('New', 'InProgress'), ('New', 'Cancelled'),
                ('InProgress', 'Waiting'), ('InProgress', 'Completed'), ('InProgress', 'Cancelled'),
                ('Waiting', 'InProgress'), ('Waiting', 'Completed'), ('Waiting', 'Cancelled'),
                ('Completed', 'Closed'), ('Completed', 'New'), ('Completed', 'Cancelled'),
                ('Closed', 'New')) THEN
                RAISE EXCEPTION 'Invalid repair status transition from % to %', OLD.status, NEW.status
                    USING ERRCODE = '23514';
            END IF;

            IF NEW.status = 'New' THEN
                PERFORM mars.lock_working_equipment(NEW.equipment_id, NEW.site_id);
                IF NEW.assignee_id IS NOT NULL OR NEW.deadline_at IS NOT NULL THEN
                    RAISE EXCEPTION 'Returning or reopening a repair clears its assignment and deadline' USING ERRCODE = '23514';
                END IF;
            END IF;
            IF OLD.status = 'New' AND NEW.status = 'InProgress' THEN
                PERFORM mars.lock_working_equipment(NEW.equipment_id, NEW.site_id);
            END IF;
            IF OLD.status = 'Completed' AND NEW.status IN ('New', 'Closed') AND NOT EXISTS (
                SELECT FROM work_events a
                WHERE a.repair_request_id = OLD.id AND a.kind = 'Acceptance'
                    AND a.episode_ordinal = (SELECT max(episode_ordinal) FROM work_events
                        WHERE repair_request_id = OLD.id AND kind = 'EpisodeStarted')
                    AND a.new_values ->> 'decision' = CASE WHEN NEW.status = 'Closed' THEN 'Accepted' ELSE 'Returned' END) THEN
                RAISE EXCEPTION 'Changing a completed repair requires the applicable acceptance decision' USING ERRCODE = '23514';
            END IF;
        END IF;

        NEW.deadline_revision := OLD.deadline_revision
            + CASE WHEN NEW.deadline_at IS NOT NULL AND NEW.deadline_at IS DISTINCT FROM OLD.deadline_at THEN 1 ELSE 0 END;
        NEW.reopen_count := OLD.reopen_count
            + CASE WHEN NEW.status = 'New' AND OLD.status IN ('Completed', 'Closed') THEN 1 ELSE 0 END;
    END IF;

    IF NEW.status IN ('New', 'InProgress', 'Waiting') AND NEW.assignee_id IS NOT NULL
        AND (TG_OP = 'INSERT' OR NEW.assignee_id IS DISTINCT FROM OLD.assignee_id
            OR (NEW.status = 'InProgress' AND OLD.status IN ('New', 'Waiting'))) THEN
        PERFORM mars.assert_eligible_assignee(NEW.assignee_id, NEW.site_id);
    END IF;
    IF TG_OP = 'UPDATE' AND OLD.status = 'New' AND NEW.status = 'InProgress'
        AND (NEW.deadline_at IS NULL OR NEW.deadline_at <= clock_timestamp()) THEN
        RAISE EXCEPTION 'Starting a repair requires a future deadline' USING ERRCODE = '23514';
    END IF;
    IF NEW.fault_category_id IS NOT NULL
        AND (TG_OP = 'INSERT' OR NEW.fault_category_id IS DISTINCT FROM OLD.fault_category_id
            OR NEW.category_confirmed_by_id IS DISTINCT FROM OLD.category_confirmed_by_id) THEN
        PERFORM id FROM fault_categories WHERE id = NEW.fault_category_id AND is_active FOR SHARE;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'The selected fault category is inactive' USING ERRCODE = '23514';
        END IF;
    END IF;
    IF NEW.category_confirmed_by_id IS NOT NULL AND coalesce(char_length(btrim(NEW.category_notes)), 0) = 0
        AND EXISTS (SELECT FROM fault_categories WHERE id = NEW.fault_category_id AND code = 'OTHER') THEN
        RAISE EXCEPTION 'Confirming the Other category requires an explanation' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.guard_compact_attachment() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    request_key bigint;
    related work_events%ROWTYPE;
    full_size bigint;
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.state <> 'Temporary' THEN
            RAISE EXCEPTION 'Confirmed attachment metadata must be retained' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;
    IF TG_OP = 'UPDATE' THEN
        IF ROW(NEW.id, NEW.original_name, NEW.size_bytes, NEW.media_type, NEW.sha256, NEW.uploaded_by_id, NEW.uploaded_at)
            IS DISTINCT FROM ROW(OLD.id, OLD.original_name, OLD.size_bytes, OLD.media_type, OLD.sha256, OLD.uploaded_by_id, OLD.uploaded_at) THEN
            RAISE EXCEPTION 'File identity and uploaded contents are immutable' USING ERRCODE = '23514';
        END IF;
        IF OLD.state <> 'Temporary' THEN
            IF ROW(NEW.repair_request_id, NEW.maintenance_task_id, NEW.work_event_id, NEW.equipment_id, NEW.equipment_source_id,
                    NEW.document_kind, NEW.document_title, NEW.document_revision, NEW.confirmation_source_id)
                IS DISTINCT FROM ROW(OLD.repair_request_id, OLD.maintenance_task_id, OLD.work_event_id, OLD.equipment_id,
                    OLD.equipment_source_id, OLD.document_kind, OLD.document_title, OLD.document_revision, OLD.confirmation_source_id)
                OR (NEW.replaced_at IS DISTINCT FROM OLD.replaced_at AND (OLD.replaced_at IS NOT NULL OR NEW.replaced_at IS NULL))
                OR (NEW.state IS DISTINCT FROM OLD.state AND (OLD.state, NEW.state) <> ('Ready', 'Hidden'))
                OR (OLD.state = 'Hidden' AND ROW(NEW.hidden_by_id, NEW.hidden_at, NEW.hidden_reason)
                    IS DISTINCT FROM ROW(OLD.hidden_by_id, OLD.hidden_at, OLD.hidden_reason)) THEN
                RAISE EXCEPTION 'Confirmed attachments may only be hidden or marked as replaced' USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END IF;
    END IF;
    IF NEW.state = 'Temporary' THEN RETURN NEW; END IF;
    IF NEW.state <> 'Ready' THEN
        RAISE EXCEPTION 'A newly confirmed attachment must be ready' USING ERRCODE = '23514';
    END IF;

    request_key := NEW.repair_request_id;
    IF NEW.work_event_id IS NOT NULL THEN
        SELECT * INTO related FROM work_events WHERE id = NEW.work_event_id;
        IF NOT FOUND OR related.kind NOT IN ('Comment', 'ResultSubmitted') THEN
            RAISE EXCEPTION 'Only comments and repair results can receive event attachments' USING ERRCODE = '23514';
        END IF;
        request_key := related.repair_request_id;
    END IF;

    IF request_key IS NOT NULL THEN
        PERFORM id FROM repair_requests WHERE id = request_key FOR NO KEY UPDATE;
        SELECT coalesce(sum(size_bytes), 0) INTO full_size FROM (
            SELECT file.size_bytes FROM attachments file WHERE file.repair_request_id = request_key AND file.state = 'Ready'
            UNION ALL
            SELECT file.size_bytes FROM attachments file JOIN work_events event ON event.id = file.work_event_id
                WHERE event.repair_request_id = request_key AND file.state = 'Ready'
                    AND NOT EXISTS (SELECT FROM work_events hidden WHERE hidden.related_event_id = event.id
                        AND hidden.kind = 'CommentHidden')
        ) AS used;
        IF full_size + NEW.size_bytes > 104857600 THEN
            RAISE EXCEPTION 'Repair attachments exceed 100 MiB' USING ERRCODE = '23514';
        END IF;
    END IF;

    IF NEW.document_kind = 'Photo' AND (NEW.media_type NOT IN ('image/png', 'image/jpeg')
        OR NOT EXISTS (SELECT FROM equipment_sources WHERE id = NEW.confirmation_source_id
            AND equipment_id = NEW.equipment_id AND confirmed_fields @> '{"photo_allowed":true}'::jsonb)) THEN
        RAISE EXCEPTION 'A passport photo requires an image with confirmed permission' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.guard_compact_checklist() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    item record;
    linked repair_requests%ROWTYPE;
    old_items jsonb;
    new_items jsonb;
BEGIN
    IF TG_TABLE_NAME = 'maintenance_templates' THEN
        PERFORM mars.check_compact_checklist(NEW.checklist, 0);
        RETURN NEW;
    END IF;

    IF TG_OP = 'UPDATE' THEN
        IF (OLD.status IN ('Completed', 'Cancelled') OR NEW.status = 'Cancelled'
            OR OLD.voided_at IS NOT NULL OR NEW.voided_at IS NOT NULL)
            AND NEW.checklist IS DISTINCT FROM OLD.checklist THEN
            RAISE EXCEPTION 'Finished or voided checklists are immutable' USING ERRCODE = '23514';
        END IF;
        IF NEW.checklist IS NOT DISTINCT FROM OLD.checklist AND NEW.status IS NOT DISTINCT FROM OLD.status THEN
            RETURN NEW;
        END IF;
    END IF;
    PERFORM mars.check_compact_checklist(NEW.checklist, 1);

    IF TG_OP = 'UPDATE' AND OLD.status = 'InProgress' THEN
        SELECT jsonb_agg(jsonb_build_array(position, description) ORDER BY position) INTO old_items
        FROM jsonb_to_recordset(OLD.checklist) AS entry(position integer, description text);
        SELECT jsonb_agg(jsonb_build_array(position, description) ORDER BY position) INTO new_items
        FROM jsonb_to_recordset(NEW.checklist) AS entry(position integer, description text);
        IF old_items IS DISTINCT FROM new_items THEN
            RAISE EXCEPTION 'Checklist descriptions and positions are fixed after maintenance starts' USING ERRCODE = '23514';
        END IF;
    END IF;

    FOR item IN SELECT * FROM jsonb_to_recordset(NEW.checklist)
        AS entry(position integer, outcome text, explanation text,
            marked_by_id bigint, marked_at timestamptz, repair_request_id bigint)
    LOOP
        IF num_nonnulls(item.outcome, item.marked_by_id, item.marked_at) NOT IN (0, 3)
            OR (item.outcome IS NOT NULL AND item.outcome NOT IN ('Done', 'NotApplicable', 'Issue'))
            OR (NEW.status = 'Scheduled' AND item.outcome IS NOT NULL)
            OR char_length(item.explanation) > 2000
            OR (item.outcome IN ('Issue', 'NotApplicable') AND coalesce(char_length(btrim(item.explanation)), 0) = 0)
            OR (item.marked_by_id IS NOT NULL AND NOT EXISTS (SELECT FROM users WHERE id = item.marked_by_id))
            OR item.marked_at < NEW.started_at OR item.marked_at > clock_timestamp()
            OR (item.repair_request_id IS NOT NULL AND item.outcome IS DISTINCT FROM 'Issue')
            OR (NEW.status = 'Completed' AND (item.outcome IS NULL OR item.marked_at > NEW.finished_at
                OR (item.outcome = 'Issue' AND item.repair_request_id IS NULL))) THEN
            RAISE EXCEPTION 'Checklist item % does not satisfy the maintenance state', item.position USING ERRCODE = '23514';
        END IF;
        IF item.repair_request_id IS NOT NULL AND (NEW.status = 'Completed' OR TG_OP = 'INSERT' OR NOT EXISTS (
            SELECT FROM jsonb_to_recordset(OLD.checklist) AS previous(position integer, repair_request_id bigint)
            WHERE previous.position = item.position AND previous.repair_request_id = item.repair_request_id)) THEN
            SELECT * INTO linked FROM repair_requests WHERE id = item.repair_request_id FOR SHARE;
            IF NOT FOUND OR linked.equipment_id <> NEW.equipment_id OR linked.status = 'Cancelled'
                OR (linked.status IN ('Completed', 'Closed') AND NOT EXISTS (
                    SELECT FROM work_events result WHERE result.repair_request_id = linked.id AND result.kind = 'ResultSubmitted'
                    AND result.episode_ordinal = (SELECT max(episode_ordinal) FROM work_events
                        WHERE repair_request_id = linked.id AND kind = 'EpisodeStarted')
                    AND result.occurred_at >= NEW.started_at)) THEN
                RAISE EXCEPTION 'Checklist problem % requires valid repair for the same equipment', item.position USING ERRCODE = '23514';
            END IF;
        END IF;
    END LOOP;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.guard_site_deactivation() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    IF NOT NEW.is_active AND OLD.is_active AND (
        EXISTS (SELECT FROM equipment WHERE site_id = OLD.id AND NOT is_archived)
        OR EXISTS (SELECT FROM repair_requests WHERE site_id = OLD.id AND status IN ('New', 'InProgress', 'Waiting', 'Completed'))
        OR EXISTS (SELECT FROM maintenance_tasks WHERE site_id = OLD.id
            AND voided_at IS NULL AND status IN ('Scheduled', 'InProgress'))) THEN
        RAISE EXCEPTION 'A site with active equipment or outstanding work cannot be disabled' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.guard_source_verification_time() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    IF NEW.verified_at > clock_timestamp() THEN
        RAISE EXCEPTION 'Source verification cannot be dated in the future' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.guard_user_scope_change() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    IF TG_OP = 'UPDATE' THEN
        RAISE EXCEPTION 'Use deletion and insertion to change memberships' USING ERRCODE = '23514';
    ELSIF TG_OP = 'INSERT' THEN
        PERFORM id FROM users WHERE id = NEW.user_id FOR UPDATE;
        RETURN NEW;
    END IF;
    PERFORM id FROM users WHERE id = OLD.user_id FOR UPDATE;
    RETURN OLD;
END
$$;

CREATE FUNCTION mars.guard_work_event() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    repair repair_requests%ROWTYPE;
    related work_events%ROWTYPE;
    episode_start timestamptz;
    latest integer;
BEGIN
    IF TG_OP = 'UPDATE' THEN
        RAISE EXCEPTION 'The work journal is append-only' USING ERRCODE = '23514';
    ELSIF TG_OP = 'DELETE' THEN
        IF OLD.kind <> 'Command' OR OLD.occurred_at + interval '24 hours' > statement_timestamp() THEN
            RAISE EXCEPTION 'Work history and unexpired command results must be retained' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;

    IF NEW.actor_id IS NOT NULL AND NEW.actor_name IS NULL THEN
        SELECT full_name INTO NEW.actor_name FROM users WHERE id = NEW.actor_id;
    END IF;

    IF NEW.related_event_id IS NOT NULL THEN
        SELECT * INTO related FROM work_events WHERE id = NEW.related_event_id;
        IF NOT FOUND OR NEW.occurred_at < related.occurred_at
            OR ROW(NEW.equipment_id, NEW.repair_request_id, NEW.maintenance_task_id)
                IS DISTINCT FROM ROW(related.equipment_id, related.repair_request_id, related.maintenance_task_id) THEN
            RAISE EXCEPTION 'Related events must belong to the same record and follow their predecessor' USING ERRCODE = '23514';
        END IF;
    END IF;

    IF NEW.kind IN ('Comment', 'CommentHidden') THEN
        IF NEW.actor_id IS NULL OR (NEW.kind = 'CommentHidden' AND
            (related.kind IS DISTINCT FROM 'Comment' OR coalesce(char_length(btrim(NEW.reason)), 0) = 0))
            OR (NEW.kind = 'Comment' AND NEW.related_event_id IS NOT NULL AND related.kind <> 'Comment')
            OR char_length(NEW.new_values ->> 'body') > 3000 THEN
            RAISE EXCEPTION 'Invalid comment or moderation event' USING ERRCODE = '23514';
        END IF;
        IF NEW.repair_request_id IS NOT NULL AND NEW.kind = 'Comment' THEN
            PERFORM id FROM repair_requests WHERE id = NEW.repair_request_id
                AND status NOT IN ('Cancelled', 'Closed') FOR NO KEY UPDATE;
            IF NOT FOUND THEN
                RAISE EXCEPTION 'Closed and cancelled repairs cannot receive comments' USING ERRCODE = '23514';
            END IF;
        END IF;
    END IF;

    IF NEW.kind NOT IN ('EpisodeStarted', 'EpisodeFinished', 'Participant', 'WaitingStarted', 'WaitingFinished',
        'ResultSubmitted', 'Acceptance') THEN
        RETURN NEW;
    END IF;

    SELECT * INTO repair FROM repair_requests WHERE id = NEW.repair_request_id FOR NO KEY UPDATE;
    SELECT max(episode_ordinal) INTO latest FROM work_events
        WHERE repair_request_id = repair.id AND kind = 'EpisodeStarted';

    IF NEW.kind = 'EpisodeStarted' THEN
        IF NEW.episode_ordinal <> coalesce(latest, 0) + 1 OR NEW.occurred_at < repair.created_at
            OR (latest IS NOT NULL AND NOT EXISTS (SELECT FROM work_events WHERE repair_request_id = repair.id
                AND kind = 'EpisodeFinished' AND episode_ordinal = latest AND occurred_at <= NEW.occurred_at))
            OR repair.status NOT IN ('New', 'InProgress') OR repair.assignee_id IS NULL OR NEW.actor_id IS NULL THEN
            RAISE EXCEPTION 'Starting a repair requires the next episode and a current assignment' USING ERRCODE = '23514';
        END IF;
        PERFORM mars.assert_eligible_assignee(NEW.subject_user_id, repair.site_id);
        RETURN NEW;
    END IF;

    SELECT occurred_at INTO episode_start FROM work_events
        WHERE repair_request_id = repair.id AND kind = 'EpisodeStarted' AND episode_ordinal = NEW.episode_ordinal;
    IF latest IS DISTINCT FROM NEW.episode_ordinal OR episode_start IS NULL OR NEW.occurred_at < episode_start THEN
        RAISE EXCEPTION 'The event must belong to the current repair episode' USING ERRCODE = '23514';
    END IF;
    IF NEW.kind IN ('EpisodeFinished', 'WaitingStarted', 'WaitingFinished', 'ResultSubmitted')
        AND repair.status NOT IN ('InProgress', 'Waiting') THEN
        RAISE EXCEPTION 'Repair work can only be recorded for an active request' USING ERRCODE = '23514';
    END IF;

    CASE NEW.kind
        WHEN 'EpisodeFinished' THEN
            IF NEW.actor_id IS NULL OR coalesce(NEW.new_values ->> 'outcome', '') NOT IN ('Submitted', 'Cancelled') THEN
                RAISE EXCEPTION 'Finishing an episode requires a responsible actor and outcome' USING ERRCODE = '23514';
            END IF;
        WHEN 'Participant' THEN
            IF EXISTS (SELECT FROM work_events WHERE repair_request_id = repair.id
                AND kind = 'Acceptance' AND episode_ordinal = latest) THEN
                RAISE EXCEPTION 'A reviewed episode cannot gain participants' USING ERRCODE = '23514';
            END IF;
        WHEN 'WaitingStarted' THEN
            IF coalesce(NEW.new_values ->> 'reason', '') NOT IN ('Parts', 'ExternalWork', 'Approval', 'EquipmentAccess', 'Other')
                OR coalesce(char_length(btrim(NEW.new_values ->> 'explanation')), 0) NOT BETWEEN 1 AND 2000
                OR EXISTS (SELECT FROM work_events waiting
                    WHERE waiting.repair_request_id = repair.id AND waiting.episode_ordinal = latest
                        AND waiting.kind = 'WaitingStarted'
                        AND NOT EXISTS (SELECT FROM work_events closing WHERE closing.related_event_id = waiting.id
                            AND closing.kind = 'WaitingFinished' AND closing.occurred_at <= NEW.occurred_at)) THEN
                RAISE EXCEPTION 'Waiting requires an explanation and an available non-overlapping interval' USING ERRCODE = '23514';
            END IF;
        WHEN 'WaitingFinished' THEN
            IF related.kind IS DISTINCT FROM 'WaitingStarted' OR related.episode_ordinal IS DISTINCT FROM latest THEN
                RAISE EXCEPTION 'A waiting finish must refer to its matching waiting start' USING ERRCODE = '23514';
            END IF;
        WHEN 'ResultSubmitted' THEN
            IF NEW.actor_id IS NULL OR NOT EXISTS (SELECT FROM work_events WHERE repair_request_id = repair.id
                AND kind = 'Participant' AND episode_ordinal = latest AND subject_user_id = NEW.actor_id)
                OR NEW.new_values -> 'fault_category_id' IS DISTINCT FROM to_jsonb(repair.fault_category_id)
                OR coalesce(char_length(btrim(NEW.new_values ->> 'cause')), 0) NOT BETWEEN 10 AND 2000
                OR coalesce(char_length(btrim(NEW.new_values ->> 'work_performed')), 0) NOT BETWEEN 20 AND 5000
                OR coalesce(NEW.new_values ->> 'outcome', '') NOT IN ('Resolved', 'NotConfirmed')
                OR coalesce(NEW.new_values ->> 'observed_condition', '') NOT IN ('Operational', 'Limited', 'Stopped') THEN
                RAISE EXCEPTION 'Result requires an episode participant, correct category and complete repair details'
                    USING ERRCODE = '23514';
            END IF;
        WHEN 'Acceptance' THEN
            IF repair.status <> 'Completed' OR NEW.actor_id IS NULL OR related.kind IS DISTINCT FROM 'ResultSubmitted'
                OR related.episode_ordinal IS DISTINCT FROM latest
                OR EXISTS (SELECT FROM work_events WHERE repair_request_id = repair.id AND kind = 'Participant'
                    AND episode_ordinal = latest AND subject_user_id = NEW.actor_id)
                OR coalesce(NEW.new_values ->> 'decision', '') NOT IN ('Accepted', 'Returned')
                OR ((NEW.actor_id <> repair.author_id OR NEW.new_values ->> 'decision' = 'Returned')
                    AND coalesce(char_length(btrim(NEW.new_values ->> 'notes')), 0)
                    < CASE WHEN NEW.new_values ->> 'decision' = 'Returned' THEN 10 ELSE 1 END) THEN
                RAISE EXCEPTION 'Only an independent reviewer may decide the most recent submitted result'
                    USING ERRCODE = '23514';
            END IF;
    END CASE;
    RETURN NEW;
END
$$;

CREATE FUNCTION mars.lock_working_equipment(machine_id bigint, work_site bigint) RETURNS void
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    PERFORM mars.assert_write_isolation();
    PERFORM id FROM equipment WHERE id = machine_id AND site_id = work_site
        AND NOT is_archived AND mode = 'Working' FOR UPDATE;
    IF NOT FOUND THEN
        RAISE EXCEPTION 'Work requires an active, verified equipment passport in its current site'
            USING ERRCODE = '23514';
    END IF;
END
$$;

CREATE FUNCTION mars.record_compact_deadline() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    changed_at timestamptz := clock_timestamp();
BEGIN
    IF OLD.deadline_at IS NOT NULL AND OLD.status IN ('New', 'InProgress', 'Waiting')
        AND (NEW.deadline_at IS DISTINCT FROM OLD.deadline_at OR NEW.status IN ('Completed', 'Closed', 'Cancelled')) THEN
        INSERT INTO work_events (repair_request_id, kind, occurred_at, new_values)
        VALUES (OLD.id, 'DeadlineClosed', changed_at, jsonb_build_object('revision', OLD.deadline_revision,
            'deadline_at', OLD.deadline_at, 'was_overdue', changed_at > OLD.deadline_at));
    END IF;
    IF NEW.deadline_at IS NOT NULL AND NEW.deadline_at IS DISTINCT FROM OLD.deadline_at THEN
        INSERT INTO work_events (repair_request_id, kind, occurred_at, new_values)
        VALUES (NEW.id, 'DeadlineSet', changed_at,
            jsonb_build_object('revision', NEW.deadline_revision, 'deadline_at', NEW.deadline_at));
    END IF;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.record_compact_participants() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
DECLARE
    active_episode integer;
BEGIN
    IF TG_TABLE_NAME = 'work_events' THEN
        INSERT INTO work_events (repair_request_id, kind, episode_ordinal, subject_user_id, occurred_at, new_values)
        SELECT NEW.repair_request_id, 'Participant', NEW.episode_ordinal, participant, NEW.occurred_at,
            jsonb_build_object('basis', basis)
        FROM (SELECT assignee_id AS participant, 'Assigned' AS basis FROM repair_requests WHERE id = NEW.repair_request_id
            UNION ALL SELECT NEW.subject_user_id, 'ActualAssignee'
            UNION ALL SELECT NEW.actor_id, 'ActingCoordinator') AS entry
        WHERE participant IS NOT NULL ON CONFLICT DO NOTHING;
    ELSIF NEW.assignee_id IS DISTINCT FROM OLD.assignee_id AND NEW.assignee_id IS NOT NULL THEN
        SELECT episode_ordinal INTO active_episode FROM work_events started
        WHERE started.repair_request_id = NEW.id AND started.kind = 'EpisodeStarted'
            AND NOT EXISTS (SELECT FROM work_events finished WHERE finished.repair_request_id = started.repair_request_id
                AND finished.kind = 'EpisodeFinished' AND finished.episode_ordinal = started.episode_ordinal);
        IF active_episode IS NOT NULL THEN
            INSERT INTO work_events (repair_request_id, kind, episode_ordinal, subject_user_id, new_values)
            VALUES (NEW.id, 'Participant', active_episode, NEW.assignee_id, '{"basis":"Assigned"}')
            ON CONFLICT DO NOTHING;
        END IF;
    END IF;
    RETURN NULL;
END
$$;

CREATE FUNCTION mars.reject_history_change() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path TO 'pg_catalog', 'mars'
    AS $$
BEGIN
    RAISE EXCEPTION 'History in % is append-only', TG_TABLE_NAME USING ERRCODE = '23514';
END
$$;

SET LOCAL default_tablespace = '';

SET LOCAL default_table_access_method = heap;

CREATE TABLE mars.__ef_migrations_history (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL
);

CREATE TABLE mars.attachments (
    id uuid NOT NULL,
    original_name character varying(180) NOT NULL,
    size_bytes bigint NOT NULL,
    media_type character varying(32) NOT NULL,
    sha256 bytea NOT NULL,
    uploaded_by_id bigint NOT NULL,
    uploaded_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    state character varying(9) DEFAULT 'Ready'::character varying NOT NULL,
    hidden_by_id bigint,
    hidden_at timestamp with time zone,
    hidden_reason character varying(2000),
    repair_request_id bigint,
    maintenance_task_id bigint,
    work_event_id bigint,
    equipment_source_id bigint,
    equipment_id bigint,
    document_kind character varying(11),
    document_title character varying(200),
    document_revision character varying(80),
    replaced_at timestamp with time zone,
    confirmation_source_id bigint,
    CONSTRAINT ck_attachments_document CHECK ((((equipment_id IS NULL) AND (num_nonnulls(document_kind, document_title, document_revision, replaced_at, confirmation_source_id) = 0)) OR ((equipment_id IS NOT NULL) AND (document_kind IS NOT NULL) AND (COALESCE(char_length(btrim((document_title)::text)), 0) >= 3) AND (COALESCE(char_length(btrim((document_revision)::text)), 0) >= 1) AND (((document_kind)::text <> 'Photo'::text) OR (confirmation_source_id IS NOT NULL))))),
    CONSTRAINT ck_attachments_document_kind CHECK (((document_kind)::text = ANY (ARRAY[('Passport'::character varying)::text, ('Instruction'::character varying)::text, ('Act'::character varying)::text, ('Other'::character varying)::text, ('Photo'::character varying)::text]))),
    CONSTRAINT ck_attachments_hidden CHECK (((((state)::text <> 'Hidden'::text) AND (num_nonnulls(hidden_at, hidden_by_id, hidden_reason) = 0)) OR (((state)::text = 'Hidden'::text) AND (hidden_at IS NOT NULL) AND (hidden_at >= uploaded_at) AND (hidden_by_id IS NOT NULL) AND (COALESCE(char_length(btrim((hidden_reason)::text)), 0) > 0)))),
    CONSTRAINT ck_attachments_media_type CHECK (((media_type)::text = ANY (ARRAY[('application/pdf'::character varying)::text, ('image/jpeg'::character varying)::text, ('image/png'::character varying)::text]))),
    CONSTRAINT ck_attachments_original_name CHECK (((char_length(btrim((original_name)::text)) >= 1) AND (char_length(btrim((original_name)::text)) <= 180))),
    CONSTRAINT ck_attachments_parent CHECK ((num_nonnulls(repair_request_id, maintenance_task_id, work_event_id, equipment_source_id, equipment_id) =
CASE
    WHEN ((state)::text = 'Temporary'::text) THEN 0
    ELSE 1
END)),
    CONSTRAINT ck_attachments_sha256 CHECK ((octet_length(sha256) = 32)),
    CONSTRAINT ck_attachments_size CHECK (((size_bytes >= 1) AND (size_bytes <= 20971520))),
    CONSTRAINT ck_attachments_state CHECK (((state)::text = ANY (ARRAY[('Temporary'::character varying)::text, ('Ready'::character varying)::text, ('Hidden'::character varying)::text])))
);

CREATE TABLE mars.audit_events (
    id bigint NOT NULL,
    object_type character varying(64) NOT NULL,
    object_id character varying(100),
    action character varying(64) NOT NULL,
    actor_id bigint,
    actor_name character varying(150),
    outcome character varying(32) NOT NULL,
    correlation_id uuid DEFAULT gen_random_uuid() NOT NULL,
    occurred_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    details jsonb,
    CONSTRAINT ck_audit_events_action CHECK (((char_length(btrim((action)::text)) >= 1) AND (char_length(btrim((action)::text)) <= 64))),
    CONSTRAINT ck_audit_events_actor CHECK (((actor_id IS NULL) OR (COALESCE(char_length(btrim((actor_name)::text)), 0) >= 3))),
    CONSTRAINT ck_audit_events_object_type CHECK (((char_length(btrim((object_type)::text)) >= 1) AND (char_length(btrim((object_type)::text)) <= 64))),
    CONSTRAINT ck_audit_events_outcome CHECK (((char_length(btrim((outcome)::text)) >= 1) AND (char_length(btrim((outcome)::text)) <= 32)))
);

ALTER TABLE mars.audit_events ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.audit_events_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.equipment (
    id bigint NOT NULL,
    name character varying(150) NOT NULL,
    inventory_number character varying(32),
    normalized_inventory_number text GENERATED ALWAYS AS (upper(regexp_replace(((inventory_number)::text COLLATE "und-x-icu"), '^[[:space:]]+|[[:space:]]+$'::text, ''::text, 'g'::text))) STORED,
    model character varying(100),
    serial_number character varying(100),
    site_id bigint,
    location character varying(200),
    custodian_id bigint,
    commissioned_on date,
    condition character varying(11),
    condition_notes character varying(1000),
    notes character varying(3000),
    is_archived boolean DEFAULT false NOT NULL,
    mode character varying(9) DEFAULT 'Reference'::character varying NOT NULL,
    reconfirmation_required_at timestamp with time zone,
    CONSTRAINT ck_equipment_condition CHECK (((condition)::text = ANY (ARRAY[('Operational'::character varying)::text, ('Limited'::character varying)::text, ('Stopped'::character varying)::text]))),
    CONSTRAINT ck_equipment_condition_notes CHECK ((((condition)::text <> ALL (ARRAY[('Limited'::character varying)::text, ('Stopped'::character varying)::text])) OR (COALESCE(char_length(btrim((condition_notes)::text)), 0) >= 10))),
    CONSTRAINT ck_equipment_inventory_number CHECK (((normalized_inventory_number IS NULL) OR (char_length(normalized_inventory_number) >= 2))),
    CONSTRAINT ck_equipment_mode CHECK (((mode)::text = ANY (ARRAY[('Reference'::character varying)::text, ('Working'::character varying)::text]))),
    CONSTRAINT ck_equipment_name CHECK (((char_length(btrim((name)::text)) >= 3) AND (char_length(btrim((name)::text)) <= 150))),
    CONSTRAINT ck_equipment_working_fields CHECK ((((mode)::text <> 'Working'::text) OR ((inventory_number IS NOT NULL) AND (site_id IS NOT NULL) AND (condition IS NOT NULL))))
);

ALTER TABLE mars.equipment ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.equipment_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.equipment_sources (
    id bigint NOT NULL,
    equipment_id bigint NOT NULL,
    kind character varying(16) NOT NULL,
    evidence character varying(17) NOT NULL,
    title character varying(250) NOT NULL,
    document_on date,
    evidence_on date,
    source_url character varying(2048),
    locator character varying(300) NOT NULL,
    verified_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    verified_by_id bigint NOT NULL,
    confirmed_fields jsonb NOT NULL,
    verification_notes character varying(2000),
    CONSTRAINT ck_equipment_sources_confirmed_fields CHECK (((jsonb_typeof(confirmed_fields) = 'object'::text) AND (confirmed_fields <> '{}'::jsonb))),
    CONSTRAINT ck_equipment_sources_evidence CHECK (((evidence)::text = ANY (ARRAY[('HistoricalMention'::character varying)::text, ('ProcurementNeed'::character varying)::text, ('CurrentInstance'::character varying)::text]))),
    CONSTRAINT ck_equipment_sources_kind CHECK (((kind)::text = ANY (ARRAY[('FactoryRegister'::character varying)::text, ('Passport'::character varying)::text, ('Act'::character varying)::text, ('StaffAttestation'::character varying)::text, ('OfficialDocument'::character varying)::text, ('Procurement'::character varying)::text]))),
    CONSTRAINT ck_equipment_sources_locator CHECK (((char_length(btrim((locator)::text)) >= 1) AND (char_length(btrim((locator)::text)) <= 300))),
    CONSTRAINT ck_equipment_sources_procurement CHECK ((((kind)::text <> 'Procurement'::text) OR ((evidence)::text <> 'CurrentInstance'::text))),
    CONSTRAINT ck_equipment_sources_title CHECK (((char_length(btrim((title)::text)) >= 3) AND (char_length(btrim((title)::text)) <= 250))),
    CONSTRAINT ck_equipment_sources_url CHECK (((source_url IS NULL) OR ((source_url)::text ~ '^https?://[^[:space:]]+$'::text)))
);

ALTER TABLE mars.equipment_sources ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.equipment_sources_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.fault_categories (
    id bigint NOT NULL,
    code character varying(30) NOT NULL,
    name character varying(100) NOT NULL,
    is_active boolean DEFAULT true NOT NULL,
    CONSTRAINT ck_fault_categories_code CHECK (((char_length(btrim((code)::text)) >= 2) AND (char_length(btrim((code)::text)) <= 30))),
    CONSTRAINT ck_fault_categories_name CHECK (((char_length(btrim((name)::text)) >= 3) AND (char_length(btrim((name)::text)) <= 100)))
);

ALTER TABLE mars.fault_categories ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.fault_categories_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.maintenance_tasks (
    id bigint NOT NULL,
    equipment_id bigint NOT NULL,
    site_id bigint NOT NULL,
    template_id bigint,
    related_task_id bigint,
    title character varying(150) NOT NULL,
    status character varying(10) DEFAULT 'Scheduled'::character varying NOT NULL,
    planned_start_at timestamp with time zone NOT NULL,
    planned_minutes integer DEFAULT 60 NOT NULL,
    planned_end_at timestamp with time zone GENERATED ALWAYS AS ((((planned_start_at AT TIME ZONE 'UTC'::text) + ((planned_minutes)::double precision * '00:01:00'::interval)) AT TIME ZONE 'UTC'::text)) STORED NOT NULL,
    created_by_id bigint NOT NULL,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    assignee_id bigint,
    started_at timestamp with time zone,
    finished_at timestamp with time zone,
    notes character varying(2000),
    completion_notes character varying(2000),
    voided_at timestamp with time zone,
    voided_by_id bigint,
    void_reason character varying(2000),
    checklist jsonb DEFAULT '[]'::jsonb NOT NULL,
    CONSTRAINT ck_maintenance_tasks_actual_dates CHECK ((((started_at IS NULL) OR (started_at >= created_at)) AND ((finished_at IS NULL) OR (finished_at >= GREATEST(created_at, started_at))))),
    CONSTRAINT ck_maintenance_tasks_checklist CHECK ((jsonb_typeof(checklist) = 'array'::text)),
    CONSTRAINT ck_maintenance_tasks_completion CHECK (((((status)::text = 'Scheduled'::text) AND (started_at IS NULL) AND (finished_at IS NULL) AND (completion_notes IS NULL)) OR (((status)::text = 'InProgress'::text) AND (started_at IS NOT NULL) AND (finished_at IS NULL) AND (assignee_id IS NOT NULL) AND (completion_notes IS NULL)) OR (((status)::text = 'Completed'::text) AND (started_at IS NOT NULL) AND (finished_at IS NOT NULL) AND (assignee_id IS NOT NULL) AND (COALESCE(char_length(btrim((completion_notes)::text)), 0) > 0)) OR (((status)::text = 'Cancelled'::text) AND (finished_at IS NOT NULL) AND (completion_notes IS NULL)))),
    CONSTRAINT ck_maintenance_tasks_duration CHECK (((planned_minutes >= 15) AND (planned_minutes <= 1440))),
    CONSTRAINT ck_maintenance_tasks_related_task CHECK ((related_task_id <> id)),
    CONSTRAINT ck_maintenance_tasks_status CHECK (((status)::text = ANY (ARRAY[('Scheduled'::character varying)::text, ('InProgress'::character varying)::text, ('Completed'::character varying)::text, ('Cancelled'::character varying)::text]))),
    CONSTRAINT ck_maintenance_tasks_title CHECK (((char_length(btrim((title)::text)) >= 5) AND (char_length(btrim((title)::text)) <= 150))),
    CONSTRAINT ck_maintenance_tasks_void CHECK (((num_nonnulls(voided_at, voided_by_id, void_reason) = ANY (ARRAY[0, 3])) AND ((voided_at IS NULL) OR ((voided_at >= created_at) AND (char_length(btrim((void_reason)::text)) > 0)))))
);

ALTER TABLE mars.maintenance_tasks ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.maintenance_tasks_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.maintenance_templates (
    id bigint NOT NULL,
    site_id bigint NOT NULL,
    name character varying(150) NOT NULL,
    equipment_type character varying(100),
    is_active boolean DEFAULT true NOT NULL,
    checklist jsonb DEFAULT '[]'::jsonb NOT NULL,
    CONSTRAINT ck_maintenance_templates_checklist CHECK ((jsonb_typeof(checklist) = 'array'::text)),
    CONSTRAINT ck_maintenance_templates_name CHECK (((char_length(btrim((name)::text)) >= 3) AND (char_length(btrim((name)::text)) <= 150)))
);

ALTER TABLE mars.maintenance_templates ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.maintenance_templates_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.notifications (
    id bigint NOT NULL,
    recipient_id bigint NOT NULL,
    message character varying(500) NOT NULL,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    read_at timestamp with time zone,
    event_key character varying(180) NOT NULL,
    kind character varying(64) NOT NULL,
    maintenance_task_id bigint,
    repair_request_id bigint,
    CONSTRAINT ck_notifications_event_key CHECK (((char_length(btrim((event_key)::text)) >= 1) AND (char_length(btrim((event_key)::text)) <= 180))),
    CONSTRAINT ck_notifications_kind CHECK (((char_length(btrim((kind)::text)) >= 1) AND (char_length(btrim((kind)::text)) <= 64))),
    CONSTRAINT ck_notifications_message CHECK (((char_length(btrim((message)::text)) >= 1) AND (char_length(btrim((message)::text)) <= 500))),
    CONSTRAINT ck_notifications_parent CHECK ((num_nonnulls(repair_request_id, maintenance_task_id) = 1)),
    CONSTRAINT ck_notifications_read_at CHECK ((read_at >= created_at))
);

ALTER TABLE mars.notifications ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.notifications_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.repair_requests (
    id bigint NOT NULL,
    number character varying(22) GENERATED ALWAYS AS (('МР-'::text || lpad((id)::text, GREATEST(6, length((id)::text)), '0'::text))) STORED NOT NULL,
    equipment_id bigint NOT NULL,
    site_id bigint NOT NULL,
    equipment_name character varying(150) NOT NULL,
    inventory_number character varying(32) NOT NULL,
    author_id bigint NOT NULL,
    subject character varying(150) NOT NULL,
    description character varying(5000) NOT NULL,
    priority character varying(6) DEFAULT 'Medium'::character varying NOT NULL,
    status character varying(10) DEFAULT 'New'::character varying NOT NULL,
    fault_category_id bigint,
    category_confirmed_by_id bigint,
    category_notes character varying(2000),
    assignee_id bigint,
    deadline_at timestamp with time zone,
    deadline_revision integer DEFAULT 0 NOT NULL,
    related_request_id bigint,
    distinct_fault_reason character varying(1000),
    reopen_count integer DEFAULT 0 NOT NULL,
    created_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    CONSTRAINT ck_repair_requests_active_fields CHECK ((((status)::text <> ALL (ARRAY[('InProgress'::character varying)::text, ('Waiting'::character varying)::text, ('Completed'::character varying)::text, ('Closed'::character varying)::text])) OR ((assignee_id IS NOT NULL) AND (deadline_at IS NOT NULL) AND (fault_category_id IS NOT NULL) AND (category_confirmed_by_id IS NOT NULL)))),
    CONSTRAINT ck_repair_requests_confirmed_category CHECK (((category_confirmed_by_id IS NULL) OR (fault_category_id IS NOT NULL))),
    CONSTRAINT ck_repair_requests_counters CHECK (((deadline_revision >= 0) AND (reopen_count >= 0))),
    CONSTRAINT ck_repair_requests_deadline CHECK ((deadline_at > created_at)),
    CONSTRAINT ck_repair_requests_description CHECK (((char_length(btrim((description)::text)) >= 20) AND (char_length(btrim((description)::text)) <= 5000))),
    CONSTRAINT ck_repair_requests_equipment_name CHECK (((char_length(btrim((equipment_name)::text)) >= 3) AND (char_length(btrim((equipment_name)::text)) <= 150))),
    CONSTRAINT ck_repair_requests_inventory_number CHECK (((char_length(btrim((inventory_number)::text)) >= 2) AND (char_length(btrim((inventory_number)::text)) <= 32))),
    CONSTRAINT ck_repair_requests_priority CHECK (((priority)::text = ANY (ARRAY[('Medium'::character varying)::text, ('Low'::character varying)::text, ('High'::character varying)::text]))),
    CONSTRAINT ck_repair_requests_related_request CHECK ((related_request_id <> id)),
    CONSTRAINT ck_repair_requests_status CHECK (((status)::text = ANY (ARRAY[('New'::character varying)::text, ('InProgress'::character varying)::text, ('Waiting'::character varying)::text, ('Completed'::character varying)::text, ('Closed'::character varying)::text, ('Cancelled'::character varying)::text]))),
    CONSTRAINT ck_repair_requests_subject CHECK (((char_length(btrim((subject)::text)) >= 5) AND (char_length(btrim((subject)::text)) <= 150)))
);

ALTER TABLE mars.repair_requests ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.repair_requests_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.role_claims (
    id integer NOT NULL,
    role_id bigint NOT NULL,
    claim_type text,
    claim_value text
);

ALTER TABLE mars.role_claims ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.role_claims_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.roles (
    id bigint NOT NULL,
    name character varying(256) NOT NULL,
    normalized_name character varying(256) NOT NULL,
    concurrency_stamp text,
    CONSTRAINT ck_roles_fixed_code CHECK (((((id = 1) AND ((name)::text = 'SiteMaster'::text)) OR ((id = 2) AND ((name)::text = 'RepairCoordinator'::text)) OR ((id = 3) AND ((name)::text = 'Technician'::text)) OR ((id = 4) AND ((name)::text = 'Manager'::text)) OR ((id = 5) AND ((name)::text = 'Administrator'::text))) AND ((normalized_name)::text = upper(((name)::text COLLATE "C")))))
);

ALTER TABLE mars.roles ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.roles_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.sites (
    id bigint NOT NULL,
    code character varying(20) NOT NULL,
    name character varying(100) NOT NULL,
    is_active boolean DEFAULT true NOT NULL,
    CONSTRAINT ck_sites_code CHECK (((char_length(btrim((code)::text)) >= 2) AND (char_length(btrim((code)::text)) <= 20))),
    CONSTRAINT ck_sites_name CHECK (((char_length(btrim((name)::text)) >= 3) AND (char_length(btrim((name)::text)) <= 100)))
);

ALTER TABLE mars.sites ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.sites_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.user_claims (
    id integer NOT NULL,
    user_id bigint NOT NULL,
    claim_type text,
    claim_value text
);

ALTER TABLE mars.user_claims ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.user_claims_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.user_logins (
    login_provider text NOT NULL,
    provider_key text NOT NULL,
    provider_display_name text,
    user_id bigint NOT NULL
);

CREATE TABLE mars.user_roles (
    user_id bigint NOT NULL,
    role_id bigint NOT NULL
);

CREATE TABLE mars.user_sites (
    user_id bigint NOT NULL,
    site_id bigint NOT NULL
);

CREATE TABLE mars.user_tokens (
    user_id bigint NOT NULL,
    login_provider text NOT NULL,
    name text NOT NULL,
    value text
);

CREATE TABLE mars.users (
    id bigint NOT NULL,
    full_name character varying(150) NOT NULL,
    is_active boolean DEFAULT true NOT NULL,
    must_change_password boolean DEFAULT true NOT NULL,
    last_successful_login_at timestamp with time zone,
    user_name character varying(64) NOT NULL,
    normalized_user_name character varying(64) NOT NULL,
    email character varying(256),
    normalized_email character varying(256),
    email_confirmed boolean NOT NULL,
    password_hash text,
    security_stamp text,
    concurrency_stamp text,
    phone_number text,
    phone_number_confirmed boolean NOT NULL,
    two_factor_enabled boolean NOT NULL,
    lockout_end timestamp with time zone,
    lockout_enabled boolean NOT NULL,
    access_failed_count integer NOT NULL,
    CONSTRAINT ck_users_full_name CHECK (((char_length(btrim((full_name)::text)) >= 3) AND (char_length(btrim((full_name)::text)) <= 150))),
    CONSTRAINT ck_users_login CHECK (((((user_name)::text COLLATE "C") ~ '^[A-Za-z0-9._-]{3,64}$'::text) AND ((normalized_user_name)::text = upper(((user_name)::text COLLATE "C")))))
);

ALTER TABLE mars.users ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.users_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

CREATE TABLE mars.work_events (
    id bigint NOT NULL,
    equipment_id bigint,
    repair_request_id bigint,
    maintenance_task_id bigint,
    episode_ordinal integer,
    related_event_id bigint,
    kind character varying(64) NOT NULL,
    actor_id bigint,
    actor_name character varying(150),
    subject_user_id bigint,
    occurred_at timestamp with time zone DEFAULT statement_timestamp() NOT NULL,
    correlation_id uuid DEFAULT gen_random_uuid() NOT NULL,
    previous_values jsonb,
    new_values jsonb,
    details jsonb,
    reason character varying(2000),
    operation_name character varying(64),
    client_key uuid,
    payload_hash bytea,
    db_transaction text DEFAULT (pg_current_xact_id())::text,
    CONSTRAINT ck_work_events_command CHECK (((((kind)::text <> 'Command'::text) AND (num_nonnulls(operation_name, client_key, payload_hash) = 0)) OR (((kind)::text = 'Command'::text) AND (actor_id IS NOT NULL) AND (COALESCE(char_length(btrim((operation_name)::text)), 0) > 0) AND (client_key IS NOT NULL) AND (client_key <> '00000000-0000-0000-0000-000000000000'::uuid) AND (payload_hash IS NOT NULL) AND (octet_length(payload_hash) = 32) AND (new_values IS NOT NULL)))),
    CONSTRAINT ck_work_events_episode CHECK ((((episode_ordinal IS NULL) OR ((repair_request_id IS NOT NULL) AND (episode_ordinal > 0))) AND (((kind)::text <> ALL (ARRAY[('EpisodeStarted'::character varying)::text, ('EpisodeFinished'::character varying)::text, ('ResultSubmitted'::character varying)::text, ('Acceptance'::character varying)::text, ('Participant'::character varying)::text, ('WaitingStarted'::character varying)::text, ('WaitingFinished'::character varying)::text])) OR (episode_ordinal IS NOT NULL)) AND (((kind)::text <> 'Participant'::text) OR (subject_user_id IS NOT NULL)))),
    CONSTRAINT ck_work_events_json CHECK ((((previous_values IS NULL) OR (jsonb_typeof(previous_values) = 'object'::text)) AND ((new_values IS NULL) OR (jsonb_typeof(new_values) = 'object'::text)) AND ((details IS NULL) OR (jsonb_typeof(details) = 'object'::text)))),
    CONSTRAINT ck_work_events_kind CHECK (((char_length(btrim((kind)::text)) >= 1) AND (char_length(btrim((kind)::text)) <= 64))),
    CONSTRAINT ck_work_events_parent CHECK (((((kind)::text = 'Command'::text) AND (num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 0)) OR (((kind)::text <> 'Command'::text) AND (num_nonnulls(equipment_id, repair_request_id, maintenance_task_id) = 1))))
);

ALTER TABLE mars.work_events ALTER COLUMN id ADD GENERATED BY DEFAULT AS IDENTITY (
    SEQUENCE NAME mars.work_events_id_seq
    START WITH 1
    INCREMENT BY 1
    NO MINVALUE
    NO MAXVALUE
    CACHE 1
);

INSERT INTO mars.__ef_migrations_history ("MigrationId", "ProductVersion") VALUES
	('20261201180509_InitialDatabase', '9.0.23'),
	('20261201182520_CompactSchema', '9.0.23');

INSERT INTO mars.attachments (id, original_name, size_bytes, media_type, sha256, uploaded_by_id, uploaded_at, state, hidden_by_id, hidden_at, hidden_reason, repair_request_id, maintenance_task_id, work_event_id, equipment_source_id, equipment_id, document_kind, document_title, document_revision, replaced_at, confirmation_source_id) VALUES
	('848cf56d-8373-427c-91f2-7715faa7a505', 'Ведомость оборудования.pdf', 43942, 'application/pdf', '\xeeb88cbd95fea8b5cd6d3daa8cc7e2d95c565af6d77522a48813d37c96c3d7c2', 3, '2026-12-19 16:48:40.852338+03', 'Ready', NULL, NULL, NULL, NULL, NULL, 645, NULL, NULL, NULL, NULL, NULL, NULL, NULL),
	('bca72713-51e6-4aba-85eb-6dc4417ae9c1', 'Ведомость оборудования.pdf', 43942, 'application/pdf', '\xeeb88cbd95fea8b5cd6d3daa8cc7e2d95c565af6d77522a48813d37c96c3d7c2', 1, '2026-12-19 16:48:41.160571+03', 'Ready', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 15, 'Other', 'Ведомость размещения оборудования', 'Редакция 1', NULL, NULL);

INSERT INTO mars.equipment (id, name, inventory_number, model, serial_number, site_id, location, custodian_id, commissioned_on, condition, condition_notes, notes, is_archived, mode, reconfirmation_required_at) VALUES
	(1, 'Двухсторонний торцешлифовальный полуавтомат', NULL, 'МШ273', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Двустороннее торцевое шлифование деталей. Архив закупки описывает обследование, дефектацию и восстановление оборудования. Торцешлифовальный полуавтомат МСЗ-Салют предназначен для одновременной обработки двух торцов кольцевых деталей. В ТЗ на ремонт указаны диаметр изделия до 56 мм, диаметр круга 450 мм и суммарная установленная мощность 20,31 кВт.', false, 'Reference', NULL),
	(2, 'Печь «Блок-2М» (упоминание в закупке муфеля)', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'В архиве завод закупал сменный элемент печи. Технический паспорт заводского экземпляра требуется отдельно. ООО «Орион» описывает «ВОДОПАД-2МС» как одно из исполнений семейства «Блок-2М». В заводском объявлении указан только муфель для «Блок-2М».', false, 'Reference', NULL),
	(3, 'Двухшпиндельный вертикальный шлифовальный станок MKY7840 или эквивалент', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Вертикальный шлифовальный станок с двумя шпинделями. Заказчик допускал эквивалент. Для MKY7840 изготовитель указывает вертикальную портальную компоновку и соосные верхнюю и нижнюю головки. В каталоге заявлены диаметр детали 5–80 мм и диаметр круга 400 мм.', false, 'Reference', NULL),
	(4, 'Электропечи конвейерные газонаполненные', NULL, 'БЛОК-5М', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Конвейерная электропечь. В портфолио поставщик сообщает о поставке четырёх единиц в конце 2023 года и пусконаладке в 2024 году. Поставщик указывает обозначение ПКВП.2505.01 для конвейерной печи типа «БЛОК-5М». Назначение — высокотемпературная пайка в защитной атмосфере.', false, 'Reference', NULL),
	(5, 'Электролизер', NULL, 'СЭУ-40', '2002/175к/т', NULL, NULL, NULL, NULL, NULL, NULL, 'Промышленное электролизное оборудование. В открытом реестре названы владелец, модель и заводской номер на дату заключения. В реестре названы назначение по типу оборудования — электролиз, модель СЭУ-40 и исторический заводской номер. Установка относится к промышленному газовому хозяйству.', false, 'Reference', NULL),
	(6, 'Воздухоразделительная установка', NULL, 'А-0,6', '506', NULL, NULL, NULL, NULL, NULL, NULL, 'Промышленное оборудование для разделения воздуха. В реестре указана эксплуатирующая организация на дату документа. В реестре А-0,6 описана как воздухоразделительная установка. Назначение класса — разделение компонентов воздуха.', false, 'Reference', NULL),
	(7, 'Камерная печь Тк.720.1650.ВП.3Ф с выкатным подом или эквивалент', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Камерная электрическая печь для обжига керамики. В ТЗ указан выкатной под и предусмотрен эквивалент. Требования закупки предусматривали ручной выкатной под и рабочую камеру 800 × 1500 × 600 мм. Объявление допускало эквивалент указанной модели.', false, 'Reference', NULL),
	(8, 'Пресс-автомат GK-180 Grabener или аналог', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Пресс-автомат для обработки металла давлением. Объявление допускало аналог. Каталог оборудования относит GK-180 Grabener к коленно-рычажным прессам. В показанной конфигурации указано усилие 180 т; характеристики рабочего хода различаются между опубликованными экземплярами.', false, 'Reference', NULL),
	(9, 'Искровой атомно-эмиссионный спектрометр Искролайн 300К или эквивалент', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Спектрометр для анализа состава металлов по спектру излучения. Объявление допускало эквивалент. Описание типа относит модификацию ИСКРОЛАЙН 300К к напольным оптико-эмиссионным спектрометрам. В документации указаны стационарный штатив и один или два спектрографа в зависимости от исполнения.', false, 'Reference', NULL),
	(10, 'Электроэрозионный станок для сверления отверстий с ЧПУ (супердрель)', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Электроэрозионное сверление отверстий с ЧПУ. В объявлении указан класс машины.', false, 'Reference', NULL),
	(11, 'Установка резки сырой керамики', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Разделение керамических заготовок до обжига.', false, 'Reference', NULL),
	(12, 'Установка литья керамической ленты', NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Формирование ленты из керамической композиции перед дальнейшей обработкой.', false, 'Reference', NULL),
	(13, 'Барабанная шаровая мельница для мокрого помола', NULL, 'МШМП 6', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Измельчение материала в барабане с футеровкой.', false, 'Reference', NULL),
	(14, 'Барабанная шаровая мельница для мокрого помола', NULL, 'МШКМП 120', NULL, NULL, NULL, NULL, NULL, NULL, NULL, 'Измельчение материала в барабане с футеровкой. Изготовитель обозначает МШКМП-120 как шаровую мельницу для мокрого помола с керамической футеровкой. Карта поставщика включает модель в перечень по Торжку.', false, 'Reference', NULL),
	(16, 'Конвейерная электропечь БЛОК-5М', 'MK-0352', 'БЛОК-5М', NULL, 1, 'Пайка, линия 2', 3, NULL, 'Operational', NULL, 'Высокотемпературная пайка в защитной атмосфере. При обслуживании учитываются состояние конвейера и показания измерительных каналов.', false, 'Working', NULL),
	(17, 'Шаровая мельница МШКМП 120', 'MK-0108', 'МШКМП 120', NULL, 1, 'Подготовка шихты, пост 2', 3, NULL, 'Operational', NULL, 'Мокрый помол материала в барабане с керамической футеровкой. Узлы осмотра — опоры барабана и уплотнение люка.', false, 'Working', NULL),
	(18, 'Вертикальный шлифовальный станок MKY7840', 'MK-0227', 'MKY7840', NULL, 1, 'Шлифование, пост 2', 3, NULL, 'Operational', NULL, 'Двухшпиндельная обработка заготовок. Верхняя и нижняя шлифовальные головки расположены соосно.', false, 'Working', NULL),
	(19, 'Пресс-автомат Grabener GK-180', 'MK-0153', 'Grabener GK-180', NULL, 1, 'Штамповка, пост 3', 3, NULL, 'Operational', NULL, 'Обработка металлических заготовок давлением. Для контроля положения заготовки используется упор оснастки.', false, 'Working', NULL),
	(20, 'Установка резки сырой керамики', 'MK-0124', NULL, NULL, 1, 'Раскрой, линия 1', 3, NULL, 'Operational', NULL, 'Раскрой керамических заготовок до обжига. По состоянию кромки оценивается качество реза.', false, 'Working', NULL),
	(21, 'Установка литья керамической ленты', 'MK-0119', NULL, NULL, 1, 'Формование, линия 1', 3, NULL, 'Operational', NULL, 'Формование ленты из керамической композиции. Состояние узла подачи влияет на равномерность слоя.', false, 'Working', NULL),
	(22, 'Торцешлифовальный полуавтомат МШ273', 'MO-0428', 'МШ273', NULL, 2, 'Чистовая обработка, пост 4', 8, NULL, 'Operational', NULL, 'Шлифование двух торцов детали. При осмотре контролируются состояние направляющих и подача охлаждающей жидкости.', false, 'Working', NULL),
	(15, 'Торцешлифовальный полуавтомат МШ273', 'MK-0214', 'МШ273', NULL, 1, 'Шлифование, пост 1', 3, NULL, 'Operational', NULL, 'Двустороннее шлифование торцов деталей. В техническом задании на ремонт указаны круги диаметром 450 мм, узлы подачи, смазки и охлаждения.', false, 'Working', NULL);

INSERT INTO mars.equipment_sources (id, equipment_id, kind, evidence, title, document_on, evidence_on, source_url, locator, verified_at, verified_by_id, confirmed_fields, verification_notes) VALUES
	(1, 1, 'OfficialDocument', 'HistoricalMention', 'Закупочная документация АО «Завод «МАРС»', '2022-09-05', NULL, 'https://z-mars.ru/netcat_files/multifile/2467/10/Proekt050922.pdf#page=1', 'Проект договора подряда № 37/08/22, пп. 1.1–1.3', '2026-12-12 16:48:10.876281+03', 1, '{"name": "Двухсторонний торцешлифовальный полуавтомат", "model": "МШ273"}', 'Проверено 2026-12-11. Документация и проект фиксируют наличие станка как предмет ремонта в 2022 году. Исполнение ремонта, учётные номера и работоспособность не установлены. Сведения подтверждены для указанного события. Текущий статус и состояние на 11.12.2026 не установлены. Связанный первоисточник: https://z-mars.ru/netcat_files/multifile/2467/10/ZakDok050922.pdf#page=18. Справка о модели. Значения приведены в документации ремонта и не являются результатами замеров действующего оборудования. https://z-mars.ru/netcat_files/multifile/2467/10/Proekt050922.pdf#page=7'),
	(2, 2, 'Procurement', 'ProcurementNeed', 'Архив закупок АО «Завод «МАРС»', '2025-07-01', NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=30&cur_cc=563', 'Раздел «Закупки», простая закупочная процедура от 01.07.2025 на поставку муфеля', '2026-12-12 16:48:11.116304+03', 1, '{"name": "Печь «Блок-2М» (упоминание в закупке муфеля)"}', 'Проверено 2026-12-11. Предмет закупки — муфель. Экземпляр печи, поставка детали, изготовитель, количество и текущее состояние не установлены. Сведения подтверждены для указанного события. Текущий статус и состояние на 11.12.2026 не установлены. Справка о модели. Исполнение печи, изготовитель заводской машины и совместимость изделий не установлены. https://orion32.ru/catalog/elektrotermicheskoe-oborudovanie/konveyernaya-elektropech-vodopad-2ms/'),
	(3, 3, 'Procurement', 'ProcurementNeed', 'Росэлторг. Запрос котировок АО «Завод «МАРС»', '2022-11-18', NULL, 'https://www.roseltorg.ru/procedure/COM18112200013', 'COM18112200013, приложение 3, раздел 5, таблица требований', '2026-12-12 16:48:11.15867+03', 1, '{"name": "Двухшпиндельный вертикальный шлифовальный станок MKY7840 или эквивалент"}', 'Проверено 2026-12-12. Доказана опубликованная потребность. Фактическая модель поставки, приёмка и наличие на 11.12.2026 не подтверждены. Связанный первоисточник: https://z-mars.ru/o-zavode/zakupki/?curPos=240&cur_cc=563. Справка о модели. Это параметры модели из каталога. Торжокская закупка допускала эквивалент. https://www.minder-semicon.com/en/cnc-gantry-vertical-axis-disc-double-end-grinding-machine-mky7840'),
	(4, 4, 'OfficialDocument', 'HistoricalMention', 'ООО «ОРИОН». Выполненные проекты', NULL, NULL, 'https://orion32.ru/our_work/ao_zavod_mars/', 'Карточка проекта АО «Завод «МАРС», блоки «Задача» и «Сроки»', '2026-12-12 16:48:11.200809+03', 1, '{"name": "Электропечи конвейерные газонаполненные", "model": "БЛОК-5М"}', 'Проверено 2026-12-12. Дата публикации кейса, учётные номера и распределение по подразделениям не указаны. Сведения подтверждены для указанного события. Текущий статус и состояние на 11.12.2026 не установлены. Справка о модели. Указание исполнений в каталоге не устанавливает комплектацию каждой из четырёх поставленных печей. https://orion32.ru/catalog/elektrotermicheskoe-oborudovanie/elektropech-konveyernaya-blok-5m/'),
	(5, 5, 'OfficialDocument', 'HistoricalMention', 'Открытый реестр заключений экспертизы промышленной безопасности', NULL, '2023-11-01', 'https://eo.nadzor-info.ru/expertise/4807747', 'Экспертиза 01-ТУ-28724-2023', '2026-12-12 16:48:11.242917+03', 1, '{"name": "Электролизер", "model": "СЭУ-40", "serial_number": "2002/175к/т"}', 'Проверено 2026-12-11. Тождество экземпляра 2017 года с записью 2023 года по опубликованным данным не доказано. Сведения подтверждены для указанного события. Текущий статус и состояние на 11.12.2026 не установлены. Связанный первоисточник: https://h2-systems.ru/customers. Справка о модели. Подробную техническую документацию и текущий статус по этой записи подтвердить нельзя. https://eo.nadzor-info.ru/expertise/4807747'),
	(6, 6, 'OfficialDocument', 'HistoricalMention', 'Открытый реестр заключений экспертизы промышленной безопасности', NULL, '2023-11-08', 'https://eo.nadzor-info.ru/expertise/4878601', 'Экспертиза 01-ТУ-29378-2023', '2026-12-12 16:48:11.285019+03', 1, '{"name": "Воздухоразделительная установка", "model": "А-0,6", "serial_number": "506"}', 'Проверено 2026-12-11. Сведения подтверждены для указанного события. Текущий статус и состояние на 11.12.2026 не установлены. Справка о модели. Марка продукта, изготовитель, характеристики исполнения и состояние № 506 по записи не установлены. https://eo.nadzor-info.ru/expertise/4878601'),
	(7, 7, 'Procurement', 'ProcurementNeed', 'Закупочная документация АО «Завод «МАРС»', '2022-10-03', NULL, 'https://z-mars.ru/netcat_files/multifile/2467/41/ZakDok021022.pdf#page=17', 'Приложение 3, техническое задание, разделы 1 и 2', '2026-12-12 16:48:11.327343+03', 1, '{"name": "Камерная печь Тк.720.1650.ВП.3Ф с выкатным подом или эквивалент"}', 'Проверено 2026-12-11. Доказана опубликованная потребность. Фактическая модель поставки, приёмка и наличие на 11.12.2026 не подтверждены. Справка о модели. Параметры относятся к техническому заданию, исполнение поставки не подтверждено. https://z-mars.ru/netcat_files/multifile/2467/41/ZakDok021022.pdf#page=18'),
	(8, 8, 'Procurement', 'ProcurementNeed', 'Архив закупок АО «Завод «МАРС»', '2024-01-26', NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=180&cur_cc=563', 'Раздел «Закупки», объявление от 26.01.2024 о пресс-автомате', '2026-12-12 16:48:11.369678+03', 1, '{"name": "Пресс-автомат GK-180 Grabener или аналог"}', 'Проверено 2026-12-11. Доказана опубликованная потребность. Фактическая модель поставки, приёмка и наличие на 11.12.2026 не подтверждены. Справка о модели. Карточка относится к оборудованию из каталога AREF. Модель и исполнение торжокского объекта не установлены. https://www.actemium.fr/app/uploads/sites/85/2023/01/Catalogue-machines-AREF-FR-.pdf#page=26'),
	(9, 9, 'Procurement', 'ProcurementNeed', 'Архив закупок АО «Завод «МАРС»', '2024-01-26', NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=180&cur_cc=563', 'Раздел «Закупки», объявление от 26.01.2024 о спектрометре', '2026-12-12 16:48:11.41258+03', 1, '{"name": "Искровой атомно-эмиссионный спектрометр Искролайн 300К или эквивалент"}', 'Проверено 2026-12-11. Доказана опубликованная потребность. Фактическая модель поставки, приёмка и наличие на 11.12.2026 не подтверждены. Справка о модели. Описание типа не удостоверяет выбор модели, комплектацию либо получение прибора заводом. https://propribory.ru/static/upl/08-02-2024/lnmS-OpYyTdjIoqi/78401-20.pdf#page=1'),
	(10, 10, 'Procurement', 'ProcurementNeed', 'Архив закупок АО «Завод «МАРС»', '2025-03-05', NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563', 'Объявление от 05.03.2025 о супердрели', '2026-12-12 16:48:11.473783+03', 1, '{"name": "Электроэрозионный станок для сверления отверстий с ЧПУ (супердрель)"}', 'Проверено 2026-12-11. Доказана опубликованная потребность. Фактическая модель поставки, приёмка и наличие на 11.12.2026 не подтверждены.'),
	(11, 11, 'Procurement', 'ProcurementNeed', 'Архив закупок АО «Завод «МАРС»', '2025-03-11', NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563', 'Раздел «Закупки», объявление от 11.03.2025 о поставке установки резки сырой керамики', '2026-12-12 16:48:11.535006+03', 1, '{"name": "Установка резки сырой керамики"}', 'Проверено 2026-12-11. Запрос предложений подтверждает потребность. Модель, исполнение, результат поставки и текущее наличие не установлены.'),
	(12, 12, 'Procurement', 'ProcurementNeed', 'ТЗ на поставку установки литья керамической ленты', '2022-07-22', NULL, 'https://z-mars.ru/netcat_files/multifile/2467/18/ZakDok220722.pdf#page=17', 'Приложение № 3 к закупочной документации от 22.07.2022', '2026-12-12 16:48:11.569091+03', 1, '{"name": "Установка литья керамической ленты"}', 'Проверено 2026-12-11. Запрос предложений подтверждает потребность. Рабочий экземпляр, приобретённая модификация и эксплуатационный статус не подтверждены. Связанный первоисточник: https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563.'),
	(13, 13, 'OfficialDocument', 'HistoricalMention', 'Архив закупок АО «Завод «МАРС»', NULL, NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563', 'Объявление о восстановлении футеровки двух мельниц, срок подачи 06.02.2025', '2026-12-12 16:48:11.602476+03', 1, '{"name": "Барабанная шаровая мельница для мокрого помола", "model": "МШМП 6"}', 'Проверено 2026-12-11. В одном объявлении упомянуты две модели и восстановление футеровки. Карточка не устанавливает соответствие объёма конкретной модели, дату публикации, факт ремонта и текущий статус.'),
	(14, 14, 'OfficialDocument', 'HistoricalMention', 'Архив закупок АО «Завод «МАРС»', NULL, NULL, 'https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563', 'Объявление о восстановлении футеровки двух мельниц, срок подачи 06.02.2025', '2026-12-12 16:48:11.636183+03', 1, '{"name": "Барабанная шаровая мельница для мокрого помола", "model": "МШКМП 120"}', 'Проверено 2026-12-11. В одном объявлении упомянуты две модели и восстановление футеровки. Карточка не устанавливает соответствие объёма конкретной модели, дату публикации, факт ремонта и текущий статус. Справка о модели. Карта не называет заказчика. Параметры установки, инвентарные данные и работоспособность конкретного экземпляра неизвестны. https://pkf-protem.ru/geografiya-ustanovlennogo-oborudovaniya'),
	(15, 15, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0214', 'MK-0214', '2026-12-12 16:48:14.511239+03', 1, '{"name": "Торцешлифовальный полуавтомат МШ273", "model": "МШ273", "site_id": 1, "instance": true, "location": "Шлифование, пост 1", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0214"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://z-mars.ru/netcat_files/multifile/2467/10/Proekt050922.pdf#page=7'),
	(16, 16, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0352', 'MK-0352', '2026-12-12 16:48:14.541421+03', 1, '{"name": "Конвейерная электропечь БЛОК-5М", "model": "БЛОК-5М", "site_id": 1, "instance": true, "location": "Пайка, линия 2", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0352"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://orion32.ru/catalog/elektrotermicheskoe-oborudovanie/elektropech-konveyernaya-blok-5m/'),
	(17, 17, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0108', 'MK-0108', '2026-12-12 16:48:14.565101+03', 1, '{"name": "Шаровая мельница МШКМП 120", "model": "МШКМП 120", "site_id": 1, "instance": true, "location": "Подготовка шихты, пост 2", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0108"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://pkf-protem.ru/geografiya-ustanovlennogo-oborudovaniya'),
	(18, 18, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0227', 'MK-0227', '2026-12-12 16:48:14.58746+03', 1, '{"name": "Вертикальный шлифовальный станок MKY7840", "model": "MKY7840", "site_id": 1, "instance": true, "location": "Шлифование, пост 2", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0227"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://www.minder-semicon.com/en/cnc-gantry-vertical-axis-disc-double-end-grinding-machine-mky7840'),
	(19, 19, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0153', 'MK-0153', '2026-12-12 16:48:14.608262+03', 1, '{"name": "Пресс-автомат Grabener GK-180", "model": "Grabener GK-180", "site_id": 1, "instance": true, "location": "Штамповка, пост 3", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0153"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://www.actemium.fr/app/uploads/sites/85/2023/01/Catalogue-machines-AREF-FR-.pdf#page=26'),
	(20, 20, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0124', 'MK-0124', '2026-12-12 16:48:14.630398+03', 1, '{"name": "Установка резки сырой керамики", "site_id": 1, "instance": true, "location": "Раскрой, линия 1", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0124"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://z-mars.ru/o-zavode/zakupki/?curPos=60&cur_cc=563'),
	(21, 21, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MK-0119', 'MK-0119', '2026-12-12 16:48:14.651767+03', 1, '{"name": "Установка литья керамической ленты", "site_id": 1, "instance": true, "location": "Формование, линия 1", "condition": "Operational", "custodian_id": 3, "inventory_number": "MK-0119"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://z-mars.ru/netcat_files/multifile/2467/18/ZakDok220722.pdf#page=17'),
	(22, 22, 'OfficialDocument', 'CurrentInstance', 'Ведомость размещения оборудования', NULL, NULL, 'https://localhost:24887/training-basis.html#MO-0428', 'MO-0428', '2026-12-12 16:48:14.672792+03', 1, '{"name": "Торцешлифовальный полуавтомат МШ273", "model": "МШ273", "site_id": 2, "instance": true, "location": "Чистовая обработка, пост 4", "condition": "Operational", "custodian_id": 8, "inventory_number": "MO-0428"}', 'Место установки и ответственный указаны по ведомости размещения оборудования. Сведения о модели приведены отдельно. https://z-mars.ru/netcat_files/multifile/2467/10/Proekt050922.pdf#page=7');

INSERT INTO mars.fault_categories (id, code, name, is_active) VALUES
	(1, 'MECH', 'Механика', true),
	(2, 'ELEC', 'Электрика', true),
	(3, 'CTRL', 'КИП и автоматика', true);

INSERT INTO mars.maintenance_tasks (id, equipment_id, site_id, template_id, related_task_id, title, status, planned_start_at, planned_minutes, created_by_id, created_at, assignee_id, started_at, finished_at, notes, completion_notes, voided_at, voided_by_id, void_reason, checklist) VALUES
	(2, 17, 1, 3, NULL, 'Осмотр барабана и опорных роликов', 'InProgress', '2026-12-19 11:49:00+03', 60, 2, '2026-12-19 11:44:36.528257+03', 4, '2026-12-19 11:50:36.665302+03', NULL, 'Сопоставить характер стука у опорного ролика с описанием в заявке на ремонт.', NULL, NULL, NULL, NULL, '[{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T08:53:36.753428Z", "description": "Осмотреть доступные поверхности барабана и ограждений опорных узлов.", "explanation": "Видимые участки барабана и ограждений осмотрены. Повреждений не выявлено.", "marked_by_id": 4}, {"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T08:56:36.850018Z", "description": "Проверить наличие стука у опорного ролика при вращении барабана.", "explanation": "При вращении барабана подтверждён повторяющийся стук, отмеченный в открытой заявке на диагностику опорного ролика.", "marked_by_id": 4, "repair_request_id": 4}, {"position": 3, "description": "Осмотреть контур прилегания загрузочного люка."}]'),
	(1, 15, 1, 1, NULL, 'Периодическое ТО шпиндельного узла', 'Completed', '2026-12-19 11:10:00+03', 45, 2, '2026-12-19 11:05:35.666988+03', 4, '2026-12-19 11:11:35.943312+03', '2026-12-19 11:22:36.369259+03', 'После замены вставки муфты проверить шпиндельный узел и показания датчика вибрации.', 'Пункты карты обслуживания выполнены. Во время контрольного прогона отклонений не обнаружено.', NULL, NULL, NULL, '[{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T08:14:36.056332Z", "description": "Осмотреть доступные поверхности и крепления ограждений шпиндельного узла.", "explanation": "Крепления и ограждения осмотрены, отклонений не обнаружено.", "marked_by_id": 4}, {"outcome": "Done", "position": 2, "marked_at": "2026-12-19T08:17:36.171624Z", "description": "Проверить показания контрольной индикации при пробном прогоне.", "explanation": "Индикация в ходе пробного прогона стабильна.", "marked_by_id": 4}, {"outcome": "Done", "position": 3, "marked_at": "2026-12-19T08:20:36.273901Z", "description": "Сверить отметку о состоянии муфты с журналом предыдущего обслуживания.", "explanation": "Сведения в журнале обслуживания соответствуют результатам осмотра.", "marked_by_id": 4}]'),
	(3, 16, 1, 2, NULL, 'Плановая проверка каналов контроля температуры', 'Scheduled', '2026-12-21 09:00:00+03', 75, 2, '2026-12-19 12:21:37.137922+03', 6, NULL, NULL, 'Сравнить показания каналов во время выдержки, передать замечания следующей смене.', NULL, NULL, NULL, NULL, '[{"position": 1, "description": "Осмотреть доступные соединения измерительных каналов."}, {"position": 2, "description": "Сопоставить показания каналов на контрольном интервале выдержки."}, {"position": 3, "description": "Отметить изменение показаний относительно предыдущей записи."}]'),
	(4, 15, 1, NULL, NULL, 'Внеплановый осмотр контура охлаждения', 'Cancelled', '2026-12-22 11:00:00+03', 30, 2, '2026-12-19 12:37:37.234352+03', 4, NULL, '2026-12-19 12:39:37.423334+03', 'Резервное окно на случай, если диагностика привода насоса потребует проверки контура.', NULL, NULL, NULL, NULL, '[{"position": 1, "description": "Осмотреть доступные соединения контура охлаждения."}]'),
	(7, 20, 1, NULL, NULL, 'Плановый осмотр инструмента и прижима раскроя', 'Scheduled', '2026-12-23 13:00:00+03', 45, 2, '2026-12-19 14:20:39.442011+03', 4, NULL, NULL, 'Осмотр провести на оснастке, предназначенной для контрольных пластин.', NULL, NULL, NULL, NULL, '[{"position": 1, "description": "Осмотреть видимую часть режущего элемента и контактную накладку прижима."}, {"position": 2, "description": "Сопоставить кромку контрольного образца с предыдущим образцом."}, {"position": 3, "description": "Записать состояние датчика края на контрольном проходе."}]'),
	(8, 21, 1, NULL, NULL, 'Проверка узла подачи и разливочной головки', 'Scheduled', '2026-12-24 10:30:00+03', 65, 2, '2026-12-19 14:37:39.546323+03', 5, NULL, NULL, 'Сохранить наблюдения о состоянии головки и подложки рядом с контрольными образцами ленты.', NULL, NULL, NULL, NULL, '[{"position": 1, "description": "Осмотреть доступный участок разливочной головки на наличие видимых остатков материала."}, {"position": 2, "description": "Сопоставить состояние подложки с внешним видом контрольной ленты."}, {"position": 3, "description": "Сверить запись об уровне в журнале разливки."}]'),
	(9, 19, 1, 5, NULL, 'Осмотр пресса после смены оснастки', 'Cancelled', '2026-12-26 15:00:00+03', 50, 2, '2026-12-19 15:11:39.707592+03', 6, NULL, '2026-12-19 15:13:39.796327+03', 'Проверить крепления после перехода на следующую партию заготовок.', NULL, NULL, NULL, NULL, '[{"position": 1, "description": "Осмотреть видимые крепления оснастки и защитные элементы."}, {"position": 2, "description": "Сопоставить сигналы исходного положения с журналом цикла."}, {"position": 3, "description": "Сверить положение контрольного образца с эталонной отметкой."}]'),
	(5, 18, 1, 4, NULL, 'Обслуживание стола и зоны шлифования', 'Completed', '2026-12-19 13:08:00+03', 55, 2, '2026-12-19 13:03:37.693618+03', 4, '2026-12-19 13:09:37.845929+03', '2026-12-19 13:20:38.463902+03', 'Сопоставить наблюдения с журналом контрольной серии. Следы охлаждения проверяются по отдельной заявке.', 'Стол и защитные элементы осмотрены. Проверка контура охлаждения остаётся в работе по отдельной заявке.', NULL, NULL, NULL, '[{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T10:12:38.054006Z", "description": "Осмотреть доступные поверхности стола и защитных элементов.", "explanation": "Доступные поверхности и крепления защитных элементов осмотрены.", "marked_by_id": 4}, {"outcome": "Done", "position": 2, "marked_at": "2026-12-19T10:15:38.147386Z", "description": "Сверить индикацию положения стола с журналом контрольного прогона.", "explanation": "Индикация положения совпала с записью контрольного прогона.", "marked_by_id": 4}, {"outcome": "NotApplicable", "position": 3, "marked_at": "2026-12-19T10:18:38.239955Z", "description": "Проверить наличие следов охлаждающей жидкости снаружи кожуха.", "explanation": "Станок работал без подачи жидкости. Проверка герметичности выделена в отдельную заявку.", "marked_by_id": 4}]'),
	(6, 19, 1, 5, NULL, 'Проверка оснастки и сигналов положения', 'InProgress', '2026-12-19 13:49:00+03', 70, 2, '2026-12-19 13:44:38.753044+03', 6, '2026-12-19 13:50:38.999845+03', NULL, 'Проверить оснастку и сопоставить задержку разрешения цикла с диагностической заявкой.', NULL, NULL, NULL, NULL, '[{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T10:53:39.102756Z", "description": "Осмотреть видимые крепления оснастки и защитные элементы.", "explanation": "Видимые крепления оснастки и защитные элементы осмотрены.", "marked_by_id": 6}, {"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T10:56:39.194039Z", "description": "Сопоставить сигналы исходного положения с журналом цикла.", "explanation": "На контрольном цикле повторилась задержка подтверждения исходного положения, описанная в открытой заявке.", "marked_by_id": 6, "repair_request_id": 10}, {"position": 3, "description": "Сверить положение контрольного образца с эталонной отметкой."}]');

INSERT INTO mars.maintenance_templates (id, site_id, name, equipment_type, is_active, checklist) VALUES
	(1, 1, 'МШ273 · Обслуживание шпиндельного узла', 'Шлифовальный станок МШ273', true, '[{"position": 1, "description": "Осмотреть доступные поверхности и крепления ограждений шпиндельного узла."}, {"position": 2, "description": "Проверить показания контрольной индикации при пробном прогоне."}, {"position": 3, "description": "Сверить отметку о состоянии муфты с журналом предыдущего обслуживания."}]'),
	(2, 1, 'БЛОК-5М · Контроль датчиков температуры', 'БЛОК-5М Орион', true, '[{"position": 1, "description": "Осмотреть доступные соединения измерительных каналов."}, {"position": 2, "description": "Сопоставить показания каналов на контрольном интервале выдержки."}, {"position": 3, "description": "Отметить изменение показаний относительно предыдущей записи."}]'),
	(3, 1, 'МШКМП 120 · Осмотр барабана и роликов', 'Шаровая мельница МШКМП 120', true, '[{"position": 1, "description": "Осмотреть доступные поверхности барабана и ограждений опорных узлов."}, {"position": 2, "description": "Проверить наличие стука у опорного ролика при вращении барабана."}, {"position": 3, "description": "Осмотреть контур прилегания загрузочного люка."}]'),
	(4, 1, 'MKY7840 · Осмотр стола и зоны шлифования', 'Шлифовальный станок MKY7840', true, '[{"position": 1, "description": "Осмотреть доступные поверхности стола и защитных элементов."}, {"position": 2, "description": "Сверить индикацию положения стола с журналом контрольного прогона."}, {"position": 3, "description": "Проверить наличие следов охлаждающей жидкости снаружи кожуха."}]'),
	(5, 1, 'GK-180 · Проверка оснастки пресса', 'Пресс GK-180 Grabener', true, '[{"position": 1, "description": "Осмотреть видимые крепления оснастки и защитные элементы."}, {"position": 2, "description": "Сопоставить сигналы исходного положения с журналом цикла."}, {"position": 3, "description": "Сверить положение контрольного образца с эталонной отметкой."}]');

INSERT INTO mars.notifications (id, recipient_id, message, created_at, read_at, event_key, kind, maintenance_task_id, repair_request_id) VALUES
	(1, 2, 'Поступила новая заявка', '2026-12-13 08:11:15.37384+03', NULL, 'v1:repair:event:67', 'RepairCreated', NULL, 1),
	(2, 4, 'Изменено назначение по заявке', '2026-12-13 08:16:15.750003+03', NULL, 'v1:repair:event:71', 'RepairAssigned', NULL, 1),
	(3, 4, 'Изменён срок заявки', '2026-12-13 08:16:15.750003+03', NULL, 'v1:repair:event:72', 'RepairDeadlineChanged', NULL, 1),
	(4, 3, 'Передан результат ремонта', '2026-12-13 09:36:16.981231+03', NULL, 'v1:repair:event:96', 'RepairResultSubmitted', NULL, 1),
	(5, 2, 'Заявка возвращена на доработку', '2026-12-13 09:44:17.215219+03', NULL, 'v1:repair:event:102', 'RepairReturned', NULL, 1),
	(6, 4, 'Изменено назначение по заявке', '2026-12-13 09:49:17.403187+03', NULL, 'v1:repair:event:107', 'RepairAssigned', NULL, 1),
	(7, 4, 'Изменён срок заявки', '2026-12-13 09:49:17.403187+03', NULL, 'v1:repair:event:108', 'RepairDeadlineChanged', NULL, 1),
	(8, 3, 'Передан результат ремонта', '2026-12-13 10:11:17.812277+03', NULL, 'v1:repair:event:118', 'RepairResultSubmitted', NULL, 1),
	(9, 2, 'Поступила новая заявка', '2026-12-13 11:45:18.18233+03', NULL, 'v1:repair:event:127', 'RepairCreated', NULL, 2),
	(10, 6, 'Изменено назначение по заявке', '2026-12-13 11:50:18.355348+03', NULL, 'v1:repair:event:131', 'RepairAssigned', NULL, 2),
	(11, 6, 'Изменён срок заявки', '2026-12-13 11:50:18.355348+03', NULL, 'v1:repair:event:132', 'RepairDeadlineChanged', NULL, 2),
	(12, 3, 'Передан результат ремонта', '2026-12-13 12:42:19.059943+03', NULL, 'v1:repair:event:150', 'RepairResultSubmitted', NULL, 2),
	(13, 2, 'Поступила новая заявка', '2026-12-13 14:32:19.319992+03', NULL, 'v1:repair:event:156', 'RepairCreated', NULL, 3),
	(14, 5, 'Изменено назначение по заявке', '2026-12-13 14:37:19.47886+03', NULL, 'v1:repair:event:160', 'RepairAssigned', NULL, 3),
	(15, 5, 'Изменён срок заявки', '2026-12-13 14:37:19.47886+03', NULL, 'v1:repair:event:161', 'RepairDeadlineChanged', NULL, 3),
	(16, 2, 'Поступила новая заявка', '2026-12-14 08:20:20.228056+03', NULL, 'v1:repair:event:176', 'RepairCreated', NULL, 4),
	(17, 4, 'Изменено назначение по заявке', '2026-12-14 08:25:20.383688+03', NULL, 'v1:repair:event:180', 'RepairAssigned', NULL, 4),
	(18, 4, 'Изменён срок заявки', '2026-12-14 08:25:20.383688+03', NULL, 'v1:repair:event:181', 'RepairDeadlineChanged', NULL, 4),
	(19, 2, 'Добавлен комментарий', '2026-12-14 09:42:21.360897+03', NULL, 'v1:repair:event:205', 'RepairComment', NULL, 4),
	(20, 3, 'Добавлен комментарий', '2026-12-14 09:42:21.360897+03', NULL, 'v1:repair:event:205', 'RepairComment', NULL, 4),
	(21, 2, 'Поступила новая заявка', '2026-12-14 10:26:21.600455+03', NULL, 'v1:repair:event:208', 'RepairCreated', NULL, 5),
	(22, 6, 'Изменено назначение по заявке', '2026-12-14 10:31:21.770233+03', NULL, 'v1:repair:event:212', 'RepairAssigned', NULL, 5),
	(23, 6, 'Изменён срок заявки', '2026-12-14 10:31:21.770233+03', NULL, 'v1:repair:event:213', 'RepairDeadlineChanged', NULL, 5),
	(24, 2, 'Поступила новая заявка', '2026-12-14 13:35:21.972549+03', NULL, 'v1:repair:event:217', 'RepairCreated', NULL, 6),
	(25, 2, 'Поступила новая заявка', '2026-12-14 15:12:22.256631+03', NULL, 'v1:repair:event:222', 'RepairCreated', NULL, 7);
INSERT INTO mars.notifications (id, recipient_id, message, created_at, read_at, event_key, kind, maintenance_task_id, repair_request_id) VALUES
	(26, 6, 'Изменено назначение по заявке', '2026-12-14 15:17:22.415885+03', NULL, 'v1:repair:event:226', 'RepairAssigned', NULL, 7),
	(27, 6, 'Изменён срок заявки', '2026-12-14 15:17:22.415885+03', NULL, 'v1:repair:event:227', 'RepairDeadlineChanged', NULL, 7),
	(28, 3, 'Передан результат ремонта', '2026-12-14 15:41:22.935904+03', NULL, 'v1:repair:event:239', 'RepairResultSubmitted', NULL, 7),
	(29, 2, 'Поступила новая заявка', '2026-12-15 08:06:23.400589+03', NULL, 'v1:repair:event:248', 'RepairCreated', NULL, 8),
	(30, 2, 'Поступила новая заявка', '2026-12-15 10:04:23.568613+03', NULL, 'v1:repair:event:251', 'RepairCreated', NULL, 9),
	(31, 4, 'Изменено назначение по заявке', '2026-12-15 10:09:23.722107+03', NULL, 'v1:repair:event:255', 'RepairAssigned', NULL, 9),
	(32, 4, 'Изменён срок заявки', '2026-12-15 10:09:23.722107+03', NULL, 'v1:repair:event:256', 'RepairDeadlineChanged', NULL, 9),
	(33, 2, 'Поступила новая заявка', '2026-12-15 14:47:24.348536+03', NULL, 'v1:repair:event:271', 'RepairCreated', NULL, 10),
	(34, 6, 'Изменено назначение по заявке', '2026-12-15 14:52:24.504148+03', NULL, 'v1:repair:event:275', 'RepairAssigned', NULL, 10),
	(35, 6, 'Изменён срок заявки', '2026-12-15 14:52:24.504148+03', NULL, 'v1:repair:event:276', 'RepairDeadlineChanged', NULL, 10),
	(36, 2, 'Добавлен комментарий', '2026-12-15 15:13:24.871417+03', NULL, 'v1:repair:event:288', 'RepairComment', NULL, 10),
	(37, 3, 'Добавлен комментарий', '2026-12-15 15:13:24.871417+03', NULL, 'v1:repair:event:288', 'RepairComment', NULL, 10),
	(38, 2, 'Поступила новая заявка', '2026-12-16 08:12:25.089691+03', NULL, 'v1:repair:event:291', 'RepairCreated', NULL, 11),
	(39, 4, 'Изменено назначение по заявке', '2026-12-16 08:17:25.245259+03', NULL, 'v1:repair:event:295', 'RepairAssigned', NULL, 11),
	(40, 4, 'Изменён срок заявки', '2026-12-16 08:17:25.245259+03', NULL, 'v1:repair:event:296', 'RepairDeadlineChanged', NULL, 11),
	(41, 3, 'Передан результат ремонта', '2026-12-16 08:41:25.609953+03', NULL, 'v1:repair:event:308', 'RepairResultSubmitted', NULL, 11),
	(42, 2, 'Поступила новая заявка', '2026-12-16 11:15:26.059889+03', NULL, 'v1:repair:event:317', 'RepairCreated', NULL, 12),
	(43, 5, 'Изменено назначение по заявке', '2026-12-16 11:20:26.245932+03', NULL, 'v1:repair:event:321', 'RepairAssigned', NULL, 12),
	(44, 5, 'Изменён срок заявки', '2026-12-16 11:20:26.245932+03', NULL, 'v1:repair:event:322', 'RepairDeadlineChanged', NULL, 12),
	(45, 2, 'Поступила новая заявка', '2026-12-16 13:08:27.090665+03', NULL, 'v1:repair:event:338', 'RepairCreated', NULL, 13),
	(46, 2, 'Поступила новая заявка', '2026-12-16 15:42:27.2594+03', NULL, 'v1:repair:event:341', 'RepairCreated', NULL, 14),
	(47, 4, 'Изменено назначение по заявке', '2026-12-16 15:47:27.419457+03', NULL, 'v1:repair:event:345', 'RepairAssigned', NULL, 14),
	(48, 4, 'Изменён срок заявки', '2026-12-16 15:47:27.419457+03', NULL, 'v1:repair:event:346', 'RepairDeadlineChanged', NULL, 14),
	(49, 2, 'Поступила новая заявка', '2026-12-17 08:45:28.242711+03', NULL, 'v1:repair:event:361', 'RepairCreated', NULL, 15),
	(50, 6, 'Изменено назначение по заявке', '2026-12-17 08:50:28.401891+03', NULL, 'v1:repair:event:365', 'RepairAssigned', NULL, 15);
INSERT INTO mars.notifications (id, recipient_id, message, created_at, read_at, event_key, kind, maintenance_task_id, repair_request_id) VALUES
	(51, 6, 'Изменён срок заявки', '2026-12-17 08:50:28.401891+03', NULL, 'v1:repair:event:366', 'RepairDeadlineChanged', NULL, 15),
	(52, 2, 'Истёк срок выполнения заявки', '2026-12-17 11:03:28.97916+03', NULL, 'v1:repair:5:deadline:1', 'RepairOverdue', NULL, 5),
	(53, 6, 'Истёк срок выполнения заявки', '2026-12-17 11:03:28.97916+03', NULL, 'v1:repair:5:deadline:1', 'RepairOverdue', NULL, 5),
	(54, 3, 'Передан результат ремонта', '2026-12-17 09:14:28.798833+03', NULL, 'v1:repair:event:389', 'RepairResultSubmitted', NULL, 15),
	(55, 2, 'Поступила новая заявка', '2026-12-17 11:03:29.0159+03', NULL, 'v1:repair:event:433', 'RepairCreated', NULL, 16),
	(56, 4, 'Изменено назначение по заявке', '2026-12-17 11:08:29.264601+03', NULL, 'v1:repair:event:437', 'RepairAssigned', NULL, 16),
	(57, 4, 'Изменён срок заявки', '2026-12-17 11:08:29.264601+03', NULL, 'v1:repair:event:438', 'RepairDeadlineChanged', NULL, 16),
	(58, 2, 'Добавлен комментарий', '2026-12-17 11:29:29.703967+03', NULL, 'v1:repair:event:450', 'RepairComment', NULL, 16),
	(59, 3, 'Добавлен комментарий', '2026-12-17 11:29:29.703967+03', NULL, 'v1:repair:event:450', 'RepairComment', NULL, 16),
	(60, 2, 'Поступила новая заявка', '2026-12-17 14:55:29.918598+03', NULL, 'v1:repair:event:453', 'RepairCreated', NULL, 17),
	(61, 5, 'Изменено назначение по заявке', '2026-12-17 15:00:30.169642+03', NULL, 'v1:repair:event:457', 'RepairAssigned', NULL, 17),
	(62, 5, 'Изменён срок заявки', '2026-12-17 15:00:30.169642+03', NULL, 'v1:repair:event:458', 'RepairDeadlineChanged', NULL, 17),
	(63, 2, 'Поступила новая заявка', '2026-12-18 08:32:30.962073+03', NULL, 'v1:repair:event:473', 'RepairCreated', NULL, 18),
	(64, 2, 'Поступила новая заявка', '2026-12-18 11:07:31.131985+03', NULL, 'v1:repair:event:476', 'RepairCreated', NULL, 19),
	(65, 4, 'Изменено назначение по заявке', '2026-12-18 11:12:31.292384+03', NULL, 'v1:repair:event:480', 'RepairAssigned', NULL, 19),
	(66, 4, 'Изменён срок заявки', '2026-12-18 11:12:31.292384+03', NULL, 'v1:repair:event:481', 'RepairDeadlineChanged', NULL, 19),
	(67, 3, 'Передан результат ремонта', '2026-12-18 11:36:31.771768+03', NULL, 'v1:repair:event:493', 'RepairResultSubmitted', NULL, 19),
	(68, 2, 'Поступила новая заявка', '2026-12-18 13:28:31.991329+03', NULL, 'v1:repair:event:499', 'RepairCreated', NULL, 20),
	(69, 5, 'Изменено назначение по заявке', '2026-12-18 13:33:32.146524+03', NULL, 'v1:repair:event:503', 'RepairAssigned', NULL, 20),
	(70, 5, 'Изменён срок заявки', '2026-12-18 13:33:32.146524+03', NULL, 'v1:repair:event:504', 'RepairDeadlineChanged', NULL, 20),
	(71, 2, 'Поступила новая заявка', '2026-12-19 08:17:32.757257+03', NULL, 'v1:repair:event:519', 'RepairCreated', NULL, 21),
	(72, 4, 'Изменено назначение по заявке', '2026-12-19 08:22:33.029048+03', NULL, 'v1:repair:event:523', 'RepairAssigned', NULL, 21),
	(73, 4, 'Изменён срок заявки', '2026-12-19 08:22:33.029048+03', NULL, 'v1:repair:event:524', 'RepairDeadlineChanged', NULL, 21),
	(74, 3, 'Передан результат ремонта', '2026-12-19 08:46:33.615525+03', NULL, 'v1:repair:event:536', 'RepairResultSubmitted', NULL, 21),
	(75, 2, 'Поступила новая заявка', '2026-12-19 09:36:33.94137+03', NULL, 'v1:repair:event:545', 'RepairCreated', NULL, 22);
INSERT INTO mars.notifications (id, recipient_id, message, created_at, read_at, event_key, kind, maintenance_task_id, repair_request_id) VALUES
	(76, 3, 'Передан результат ремонта', '2026-12-19 10:05:34.558975+03', NULL, 'v1:repair:event:562', 'RepairResultSubmitted', NULL, 22),
	(77, 4, 'Изменено назначение на ТО', '2026-12-19 11:05:35.680228+03', NULL, 'v1:maintenance:event:578', 'MaintenanceAssigned', 1, NULL),
	(78, 4, 'Изменено назначение на ТО', '2026-12-19 11:44:36.530723+03', NULL, 'v1:maintenance:event:591', 'MaintenanceAssigned', 2, NULL),
	(79, 6, 'Изменено назначение на ТО', '2026-12-19 12:21:37.140205+03', NULL, 'v1:maintenance:event:602', 'MaintenanceAssigned', 3, NULL),
	(80, 4, 'Изменено назначение на ТО', '2026-12-19 12:37:37.236705+03', NULL, 'v1:maintenance:event:605', 'MaintenanceAssigned', 4, NULL),
	(81, 4, 'Изменено назначение на ТО', '2026-12-19 13:03:37.696203+03', NULL, 'v1:maintenance:event:610', 'MaintenanceAssigned', 5, NULL),
	(82, 6, 'Изменено назначение на ТО', '2026-12-19 13:44:38.755248+03', NULL, 'v1:maintenance:event:623', 'MaintenanceAssigned', 6, NULL),
	(83, 4, 'Изменено назначение на ТО', '2026-12-19 14:20:39.444086+03', NULL, 'v1:maintenance:event:634', 'MaintenanceAssigned', 7, NULL),
	(84, 5, 'Изменено назначение на ТО', '2026-12-19 14:37:39.548663+03', NULL, 'v1:maintenance:event:637', 'MaintenanceAssigned', 8, NULL),
	(85, 6, 'Изменено назначение на ТО', '2026-12-19 15:11:39.710167+03', NULL, 'v1:maintenance:event:640', 'MaintenanceAssigned', 9, NULL),
	(86, 2, 'Добавлен комментарий', '2026-12-19 16:48:40.852338+03', NULL, 'v1:repair:event:645', 'RepairComment', NULL, 3),
	(87, 5, 'Добавлен комментарий', '2026-12-19 16:48:40.852338+03', NULL, 'v1:repair:event:645', 'RepairComment', NULL, 3),
	(88, 2, 'Истёк срок выполнения ТО', '2026-12-19 16:49:03.490877+03', NULL, 'v1:maintenance:2:plan:591', 'MaintenanceOverdue', 2, NULL),
	(89, 4, 'Истёк срок выполнения ТО', '2026-12-19 16:49:03.490877+03', NULL, 'v1:maintenance:2:plan:591', 'MaintenanceOverdue', 2, NULL),
	(90, 2, 'Истёк срок выполнения ТО', '2026-12-19 16:49:03.505485+03', NULL, 'v1:maintenance:6:plan:623', 'MaintenanceOverdue', 6, NULL),
	(91, 6, 'Истёк срок выполнения ТО', '2026-12-19 16:49:03.505485+03', NULL, 'v1:maintenance:6:plan:623', 'MaintenanceOverdue', 6, NULL);

INSERT INTO mars.repair_requests (id, equipment_id, site_id, equipment_name, inventory_number, author_id, subject, description, priority, status, fault_category_id, category_confirmed_by_id, category_notes, assignee_id, deadline_at, deadline_revision, related_request_id, distinct_fault_reason, reopen_count, created_at) VALUES
	(1, 15, 1, 'Торцешлифовальный полуавтомат МШ273', 'MK-0214', 3, 'Повышенная вибрация шпинделя при разгоне', 'При разгоне шпинделя появилась вибрация. На торцах деталей видны повторяющиеся риски. Станок остановлен, требуется осмотр привода.', 'High', 'Closed', 1, 2, NULL, 4, '2026-12-20 09:15:00+03', 2, NULL, NULL, 1, '2026-12-13 08:11:15.37384+03'),
	(2, 16, 1, 'Конвейерная электропечь БЛОК-5М', 'MK-0352', 3, 'Неустойчивые показания контрольной термопары', 'Во время выдержки на графике регистратора появляются короткие скачки температуры. Показания соседнего канала стабильны. Требуется проверить канал термопары.', 'Medium', 'Completed', 3, 2, NULL, 6, '2026-12-20 13:45:00+03', 1, NULL, NULL, 0, '2026-12-13 11:45:18.18233+03'),
	(3, 15, 1, 'Торцешлифовальный полуавтомат МШ273', 'MK-0214', 3, 'Насос охлаждения отключается после запуска', 'Через несколько секунд после пуска насоса прекращается подача охлаждающей жидкости. На панели появляется сигнал об отключении привода. Работа приостановлена.', 'High', 'Waiting', 2, 2, NULL, 5, '2026-12-21 16:30:00+03', 1, NULL, NULL, 0, '2026-12-13 14:32:19.319992+03'),
	(4, 17, 1, 'Шаровая мельница МШКМП 120', 'MK-0108', 3, 'Стук опорного ролика при вращении барабана', 'При пробном вращении барабана шаровой мельницы слышен повторяющийся стук возле одной опоры. На рабочей поверхности ролика заметна неравномерная дорожка контакта. Нужен осмотр ролика и его крепления.', 'Medium', 'InProgress', 1, 2, NULL, 4, '2026-12-21 15:00:00+03', 1, NULL, NULL, 0, '2026-12-14 08:20:20.228056+03'),
	(5, 16, 1, 'Конвейерная электропечь БЛОК-5М', 'MK-0352', 3, 'Задержка сигнала положения загрузочной заслонки', 'После закрытия заслонки печи индикатор положения включается с задержкой. Эффект замечен на двух контрольных циклах. Просьба проверить состояние датчика и крепления кронштейна.', 'High', 'New', NULL, NULL, NULL, 6, '2026-12-14 14:21:00+03', 1, NULL, NULL, 0, '2026-12-14 10:26:21.600455+03'),
	(6, 17, 1, 'Шаровая мельница МШКМП 120', 'MK-0108', 3, 'Сигнал низкого уровня смазки при прогоне', 'При запуске мельницы на панели появился сигнал о низком уровне смазки опорного узла. Требуется сверить показания с фактическим уровнем.', 'Low', 'Cancelled', NULL, NULL, NULL, NULL, NULL, 0, NULL, NULL, 0, '2026-12-14 13:35:21.972549+03'),
	(7, 18, 1, 'Вертикальный шлифовальный станок MKY7840', 'MK-0227', 3, 'Редкая потеря отметки исходного положения стола', 'После смены программы на панели станка один раз пропала отметка исходного положения стола. Требуется проверить сигнал датчика при возврате.', 'Low', 'Closed', 3, 2, NULL, 6, '2026-12-20 16:30:00+03', 1, NULL, NULL, 0, '2026-12-14 15:12:22.256631+03'),
	(8, 18, 1, 'Вертикальный шлифовальный станок MKY7840', 'MK-0227', 3, 'Следы охлаждающей жидкости рядом с кожухом', 'После обработки детали на полу возле кожуха обнаружены свежие следы охлаждающей жидкости. Место утечки пока не установлено.', 'Medium', 'New', NULL, NULL, NULL, NULL, NULL, 0, NULL, NULL, 0, '2026-12-15 08:06:23.400589+03'),
	(9, 18, 1, 'Вертикальный шлифовальный станок MKY7840', 'MK-0227', 3, 'Неровный ход механизма правки', 'При проверке хода механизма правки ощущается заедание на участке перемещения. Внешне препятствия не обнаружены. Требуется отдельное окно для наблюдения за узлом.', 'Medium', 'Waiting', 1, 2, NULL, 4, '2026-12-23 09:15:00+03', 1, NULL, NULL, 0, '2026-12-15 10:04:23.568613+03'),
	(10, 19, 1, 'Пресс-автомат Grabener GK-180', 'MK-0153', 3, 'Задержка подтверждения исходного положения', 'После возврата подвижного узла пресс с задержкой выдаёт разрешение на следующий цикл. В журнале порядок сигналов сохранён, но пауза увеличилась.', 'High', 'InProgress', 3, 2, NULL, 6, '2026-12-20 13:45:00+03', 1, NULL, NULL, 0, '2026-12-15 14:47:24.348536+03'),
	(11, 19, 1, 'Пресс-автомат Grabener GK-180', 'MK-0153', 3, 'Заготовка смещается относительно упора', 'Метка на заготовке не совпадает с отметкой на оснастке. При повторной установке величина смещения меняется.', 'Medium', 'Closed', 1, 2, NULL, 4, '2026-12-20 16:30:00+03', 1, NULL, NULL, 0, '2026-12-16 08:12:25.089691+03'),
	(12, 19, 1, 'Пресс-автомат Grabener GK-180', 'MK-0153', 3, 'Погасла подсветка зоны загрузки', 'Во время загрузки погасла подсветка рабочего места. Привод и панель управления работают.', 'Low', 'Cancelled', 2, 2, NULL, 5, '2026-12-21 15:00:00+03', 1, NULL, NULL, 0, '2026-12-16 11:15:26.059889+03'),
	(13, 20, 1, 'Установка резки сырой керамики', 'MK-0124', 3, 'Сколы на кромке после раскроя сырой керамики', 'На нескольких пластинах после раскроя появились мелкие сколы вдоль одной стороны. Наблюдение повторяется при одинаковом положении заготовки. Нужно проверить состояние инструмента и прижима.', 'High', 'New', NULL, NULL, NULL, NULL, NULL, 0, NULL, NULL, 0, '2026-12-16 13:08:27.090665+03'),
	(14, 20, 1, 'Установка резки сырой керамики', 'MK-0124', 3, 'Следы задира на поверхности прижима', 'На сырой керамической заготовке остаётся отпечаток вдоль линии прижима. При осмотре на контактной накладке найдены следы задира. Пробу направили для подтверждения причины.', 'Medium', 'Waiting', 1, 2, NULL, 4, '2026-12-22 13:45:00+03', 1, NULL, NULL, 0, '2026-12-16 15:42:27.2594+03'),
	(15, 20, 1, 'Установка резки сырой керамики', 'MK-0124', 3, 'Не распознаётся метка края пластины', 'Метка края периодически отсутствует в журнале контрольного прохода. Отклонение связано с одним положением образца относительно датчика.', 'Medium', 'Completed', 3, 2, NULL, 6, '2026-12-20 16:30:00+03', 1, NULL, NULL, 0, '2026-12-17 08:45:28.242711+03'),
	(16, 21, 1, 'Установка литья керамической ленты', 'MK-0119', 3, 'Продольные полосы на керамической ленте', 'Вдоль правого края ленты заметны полосы. На следующем отрезке дефект повторился в тех же местах. Требуется осмотреть разливочную головку.', 'High', 'InProgress', 1, 2, NULL, 4, '2026-12-21 15:00:00+03', 1, NULL, NULL, 0, '2026-12-17 11:03:29.0159+03'),
	(17, 21, 1, 'Установка литья керамической ленты', 'MK-0119', 3, 'Прерывается индикация привода подложки', 'Во время литья гаснет индикатор привода подложки. Оператор отметил время сбоя и остановил установку для осмотра.', 'Medium', 'Waiting', 2, 2, NULL, 5, '2026-12-22 09:15:00+03', 1, NULL, NULL, 0, '2026-12-17 14:55:29.918598+03'),
	(18, 21, 1, 'Установка литья керамической ленты', 'MK-0119', 3, 'Нестабильная регистрация уровня в ёмкости подачи', 'После разливки в журнале появились резкие скачки уровня. Видимых изменений толщины ленты нет. Требуется сверка показаний датчика.', 'Low', 'New', NULL, NULL, NULL, NULL, NULL, 0, NULL, NULL, 0, '2026-12-18 08:32:30.962073+03'),
	(19, 15, 1, 'Торцешлифовальный полуавтомат МШ273', 'MK-0214', 3, 'Стол неравномерно перемещается на пробном проходе', 'На одном участке стола при холостом перемещении наблюдается заметная пауза. После паузы ход восстанавливается. Нужны осмотр доступной поверхности и повторный контрольный проход.', 'Medium', 'Completed', 1, 2, NULL, 4, '2026-12-20 16:30:00+03', 1, NULL, NULL, 0, '2026-12-18 11:07:31.131985+03'),
	(20, 16, 1, 'Конвейерная электропечь БЛОК-5М', 'MK-0352', 3, 'На панели исчез журнал состояния нагрева', 'Во время цикла панель перестала показывать журнал состояния нагрева, хотя запись контрольного регистратора сохранилась. Требуется сверка питания панели с независимой записью.', 'Medium', 'Waiting', 2, 2, NULL, 5, '2026-12-21 15:00:00+03', 1, NULL, NULL, 0, '2026-12-18 13:28:31.991329+03'),
	(21, 17, 1, 'Шаровая мельница МШКМП 120', 'MK-0108', 3, 'Следы просыпи вокруг загрузочного люка барабана', 'После вращения барабана у загрузочного люка обнаружены следы материала. На стенке барабана повреждений нет. Требуется проверить прилегание уплотнения.', 'Medium', 'Closed', 1, 2, NULL, 4, '2026-12-20 09:15:00+03', 1, NULL, NULL, 0, '2026-12-19 08:17:32.757257+03'),
	(22, 19, 1, 'Пресс-автомат Grabener GK-180', 'MK-0153', 3, 'Счётчик пропускает отдельные циклы пресса', 'После перерыва в работе показания счётчика на панели расходятся с числом обработанных заготовок. Нужно проверить регистрацию сигнала конца цикла.', 'Medium', 'New', 3, 2, NULL, NULL, NULL, 1, NULL, NULL, 1, '2026-12-19 09:36:33.94137+03');

INSERT INTO mars.roles (id, name, normalized_name, concurrency_stamp) VALUES
	(1, 'SiteMaster', 'SITEMASTER', 'role-1'),
	(2, 'RepairCoordinator', 'REPAIRCOORDINATOR', 'role-2'),
	(3, 'Technician', 'TECHNICIAN', 'role-3'),
	(4, 'Manager', 'MANAGER', 'role-4'),
	(5, 'Administrator', 'ADMINISTRATOR', 'role-5');

INSERT INTO mars.sites (id, code, name, is_active) VALUES
	(1, 'MK', 'Участок металлокерамики', true),
	(2, 'MO', 'Участок механической обработки', true);

INSERT INTO mars.user_roles (user_id, role_id) VALUES
	(1, 5),
	(2, 2),
	(3, 1),
	(4, 3),
	(5, 3),
	(6, 3),
	(7, 4),
	(8, 4);

INSERT INTO mars.user_sites (user_id, site_id) VALUES
	(2, 1),
	(3, 1),
	(4, 1),
	(5, 1),
	(6, 1),
	(7, 1),
	(8, 2);

INSERT INTO mars.users (id, full_name, is_active, must_change_password, user_name, normalized_user_name, email_confirmed, security_stamp, concurrency_stamp, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count) VALUES
    (1, 'Соколов Андрей Викторович', true, false, 'a.sokolov', 'A.SOKOLOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (2, 'Лебедев Илья Сергеевич', true, false, 'i.lebedev', 'I.LEBEDEV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (3, 'Орлов Дмитрий Павлович', true, false, 'd.orlov', 'D.ORLOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (4, 'Белов Сергей Игоревич', true, false, 's.belov', 'S.BELOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (5, 'Кузнецов Виктор Олегович', true, false, 'v.kuznetsov', 'V.KUZNETSOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (6, 'Власов Алексей Петрович', true, false, 'a.vlasov', 'A.VLASOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (7, 'Волкова Ирина Андреевна', true, false, 'i.volkova', 'I.VOLKOVA', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0),
    (8, 'Морозов Павел Иванович', true, false, 'p.morozov', 'P.MOROZOV', false, gen_random_uuid()::text, gen_random_uuid()::text, false, false, true, 0);

INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(1, 1, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.00015+03', '4a9d0d12-05f6-41f4-b34f-2015b03ef964', NULL, '{"kind": "OfficialDocument", "title": "Закупочная документация АО «Завод «МАРС»", "source_id": 1}', NULL, NULL, NULL, NULL, NULL, '773'),
	(2, 1, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.001731+03', '4a9d0d12-05f6-41f4-b34f-2015b03ef964', NULL, '{"mode": "Reference", "name": "Двухсторонний торцешлифовальный полуавтомат"}', NULL, NULL, NULL, NULL, NULL, '773'),
	(3, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.00204+03', '4a9d0d12-05f6-41f4-b34f-2015b03ef964', NULL, '{"id": 1}', NULL, NULL, 'CreateEquipment', '6cfd1a6b-6309-54a8-8c41-c6f957ab018b', '\xb0981e029149a3cf068f4db0f2d0b6d882412147bedb61a5407aee9c93a61fc8', '773'),
	(4, 2, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.120943+03', '3351b24d-f5c7-48b2-978d-35a84871b160', NULL, '{"kind": "Procurement", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 2}', NULL, NULL, NULL, NULL, NULL, '778'),
	(5, 2, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.121352+03', '3351b24d-f5c7-48b2-978d-35a84871b160', NULL, '{"mode": "Reference", "name": "Печь «Блок-2М» (упоминание в закупке муфеля)"}', NULL, NULL, NULL, NULL, NULL, '778'),
	(6, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.121642+03', '3351b24d-f5c7-48b2-978d-35a84871b160', NULL, '{"id": 2}', NULL, NULL, 'CreateEquipment', '2b128f1e-1f8f-5462-8348-03e52f3be3a4', '\x383be38cee014943bc907c2cf30b5aeca3519b0dc33e8cd88cd6c1e555efa9ac', '778'),
	(7, 3, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.163057+03', '7d550dbf-03bc-4abb-9804-1bc3efe0a0dd', NULL, '{"kind": "Procurement", "title": "Росэлторг. Запрос котировок АО «Завод «МАРС»", "source_id": 3}', NULL, NULL, NULL, NULL, NULL, '783'),
	(8, 3, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.163576+03', '7d550dbf-03bc-4abb-9804-1bc3efe0a0dd', NULL, '{"mode": "Reference", "name": "Двухшпиндельный вертикальный шлифовальный станок MKY7840 или эквивалент"}', NULL, NULL, NULL, NULL, NULL, '783'),
	(9, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.16396+03', '7d550dbf-03bc-4abb-9804-1bc3efe0a0dd', NULL, '{"id": 3}', NULL, NULL, 'CreateEquipment', 'd8ad5746-658d-5240-8c99-35cadee43416', '\x34769fa576c2df8773b4aa662df794b26dbde3ed0662b07280f0855a07caebd8', '783'),
	(10, 4, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.204981+03', '9a3393af-691a-49bd-a640-b32fe0dbf568', NULL, '{"kind": "OfficialDocument", "title": "ООО «ОРИОН». Выполненные проекты", "source_id": 4}', NULL, NULL, NULL, NULL, NULL, '788'),
	(11, 4, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.2054+03', '9a3393af-691a-49bd-a640-b32fe0dbf568', NULL, '{"mode": "Reference", "name": "Электропечи конвейерные газонаполненные"}', NULL, NULL, NULL, NULL, NULL, '788'),
	(12, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.20569+03', '9a3393af-691a-49bd-a640-b32fe0dbf568', NULL, '{"id": 4}', NULL, NULL, 'CreateEquipment', '9c09a9f1-a67d-5bb6-87aa-556429742183', '\x94cdd3527c9faef66b9012e5566d4384ae70d885118642e0d60221cf00d396b8', '788'),
	(13, 5, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.247727+03', 'b2fbf0a3-94fa-46d7-a547-31a667f29e8f', NULL, '{"kind": "OfficialDocument", "title": "Открытый реестр заключений экспертизы промышленной безопасности", "source_id": 5}', NULL, NULL, NULL, NULL, NULL, '793'),
	(14, 5, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.248222+03', 'b2fbf0a3-94fa-46d7-a547-31a667f29e8f', NULL, '{"mode": "Reference", "name": "Электролизер"}', NULL, NULL, NULL, NULL, NULL, '793'),
	(15, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.248574+03', 'b2fbf0a3-94fa-46d7-a547-31a667f29e8f', NULL, '{"id": 5}', NULL, NULL, 'CreateEquipment', '80e39534-aa30-5500-8179-f04b633103c0', '\x112a2bba3177a7d95f3cc49d915e9e3a4675e23dcdabc0645bf1e4f05f3499d5', '793'),
	(16, 6, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.289301+03', 'da03c660-622c-4f2f-90e7-fb66cd7c87f8', NULL, '{"kind": "OfficialDocument", "title": "Открытый реестр заключений экспертизы промышленной безопасности", "source_id": 6}', NULL, NULL, NULL, NULL, NULL, '798'),
	(17, 6, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.28984+03', 'da03c660-622c-4f2f-90e7-fb66cd7c87f8', NULL, '{"mode": "Reference", "name": "Воздухоразделительная установка"}', NULL, NULL, NULL, NULL, NULL, '798'),
	(18, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.290259+03', 'da03c660-622c-4f2f-90e7-fb66cd7c87f8', NULL, '{"id": 6}', NULL, NULL, 'CreateEquipment', 'cba1389b-d726-542f-814b-1f131271463e', '\x0a760e21cc7c3793afd3e946ca4a6ed487465c9dd8b2db65c4db1de1732326ce', '798'),
	(19, 7, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.331582+03', 'ea84da79-9a67-4400-a8a6-9bdbb74afd26', NULL, '{"kind": "Procurement", "title": "Закупочная документация АО «Завод «МАРС»", "source_id": 7}', NULL, NULL, NULL, NULL, NULL, '803'),
	(20, 7, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.332075+03', 'ea84da79-9a67-4400-a8a6-9bdbb74afd26', NULL, '{"mode": "Reference", "name": "Камерная печь Тк.720.1650.ВП.3Ф с выкатным подом или эквивалент"}', NULL, NULL, NULL, NULL, NULL, '803'),
	(21, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.33243+03', 'ea84da79-9a67-4400-a8a6-9bdbb74afd26', NULL, '{"id": 7}', NULL, NULL, 'CreateEquipment', '6ad8dcc7-37b6-554b-860c-aa4f2b012ac2', '\xa6c0731cad8e52a6908f3c7b04444804797891112420ce8fd87a1d41ab1c4821', '803'),
	(22, 8, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.374667+03', 'db0c54c2-e451-481a-ab0b-d404ac5e91fc', NULL, '{"kind": "Procurement", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 8}', NULL, NULL, NULL, NULL, NULL, '808'),
	(23, 8, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.375187+03', 'db0c54c2-e451-481a-ab0b-d404ac5e91fc', NULL, '{"mode": "Reference", "name": "Пресс-автомат GK-180 Grabener или аналог"}', NULL, NULL, NULL, NULL, NULL, '808'),
	(24, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.375547+03', 'db0c54c2-e451-481a-ab0b-d404ac5e91fc', NULL, '{"id": 8}', NULL, NULL, 'CreateEquipment', '951dcfe6-4b3b-5213-82ae-75ce10bf4867', '\xfdc5da7f128d2e8e0f708c508d8a7c30e38592e21ce7497de6d149485093384c', '808'),
	(25, 9, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.424302+03', 'd38623c7-0a2e-4dd2-8425-6f1c204961c1', NULL, '{"kind": "Procurement", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 9}', NULL, NULL, NULL, NULL, NULL, '813');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(26, 9, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.424801+03', 'd38623c7-0a2e-4dd2-8425-6f1c204961c1', NULL, '{"mode": "Reference", "name": "Искровой атомно-эмиссионный спектрометр Искролайн 300К или эквивалент"}', NULL, NULL, NULL, NULL, NULL, '813'),
	(27, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.425111+03', 'd38623c7-0a2e-4dd2-8425-6f1c204961c1', NULL, '{"id": 9}', NULL, NULL, 'CreateEquipment', '6ea67a60-645a-5328-8787-a00ba48c865e', '\x73c706ead099b0eae0ad4602cab782109760234199f3d0036a86bd6f12251fad', '813'),
	(28, 10, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.478156+03', 'c6aa00dd-fa49-4b84-a25a-70765ec5e2a4', NULL, '{"kind": "Procurement", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 10}', NULL, NULL, NULL, NULL, NULL, '818'),
	(29, 10, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.478577+03', 'c6aa00dd-fa49-4b84-a25a-70765ec5e2a4', NULL, '{"mode": "Reference", "name": "Электроэрозионный станок для сверления отверстий с ЧПУ (супердрель)"}', NULL, NULL, NULL, NULL, NULL, '818'),
	(30, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.47887+03', 'c6aa00dd-fa49-4b84-a25a-70765ec5e2a4', NULL, '{"id": 10}', NULL, NULL, 'CreateEquipment', '6cb3b3ef-c964-53bd-8848-c22eb7eea933', '\x83056b176b45e90de6dfe9ddb9d41f3c2242ece084fe92e833aa9c1af1bc48b2', '818'),
	(31, 11, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.53855+03', 'c6686439-ddab-4ab6-9a92-85de544334bb', NULL, '{"kind": "Procurement", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 11}', NULL, NULL, NULL, NULL, NULL, '823'),
	(32, 11, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.539006+03', 'c6686439-ddab-4ab6-9a92-85de544334bb', NULL, '{"mode": "Reference", "name": "Установка резки сырой керамики"}', NULL, NULL, NULL, NULL, NULL, '823'),
	(33, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.539327+03', 'c6686439-ddab-4ab6-9a92-85de544334bb', NULL, '{"id": 11}', NULL, NULL, 'CreateEquipment', '18000a5d-2a59-56d6-82ce-1878388e82c1', '\xdd4dd22a178e7dda66f83f34fd5c8acdb4e340f603009dde38ddae385e6ec204', '823'),
	(34, 12, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.572611+03', '96978f5a-f5d1-4365-81c7-d75799543579', NULL, '{"kind": "Procurement", "title": "ТЗ на поставку установки литья керамической ленты", "source_id": 12}', NULL, NULL, NULL, NULL, NULL, '828'),
	(35, 12, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.573033+03', '96978f5a-f5d1-4365-81c7-d75799543579', NULL, '{"mode": "Reference", "name": "Установка литья керамической ленты"}', NULL, NULL, NULL, NULL, NULL, '828'),
	(36, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.573339+03', '96978f5a-f5d1-4365-81c7-d75799543579', NULL, '{"id": 12}', NULL, NULL, 'CreateEquipment', '5e1fde52-421f-5bb8-84c9-e609743f5f14', '\x25253a1610cb31901df3203a54b747abf447a0f8a568840f907bbaf02f299f50', '828'),
	(37, 13, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.605875+03', '2c9fd16f-1771-4c42-b1c5-ce78a14e318b', NULL, '{"kind": "OfficialDocument", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 13}', NULL, NULL, NULL, NULL, NULL, '833'),
	(38, 13, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.606299+03', '2c9fd16f-1771-4c42-b1c5-ce78a14e318b', NULL, '{"mode": "Reference", "name": "Барабанная шаровая мельница для мокрого помола"}', NULL, NULL, NULL, NULL, NULL, '833'),
	(39, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.606599+03', '2c9fd16f-1771-4c42-b1c5-ce78a14e318b', NULL, '{"id": 13}', NULL, NULL, 'CreateEquipment', 'babef4f9-b7fe-5cac-83bc-a10986bae253', '\xe8e4470e282e03cb15422ce0b596d2aaf135977900711f8808f14db36730c523', '833'),
	(40, 14, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.639965+03', '1b0bdf77-8d32-494f-a5c5-b001d67ec16c', NULL, '{"kind": "OfficialDocument", "title": "Архив закупок АО «Завод «МАРС»", "source_id": 14}', NULL, NULL, NULL, NULL, NULL, '838'),
	(41, 14, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.640474+03', '1b0bdf77-8d32-494f-a5c5-b001d67ec16c', NULL, '{"mode": "Reference", "name": "Барабанная шаровая мельница для мокрого помола"}', NULL, NULL, NULL, NULL, NULL, '838'),
	(42, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:11.640809+03', '1b0bdf77-8d32-494f-a5c5-b001d67ec16c', NULL, '{"id": 14}', NULL, NULL, 'CreateEquipment', '1d3aa1a2-4c42-599a-8b93-ffc2665ba000', '\x52a87884637a97f22956ff72328c9bfe1bdd4c04ba62832c84af074aa61e75a1', '838'),
	(43, 15, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.520013+03', 'adec5045-6a32-47fd-b518-8ef809e2fbc8', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 15}', NULL, NULL, NULL, NULL, NULL, '941'),
	(44, 15, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.520485+03', 'adec5045-6a32-47fd-b518-8ef809e2fbc8', NULL, '{"mode": "Working", "name": "Торцешлифовальный полуавтомат МШ273"}', NULL, NULL, NULL, NULL, NULL, '941'),
	(45, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.520796+03', 'adec5045-6a32-47fd-b518-8ef809e2fbc8', NULL, '{"id": 15}', NULL, NULL, 'CreateEquipment', 'dd02e883-7aa0-59b6-8274-d61d686e6093', '\x348052ec1fc77651e6db778e79aebd87733c70c4d66a072a2ad9a20f1351efc5', '941'),
	(46, 16, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.545722+03', 'd6890b9a-3d8e-4fed-8a98-8f461aff2acb', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 16}', NULL, NULL, NULL, NULL, NULL, '945'),
	(47, 16, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.546237+03', 'd6890b9a-3d8e-4fed-8a98-8f461aff2acb', NULL, '{"mode": "Working", "name": "Конвейерная электропечь БЛОК-5М"}', NULL, NULL, NULL, NULL, NULL, '945'),
	(48, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.546609+03', 'd6890b9a-3d8e-4fed-8a98-8f461aff2acb', NULL, '{"id": 16}', NULL, NULL, 'CreateEquipment', 'e17419a0-a9a4-538a-88bb-5f1a91b13367', '\x6260263650e809fa49acb915d9365fd41e69a0d182042f5371ebd884b476abff', '945'),
	(49, 17, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.569198+03', 'f6099b4d-13dc-4cfc-9920-1c9889dbc05a', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 17}', NULL, NULL, NULL, NULL, NULL, '949'),
	(50, 17, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.569707+03', 'f6099b4d-13dc-4cfc-9920-1c9889dbc05a', NULL, '{"mode": "Working", "name": "Шаровая мельница МШКМП 120"}', NULL, NULL, NULL, NULL, NULL, '949');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(51, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.570121+03', 'f6099b4d-13dc-4cfc-9920-1c9889dbc05a', NULL, '{"id": 17}', NULL, NULL, 'CreateEquipment', '4600c7d7-6e2a-52f7-823c-f9d8f65f8181', '\x755dbaef8f04d2c04eb6318e6f945f79ec41eb36dd02665e55807560be55fa3d', '949'),
	(52, 18, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.590885+03', '3ed62897-e1ae-4327-b0a2-ed6ff64519de', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 18}', NULL, NULL, NULL, NULL, NULL, '953'),
	(53, 18, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.591296+03', '3ed62897-e1ae-4327-b0a2-ed6ff64519de', NULL, '{"mode": "Working", "name": "Вертикальный шлифовальный станок MKY7840"}', NULL, NULL, NULL, NULL, NULL, '953'),
	(54, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.591592+03', '3ed62897-e1ae-4327-b0a2-ed6ff64519de', NULL, '{"id": 18}', NULL, NULL, 'CreateEquipment', 'ba58db9a-c383-5b3f-8d7c-a4145f222cbc', '\x03cb54900a35f4031990fa76b33271a383384ff724afac312b1d2affbf942ed8', '953'),
	(55, 19, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.611693+03', '701d35bb-9948-42b1-b81a-227f106da780', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 19}', NULL, NULL, NULL, NULL, NULL, '957'),
	(56, 19, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.612115+03', '701d35bb-9948-42b1-b81a-227f106da780', NULL, '{"mode": "Working", "name": "Пресс-автомат Grabener GK-180"}', NULL, NULL, NULL, NULL, NULL, '957'),
	(57, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.61241+03', '701d35bb-9948-42b1-b81a-227f106da780', NULL, '{"id": 19}', NULL, NULL, 'CreateEquipment', '27275be5-66b7-5298-8739-caaa39478f3b', '\xde20fdc812320bf8671af75376b60cc93e20cbd1b418cd6e552cc9dee08145a0', '957'),
	(58, 20, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.633817+03', '5b952b6d-0ebd-4cd3-9e19-e630a2115bb7', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 20}', NULL, NULL, NULL, NULL, NULL, '961'),
	(59, 20, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.634336+03', '5b952b6d-0ebd-4cd3-9e19-e630a2115bb7', NULL, '{"mode": "Working", "name": "Установка резки сырой керамики"}', NULL, NULL, NULL, NULL, NULL, '961'),
	(364, NULL, 15, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-17 08:50:28.405281+03', 'c8b0310c-7417-494a-9c3e-8f2aeddc5641', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1798'),
	(60, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.634702+03', '5b952b6d-0ebd-4cd3-9e19-e630a2115bb7', NULL, '{"id": 20}', NULL, NULL, 'CreateEquipment', 'b65eeed7-cb64-5c25-8db8-31e05c5a2b2f', '\x113bd0570493630cc75b16c33693986f7ca1684003811072c7a43897b633a9fc', '961'),
	(61, 21, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.655294+03', '2fff4b7c-4edc-4e7a-b47f-83107979b555', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 21}', NULL, NULL, NULL, NULL, NULL, '965'),
	(62, 21, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.65572+03', '2fff4b7c-4edc-4e7a-b47f-83107979b555', NULL, '{"mode": "Working", "name": "Установка литья керамической ленты"}', NULL, NULL, NULL, NULL, NULL, '965'),
	(63, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.656026+03', '2fff4b7c-4edc-4e7a-b47f-83107979b555', NULL, '{"id": 21}', NULL, NULL, 'CreateEquipment', '214eec0f-58eb-5737-8de4-d8b9155b873f', '\x4dcd5d0f542a510b2065448d7afbd9b7db73c8fad8635f1186bd60ea8fae4c96', '965'),
	(64, 22, NULL, NULL, NULL, NULL, 'SourceAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.676297+03', '02c3726c-58d0-4b21-86ea-d33853e509f7', NULL, '{"kind": "OfficialDocument", "title": "Ведомость размещения оборудования", "source_id": 22}', NULL, NULL, NULL, NULL, NULL, '969'),
	(65, 22, NULL, NULL, NULL, NULL, 'Created', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.676714+03', '02c3726c-58d0-4b21-86ea-d33853e509f7', NULL, '{"mode": "Working", "name": "Торцешлифовальный полуавтомат МШ273"}', NULL, NULL, NULL, NULL, NULL, '969'),
	(66, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-12 16:48:14.677013+03', '02c3726c-58d0-4b21-86ea-d33853e509f7', NULL, '{"id": 22}', NULL, NULL, 'CreateEquipment', '14f2017d-02cf-5e57-822a-9c1d03f0cdba', '\x9f6d256c7d70b05f9e9cd00701ec2b01eb4a2f62a1b1fdb80b068f920064b12b', '969'),
	(67, NULL, 1, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 08:11:15.37384+03', '56bf5983-1bc3-4355-a96f-e6c3cce8a375', NULL, '{"status": "New", "site_id": 1, "subject": "Повышенная вибрация шпинделя при разгоне", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Торцешлифовальный полуавтомат МШ273", "inventory_number": "MK-0214", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '993'),
	(68, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 08:11:15.385316+03', '56bf5983-1bc3-4355-a96f-e6c3cce8a375', NULL, '{"id": 1}', NULL, NULL, 'RepairRequest.Create', '9cf6b1e2-abdd-4a7b-954f-3d3cf5058491', '\xac4d5cf85eca8499c475898f6ddcc957cd06afd62b4142c36af8ae637d834836', '993'),
	(69, NULL, 1, NULL, NULL, 67, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 08:11:15.37384+03', '56bf5983-1bc3-4355-a96f-e6c3cce8a375', NULL, '{"version": 1, "event_at": "2026-12-13T05:11:15.37384Z", "event_key": "v1:repair:event:67", "recipient_ids": [2], "source_event_id": 67, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '993'),
	(70, NULL, 1, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-13 08:16:15.773108+03', '1ede9400-7993-4dea-b299-821d70d93e5b', NULL, '{"revision": 1, "deadline_at": "2026-12-20T09:15:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1004'),
	(71, NULL, 1, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-13 08:16:15.750003+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1004'),
	(72, NULL, 1, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:16:15.750003+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T06:15:00Z"}', NULL, NULL, NULL, NULL, NULL, '1004'),
	(73, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:16:15.774341+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', NULL, '{"id": 1, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '4441407b-1103-4cad-b93a-763e5ecc3dfa', '\x76435dc37bc3a058695c4fa350341e9545829ff73cecc0e5352ad94dafec088a', '1004'),
	(74, NULL, 1, NULL, NULL, 71, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:16:15.750003+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', NULL, '{"version": 1, "event_at": "2026-12-13T05:16:15.750003Z", "event_key": "v1:repair:event:71", "recipient_ids": [4], "source_event_id": 71, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1004');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(75, NULL, 1, NULL, NULL, 72, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:16:15.750003+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', NULL, '{"version": 1, "event_at": "2026-12-13T05:16:15.750003Z", "event_key": "v1:repair:event:72", "recipient_ids": [4], "source_event_id": 72, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1004'),
	(76, NULL, 1, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:18:15.910628+03', '64563735-f242-4e11-8237-7b765862d161', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1013'),
	(77, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 08:18:15.920377+03', '64563735-f242-4e11-8237-7b765862d161', NULL, '{"id": 1, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'aeaaca07-f704-4f81-ae8a-8c22cd150d0e', '\xec5c0f133a2a5647f8a9cdbc85f7b78c9fbc446b33975354822e994954112fcd', '1013'),
	(78, NULL, 1, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:26:16.098483+03', '9d424746-d19d-4b96-aa00-5f61b0e886ba', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1023'),
	(79, NULL, 1, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-13 08:26:16.098483+03', 'f5946888-b73e-4ff1-9f4c-04a605ea9043', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1023'),
	(82, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:26:16.098483+03', '9d424746-d19d-4b96-aa00-5f61b0e886ba', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1023'),
	(83, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 08:26:16.113089+03', '9d424746-d19d-4b96-aa00-5f61b0e886ba', NULL, '{"id": 1, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '71786b80-12ca-4b65-9db8-8513df85ea25', '\x6930a2a5147e0c9d047e870710bd45c8478e7471bd5cca99a91f6b522f668e08', '1023'),
	(84, NULL, 1, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:37:16.231856+03', 'c4f4c931-4415-40c2-89c6-b63c0dd19d31', NULL, '{"reason": "ExternalWork", "explanation": "Датчик вибрации передан в измерительную лабораторию. Ожидается заключение."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1032'),
	(85, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:37:16.231856+03', 'c4f4c931-4415-40c2-89c6-b63c0dd19d31', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1032'),
	(86, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 08:37:16.251133+03', 'c4f4c931-4415-40c2-89c6-b63c0dd19d31', NULL, '{"id": 1, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', '1445f173-0fb4-4b92-87ee-bf120254ed14', '\x63f8ca208fcb10d84c33efddaf80c4668e551590cf38c8a8a2edaa714f20b404', '1032'),
	(87, NULL, 1, NULL, 1, 84, 'WaitingFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:54:16.427768+03', 'fbb5fc98-6f5a-420d-aa13-b1e66246703d', NULL, '{"explanation": "Лаборатория вернула датчик с отметкой о выполненной проверке."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1043'),
	(88, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 08:54:16.427768+03', 'fbb5fc98-6f5a-420d-aa13-b1e66246703d', '{"status": "Waiting"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1043'),
	(89, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 08:54:16.435416+03', 'fbb5fc98-6f5a-420d-aa13-b1e66246703d', NULL, '{"id": 1, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Resume', '585e8888-e7b2-40a8-a9d9-9613ad0dba91', '\x3fdd4f61ab5fc1e660fb8414a41761d2247b479e69cf038565b76939edb0100c', '1043'),
	(90, NULL, 1, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:05:16.546637+03', 'c0e0aad6-d31b-4f2f-bfa3-663cffbed24e', NULL, '{"reason": "Parts", "explanation": "Оформлена заявка на выдачу сменной муфты привода шпинделя."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1052'),
	(91, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:05:16.546637+03', 'c0e0aad6-d31b-4f2f-bfa3-663cffbed24e', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1052'),
	(92, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 09:05:16.55404+03', 'c0e0aad6-d31b-4f2f-bfa3-663cffbed24e', NULL, '{"id": 1, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', '0b29673e-b711-4c01-a341-a394aa3fdb0e', '\xf613560f6829f6d4f5399a2cd7d3d16d959c868deac2c444810f4cd729be6b46', '1052'),
	(93, NULL, 1, NULL, 1, 90, 'WaitingFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:22:16.830017+03', '0454783a-4e65-40a9-ba72-799a09c65d82', NULL, '{"explanation": "Сменная муфта получена. Согласовано окно повторной диагностики шпиндельного привода."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1063'),
	(94, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:22:16.830017+03', '0454783a-4e65-40a9-ba72-799a09c65d82', '{"status": "Waiting"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1063'),
	(95, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 09:22:16.836885+03', '0454783a-4e65-40a9-ba72-799a09c65d82', NULL, '{"id": 1, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Resume', 'fcc4541e-b9ab-42b1-8c28-c882077202e9', '\x2252eb53e41159082b891597c1ed7f49c92f2d745318acdf3c519fa386f86c72', '1063'),
	(96, NULL, 1, NULL, 1, NULL, 'ResultSubmitted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:36:16.981231+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', NULL, '{"cause": "На первом прогоне источник вибрации с уверенностью не локализован.", "outcome": "NotConfirmed", "participants": [{"id": 4, "name": "Белов Сергей Игоревич"}], "category_notes": null, "work_performed": "Проверены крепления узла и показания датчика на холостом ходу. Под нагрузкой станок пока не проверялся.", "recommendations": "После осмотра муфты повторить измерение под нагрузкой.", "fault_category_id": 1, "observed_condition": "Limited", "fault_category_code": "MECH", "fault_category_name": "Механика"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1073'),
	(97, NULL, 1, NULL, 1, NULL, 'EpisodeFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:36:16.981231+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', NULL, '{"outcome": "Submitted"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1073'),
	(98, NULL, 1, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-13 09:36:17.006318+03', 'c2ea7697-127e-4f7d-aa6d-e6f8848b0819', NULL, '{"revision": 1, "deadline_at": "2026-12-20T09:15:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1073'),
	(99, NULL, 1, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:36:16.981231+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1073'),
	(100, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 09:36:17.007095+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', NULL, '{"id": 1, "episode": 1, "event_id": 96, "result_event_id": 96}', NULL, NULL, 'RepairResult.Submit', '8e21aca6-c5bd-464b-9e57-2d35afc3188d', '\xce61e4be31c8fb6ef13366f44429a0e41ca32943c020ed90f3dc917849d36fd3', '1073'),
	(101, NULL, 1, NULL, NULL, 96, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 09:36:16.981231+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', NULL, '{"version": 1, "event_at": "2026-12-13T06:36:16.981231Z", "event_key": "v1:repair:event:96", "recipient_ids": [3], "source_event_id": 96, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1073');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(102, NULL, 1, NULL, 1, 96, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 09:44:17.215219+03', '0042694f-2d41-48e8-8f62-be48ded6e274', NULL, '{"notes": "Холостого прогона недостаточно. Повторите оценку на пробном образце и запишите наблюдения при разгоне.", "decision": "Returned"}', NULL, NULL, NULL, NULL, NULL, '1087'),
	(103, NULL, 1, NULL, 1, 102, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 09:44:17.215219+03', '0042694f-2d41-48e8-8f62-be48ded6e274', '{"status": "Completed"}', '{"status": "New"}', NULL, 'Холостого прогона недостаточно. Повторите оценку на пробном образце и запишите наблюдения при разгоне.', NULL, NULL, NULL, '1087'),
	(104, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 09:44:17.226374+03', '0042694f-2d41-48e8-8f62-be48ded6e274', NULL, '{"id": 1, "episode": 1, "event_id": 102, "result_event_id": 96}', NULL, NULL, 'RepairResult.Return', '14040121-b085-4bbc-99ca-c4bc903b5ccd', '\x877ae74697051d4b151d6c300ea055e22f69d3f1bfdc0504a4ccaeac7886b5c9', '1087'),
	(105, NULL, 1, NULL, NULL, 102, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 09:44:17.215219+03', '0042694f-2d41-48e8-8f62-be48ded6e274', NULL, '{"version": 1, "event_at": "2026-12-13T06:44:17.215219Z", "event_key": "v1:repair:event:102", "recipient_ids": [2], "source_event_id": 102, "notification_kind": "RepairReturned"}', NULL, NULL, NULL, NULL, NULL, '1087'),
	(106, NULL, 1, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-13 09:49:17.407287+03', '4dc9fbef-9b20-462a-b32a-81c778a4cd0a', NULL, '{"revision": 2, "deadline_at": "2026-12-20T09:15:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1100'),
	(107, NULL, 1, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-13 09:49:17.403187+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1100'),
	(108, NULL, 1, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 09:49:17.403187+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', '{"revision": 1, "deadline_at": null}', '{"revision": 2, "deadline_at": "2026-12-20T06:15:00Z"}', NULL, NULL, NULL, NULL, NULL, '1100'),
	(109, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 09:49:17.408687+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', NULL, '{"id": 1, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'bbd8bfd8-c4d8-4bad-bb15-77c51350edd8', '\x8294a15467fdaf8bd2a9c9fb98d31ca95d98cfebd03a7bba11ffb22ff20374e2', '1100'),
	(110, NULL, 1, NULL, NULL, 107, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 09:49:17.403187+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', NULL, '{"version": 1, "event_at": "2026-12-13T06:49:17.403187Z", "event_key": "v1:repair:event:107", "recipient_ids": [4], "source_event_id": 107, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1100'),
	(111, NULL, 1, NULL, NULL, 108, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 09:49:17.403187+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', NULL, '{"version": 1, "event_at": "2026-12-13T06:49:17.403187Z", "event_key": "v1:repair:event:108", "recipient_ids": [4], "source_event_id": 108, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1100'),
	(112, NULL, 1, NULL, 2, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:57:17.696726+03', '06482b1b-2963-40ac-b58a-b632822f0203', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1111'),
	(113, NULL, 1, NULL, 2, NULL, 'Participant', NULL, NULL, 4, '2026-12-13 09:57:17.696726+03', '6242dba7-370c-4315-bebf-97fc49ebb190', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1111'),
	(116, NULL, 1, NULL, 2, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 09:57:17.696726+03', '06482b1b-2963-40ac-b58a-b632822f0203', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1111'),
	(117, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 09:57:17.70459+03', '06482b1b-2963-40ac-b58a-b632822f0203', NULL, '{"id": 1, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '067dee2f-e150-4f3d-a81e-b3f93c2e6c13', '\x6f6704eb2bd3dc47c7cda7132f156393eae7a43616addecd050fe832d8728207', '1111'),
	(118, NULL, 1, NULL, 2, NULL, 'ResultSubmitted', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 10:11:17.812277+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', NULL, '{"cause": "Разрушение эластичной вставки муфты вызвало неравномерную передачу нагрузки на шпиндель.", "outcome": "Resolved", "participants": [{"id": 4, "name": "Белов Сергей Игоревич"}], "category_notes": null, "work_performed": "Заменили вставку муфты, проверили соосность и обработали контрольную деталь. Повторяющихся рисок нет.", "recommendations": "Включить осмотр муфты в ближайшее плановое обслуживание станка.", "fault_category_id": 1, "observed_condition": "Operational", "fault_category_code": "MECH", "fault_category_name": "Механика"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1121'),
	(119, NULL, 1, NULL, 2, NULL, 'EpisodeFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 10:11:17.812277+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', NULL, '{"outcome": "Submitted"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1121'),
	(120, NULL, 1, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-13 10:11:17.820365+03', 'f3388a83-9894-4d87-99b9-037ccfcad5c8', NULL, '{"revision": 2, "deadline_at": "2026-12-20T09:15:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1121'),
	(121, NULL, 1, NULL, 2, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-13 10:11:17.812277+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1121'),
	(122, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 10:11:17.821134+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', NULL, '{"id": 1, "episode": 2, "event_id": 118, "result_event_id": 118}', NULL, NULL, 'RepairResult.Submit', '9ff267ef-aa7e-4cc2-a982-80b7f14d2803', '\x9ccea6c91c32aa28124b6aee3617580927202e58c836af76e4b6c5baa82f8194', '1121'),
	(123, NULL, 1, NULL, NULL, 118, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-13 10:11:17.812277+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', NULL, '{"version": 1, "event_at": "2026-12-13T07:11:17.812277Z", "event_key": "v1:repair:event:118", "recipient_ids": [3], "source_event_id": 118, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1121'),
	(124, NULL, 1, NULL, 2, 118, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 10:19:17.991095+03', 'ecdf40be-64e3-4cc6-a21b-860fec35d88a', NULL, '{"notes": "Вибрация при разгоне устранена. Торцы контрольной детали без рисок.", "decision": "Accepted"}', NULL, NULL, NULL, NULL, NULL, '1135'),
	(125, NULL, 1, NULL, 2, 124, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 10:19:17.991095+03', 'ecdf40be-64e3-4cc6-a21b-860fec35d88a', '{"status": "Completed"}', '{"status": "Closed"}', NULL, 'Вибрация при разгоне устранена. Торцы контрольной детали без рисок.', NULL, NULL, NULL, '1135'),
	(126, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 10:19:17.996715+03', 'ecdf40be-64e3-4cc6-a21b-860fec35d88a', NULL, '{"id": 1, "episode": 2, "event_id": 124, "result_event_id": 118}', NULL, NULL, 'RepairResult.Accept', '7df30921-f251-4828-ac60-2e3258dc32eb', '\x0f37c8a9060a474f3a4cf9202bf891c4e2a9663542e414820611ea34414c6fe7', '1135'),
	(127, NULL, 2, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 11:45:18.18233+03', 'cc70dc8a-4681-4334-9129-5d68d780a8d5', NULL, '{"status": "New", "site_id": 1, "subject": "Неустойчивые показания контрольной термопары", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Конвейерная электропечь БЛОК-5М", "inventory_number": "MK-0352", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1148'),
	(128, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 11:45:18.19107+03', 'cc70dc8a-4681-4334-9129-5d68d780a8d5', NULL, '{"id": 2}', NULL, NULL, 'RepairRequest.Create', '0d30ddbd-ef79-4483-87d2-2ec26cb5cd5d', '\x7a35a56ed44fbd872747872bc242a1a91969fc23d54d70399b7f4130e6c6326e', '1148');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(129, NULL, 2, NULL, NULL, 127, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 11:45:18.18233+03', 'cc70dc8a-4681-4334-9129-5d68d780a8d5', NULL, '{"version": 1, "event_at": "2026-12-13T08:45:18.18233Z", "event_key": "v1:repair:event:127", "recipient_ids": [2], "source_event_id": 127, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1148'),
	(130, NULL, 2, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-13 11:50:18.35961+03', 'c9b5d053-3f73-4a13-9310-aaf8dbc4cc81', NULL, '{"revision": 1, "deadline_at": "2026-12-20T13:45:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1159'),
	(131, NULL, 2, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-13 11:50:18.355348+03', '95f150c9-2b8f-4431-873c-90e987a9b396', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '1159'),
	(132, NULL, 2, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:50:18.355348+03', '95f150c9-2b8f-4431-873c-90e987a9b396', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T10:45:00Z"}', NULL, NULL, NULL, NULL, NULL, '1159'),
	(133, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:50:18.360984+03', '95f150c9-2b8f-4431-873c-90e987a9b396', NULL, '{"id": 2, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'f9ac1ac9-4576-408d-b10a-f6a77aecf4e0', '\x40b38cb9e2edd1eb350da39c25c15c22042864544b8081c472fff065c3f6a0a3', '1159'),
	(134, NULL, 2, NULL, NULL, 131, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:50:18.355348+03', '95f150c9-2b8f-4431-873c-90e987a9b396', NULL, '{"version": 1, "event_at": "2026-12-13T08:50:18.355348Z", "event_key": "v1:repair:event:131", "recipient_ids": [6], "source_event_id": 131, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1159'),
	(135, NULL, 2, NULL, NULL, 132, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:50:18.355348+03', '95f150c9-2b8f-4431-873c-90e987a9b396', NULL, '{"version": 1, "event_at": "2026-12-13T08:50:18.355348Z", "event_key": "v1:repair:event:132", "recipient_ids": [6], "source_event_id": 132, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1159'),
	(136, NULL, 2, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:52:18.470335+03', 'dd8f5dfc-c159-4672-ae32-ef0e47358f5b', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "CTRL", "name": "КИП и автоматика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 3}', NULL, NULL, NULL, NULL, NULL, '1168'),
	(137, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 11:52:18.474053+03', 'dd8f5dfc-c159-4672-ae32-ef0e47358f5b', NULL, '{"id": 2, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'af9768d2-dc80-40b7-8f2d-24a8a06be345', '\x5707f3b8a44cbcb66b59ebcf178241d8db744f6cab50c69a36ce131f67cabde6', '1168'),
	(138, NULL, 2, NULL, 1, NULL, 'EpisodeStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:00:18.635766+03', 'c8551abb-192a-4087-8732-8ad76fceec05', NULL, '{"name": "Власов Алексей Петрович", "assignee_id": 6}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1178'),
	(139, NULL, 2, NULL, 1, NULL, 'Participant', NULL, NULL, 6, '2026-12-13 12:00:18.635766+03', '068066c6-46b2-424f-a0c0-b463bffd39d0', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1178'),
	(142, NULL, 2, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:00:18.635766+03', 'c8551abb-192a-4087-8732-8ad76fceec05', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1178'),
	(143, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-13 12:00:18.643402+03', 'c8551abb-192a-4087-8732-8ad76fceec05', NULL, '{"id": 2, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '64928fcc-5748-4631-a861-4f116688d97d', '\xcbb765bc754aaf1d65ed14024088c584c7f7b7eac92a47baa0d2e1bcc4ee24e4', '1178'),
	(144, NULL, 2, NULL, 1, NULL, 'WaitingStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:11:18.746404+03', 'fe15a1e7-1766-40ac-bdb3-fb50f8bedb92', NULL, '{"reason": "Approval", "explanation": "Для повторной проверки требуется согласовать время остановки конвейера с мастером смены."}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1187'),
	(145, NULL, 2, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:11:18.746404+03', 'fe15a1e7-1766-40ac-bdb3-fb50f8bedb92', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1187'),
	(146, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-13 12:11:18.753338+03', 'fe15a1e7-1766-40ac-bdb3-fb50f8bedb92', NULL, '{"id": 2, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', '10431d90-132d-4808-89c0-8546cffe3428', '\x4f3c067550c82797fe986f6ee9f33c316e8a442b382b73692acdc2d693a78232', '1187'),
	(147, NULL, 2, NULL, 1, 144, 'WaitingFinished', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:28:18.927762+03', 'e6cc02a2-c968-45f9-8c66-4a89a23f776b', NULL, '{"explanation": "Мастер смены согласовал время проверки печи."}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1198'),
	(148, NULL, 2, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:28:18.927762+03', 'e6cc02a2-c968-45f9-8c66-4a89a23f776b', '{"status": "Waiting"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1198'),
	(149, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-13 12:28:18.935231+03', 'e6cc02a2-c968-45f9-8c66-4a89a23f776b', NULL, '{"id": 2, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Resume', 'ef70abfd-d2a7-4004-8b6f-4ac4f08b6ba0', '\x5cb5a20c685521c4e7b43cbd2ca7b24f49c5185ff20353feef64dcd732ae2be2', '1198'),
	(172, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-13 14:47:19.889833+03', '15d1276e-8321-44ec-9869-6bae58493c9b', NULL, '{"id": 3, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', 'ccc3f8f8-57aa-4869-be47-59e76bc2ac8f', '\xc59ce867f982ec8c190ee77020820cefd374f55d42d58413f83fbb59b02cf93b', '1254'),
	(150, NULL, 2, NULL, 1, NULL, 'ResultSubmitted', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:42:19.059943+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', NULL, '{"cause": "Обнаружен неустойчивый контакт в разъёме измерительного канала термопары.", "outcome": "Resolved", "participants": [{"id": 6, "name": "Власов Алексей Петрович"}], "category_notes": null, "work_performed": "Контакт в разъёме восстановлен. Показания канала устойчивы и согласуются с записью регистратора.", "recommendations": "При приёмке сравнить графики обоих каналов за один период выдержки.", "fault_category_id": 3, "observed_condition": "Operational", "fault_category_code": "CTRL", "fault_category_name": "КИП и автоматика"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1208'),
	(151, NULL, 2, NULL, 1, NULL, 'EpisodeFinished', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:42:19.059943+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', NULL, '{"outcome": "Submitted"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1208'),
	(152, NULL, 2, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-13 12:42:19.069954+03', 'ec6750ec-9b73-48a9-90a6-0ae54fd95ae3', NULL, '{"revision": 1, "deadline_at": "2026-12-20T13:45:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1208'),
	(153, NULL, 2, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-13 12:42:19.059943+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1208'),
	(154, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-13 12:42:19.070914+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', NULL, '{"id": 2, "episode": 1, "event_id": 150, "result_event_id": 150}', NULL, NULL, 'RepairResult.Submit', 'a4375406-956f-4070-8ad2-3a8b986c73c7', '\xa9225e874c04bf5a57656504a89995dbf6250260a8556e6fe94a535327310602', '1208');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(155, NULL, 2, NULL, NULL, 150, 'NotificationRequested', 6, 'Власов Алексей Петрович', NULL, '2026-12-13 12:42:19.059943+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', NULL, '{"version": 1, "event_at": "2026-12-13T09:42:19.059943Z", "event_key": "v1:repair:event:150", "recipient_ids": [3], "source_event_id": 150, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1208'),
	(156, NULL, 3, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 14:32:19.319992+03', 'b5e96d76-8596-4108-90fe-938f16264fa2', NULL, '{"status": "New", "site_id": 1, "subject": "Насос охлаждения отключается после запуска", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Торцешлифовальный полуавтомат МШ273", "inventory_number": "MK-0214", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1224'),
	(157, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 14:32:19.322947+03', 'b5e96d76-8596-4108-90fe-938f16264fa2', NULL, '{"id": 3}', NULL, NULL, 'RepairRequest.Create', '95a14f2c-fab5-41bf-8015-1a03dcfae89f', '\x124a3332bc6f63a3e66cd33568767cb6e493acfa0aa3ba2bee7b5b65e7b3deda', '1224'),
	(158, NULL, 3, NULL, NULL, 156, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-13 14:32:19.319992+03', 'b5e96d76-8596-4108-90fe-938f16264fa2', NULL, '{"version": 1, "event_at": "2026-12-13T11:32:19.319992Z", "event_key": "v1:repair:event:156", "recipient_ids": [2], "source_event_id": 156, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1224'),
	(159, NULL, 3, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-13 14:37:19.483063+03', '733c1cb9-c1ae-4330-bbd7-4c254f17462a', NULL, '{"revision": 1, "deadline_at": "2026-12-21T16:30:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1235'),
	(160, NULL, 3, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 5, '2026-12-13 14:37:19.47886+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', '{"name": null, "assignee_id": null}', '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', NULL, NULL, NULL, NULL, NULL, '1235'),
	(161, NULL, 3, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:37:19.47886+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T13:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '1235'),
	(162, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:37:19.48421+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', NULL, '{"id": 3, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '5a63f70d-1359-4e73-b014-919c581c5b92', '\xd31ae6e3fbdfea25e6fa5f3a4245e3734ef14cf39c7e7586e8d0831450473ecb', '1235'),
	(163, NULL, 3, NULL, NULL, 160, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:37:19.47886+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', NULL, '{"version": 1, "event_at": "2026-12-13T11:37:19.47886Z", "event_key": "v1:repair:event:160", "recipient_ids": [5], "source_event_id": 160, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1235'),
	(164, NULL, 3, NULL, NULL, 161, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:37:19.47886+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', NULL, '{"version": 1, "event_at": "2026-12-13T11:37:19.47886Z", "event_key": "v1:repair:event:161", "recipient_ids": [5], "source_event_id": 161, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1235'),
	(165, NULL, 3, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:39:19.592148+03', '5a997830-9c69-482e-87e1-f2050de840b0', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "ELEC", "name": "Электрика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 2}', NULL, NULL, NULL, NULL, NULL, '1244'),
	(166, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-13 14:39:19.595816+03', '5a997830-9c69-482e-87e1-f2050de840b0', NULL, '{"id": 3, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '800b120d-ec4a-486f-b6d3-345558da6cad', '\xdbff8bbce796b8ab079d477f5754e3fda9e44ee4bdebd2e299ec14d1be20d923', '1244'),
	(167, NULL, 3, NULL, 1, NULL, 'EpisodeStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-13 14:47:19.882136+03', '15d1276e-8321-44ec-9869-6bae58493c9b', NULL, '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1254'),
	(168, NULL, 3, NULL, 1, NULL, 'Participant', NULL, NULL, 5, '2026-12-13 14:47:19.882136+03', '682456ce-78d5-4410-bde4-0c545f432406', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1254'),
	(171, NULL, 3, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-13 14:47:19.882136+03', '15d1276e-8321-44ec-9869-6bae58493c9b', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1254'),
	(263, NULL, 9, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-15 10:19:24.018508+03', '8125f3ff-c580-4898-88b1-361fab29a0e5', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1524'),
	(173, NULL, 3, NULL, 1, NULL, 'WaitingStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-13 14:58:19.99273+03', 'bf6aa2f2-6a27-444b-9708-6959e424fde1', NULL, '{"reason": "Parts", "explanation": "На контактах обнаружены следы перегрева. Ожидается выдача контактора со склада."}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1263'),
	(174, NULL, 3, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-13 14:58:19.99273+03', 'bf6aa2f2-6a27-444b-9708-6959e424fde1', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1263'),
	(175, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-13 14:58:19.999747+03', 'bf6aa2f2-6a27-444b-9708-6959e424fde1', NULL, '{"id": 3, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', 'a741e1a7-4641-4078-a327-32866f5aa487', '\x021428bec8d1074506180fa09a89995207fc5fc4c6780c264474fc186a97f3fd', '1263'),
	(176, NULL, 4, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 08:20:20.228056+03', '4fb5472a-3de7-4193-8d77-9cbd147f3e42', NULL, '{"status": "New", "site_id": 1, "subject": "Стук опорного ролика при вращении барабана", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Шаровая мельница МШКМП 120", "inventory_number": "MK-0108", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1277'),
	(177, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 08:20:20.230732+03', '4fb5472a-3de7-4193-8d77-9cbd147f3e42', NULL, '{"id": 4}', NULL, NULL, 'RepairRequest.Create', 'e41db603-70f4-4020-bb14-5d0a3a0d42ba', '\x792e09f2cd54e9d013513f6ad881124da5f4aa20ec22a04f791965a52679afb6', '1277'),
	(178, NULL, 4, NULL, NULL, 176, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 08:20:20.228056+03', '4fb5472a-3de7-4193-8d77-9cbd147f3e42', NULL, '{"version": 1, "event_at": "2026-12-14T05:20:20.228056Z", "event_key": "v1:repair:event:176", "recipient_ids": [2], "source_event_id": 176, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1277'),
	(179, NULL, 4, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-14 08:25:20.38782+03', 'dfedbef2-8195-40a5-a6ce-18a9276bd3e0', NULL, '{"revision": 1, "deadline_at": "2026-12-21T15:00:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1288'),
	(180, NULL, 4, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-14 08:25:20.383688+03', '1171da97-c977-4eef-aa7f-c9da180a366b', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1288'),
	(181, NULL, 4, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:25:20.383688+03', '1171da97-c977-4eef-aa7f-c9da180a366b', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T12:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '1288');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(182, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:25:20.38899+03', '1171da97-c977-4eef-aa7f-c9da180a366b', NULL, '{"id": 4, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'd09b663a-6762-4ad0-925e-1f7442b1b690', '\x0907113fd37c2b72b055ba4dbad5a3413e8f8fc6cc727e51c023d92db3fab959', '1288'),
	(183, NULL, 4, NULL, NULL, 180, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:25:20.383688+03', '1171da97-c977-4eef-aa7f-c9da180a366b', NULL, '{"version": 1, "event_at": "2026-12-14T05:25:20.383688Z", "event_key": "v1:repair:event:180", "recipient_ids": [4], "source_event_id": 180, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1288'),
	(184, NULL, 4, NULL, NULL, 181, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:25:20.383688+03', '1171da97-c977-4eef-aa7f-c9da180a366b', NULL, '{"version": 1, "event_at": "2026-12-14T05:25:20.383688Z", "event_key": "v1:repair:event:181", "recipient_ids": [4], "source_event_id": 181, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1288'),
	(185, NULL, 4, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:27:20.50158+03', 'dcc40aae-3c7c-4d9c-a774-51697b1f0e4f', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1297'),
	(186, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 08:27:20.50529+03', 'dcc40aae-3c7c-4d9c-a774-51697b1f0e4f', NULL, '{"id": 4, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '3402839b-fd51-4c33-b4dc-ed29699479dc', '\x64b2c0136d5c192c05368de4c97bb6d35949e4fdfd5ba19b571058420719e573', '1297'),
	(187, NULL, 4, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 08:35:20.676053+03', '4083ea65-4e1f-47d1-81c7-7b7d0e86d881', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1307'),
	(188, NULL, 4, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-14 08:35:20.676053+03', '74ad80a0-9729-48e6-a5b1-27c2b91a1fe0', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1307'),
	(191, NULL, 4, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 08:35:20.676053+03', '4083ea65-4e1f-47d1-81c7-7b7d0e86d881', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1307'),
	(192, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 08:35:20.683676+03', '4083ea65-4e1f-47d1-81c7-7b7d0e86d881', NULL, '{"id": 4, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '04c0037f-1196-484e-8e7a-9af9046fdfdf', '\x4a0659813a9c2154e3df780f4d254966e25b90ba756d63b8263ecc040276d2c0', '1307'),
	(193, NULL, 4, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 08:46:20.793886+03', '13b17890-fc8b-44c5-a10c-b25f2e40b88c', NULL, '{"reason": "EquipmentAccess", "explanation": "Мельница ещё не передана в ремонт. Ожидается освобождение оборудования после выгрузки материала."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1316'),
	(194, NULL, 4, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 08:46:20.793886+03', '13b17890-fc8b-44c5-a10c-b25f2e40b88c', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1316'),
	(195, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 08:46:20.800372+03', '13b17890-fc8b-44c5-a10c-b25f2e40b88c', NULL, '{"id": 4, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', '3a986545-d207-4023-92a0-97f325daf79e', '\x66d0278726f157dce3e1cde9e2a0b20ea0b1d4f0518d44591c77da768efe3357', '1316'),
	(362, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 08:45:28.245048+03', 'f537178d-0903-4e75-860f-b55e79994927', NULL, '{"id": 15}', NULL, NULL, 'RepairRequest.Create', '54d6a59c-025c-4a6e-9ea3-b73aae000a7c', '\xebda3d48e11f6947683eb98bb2f8bba5637ef27719400323f0c4c4494e83af15', '1787'),
	(196, NULL, 4, NULL, 1, 193, 'WaitingFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:03:20.954972+03', '0a11ea82-9009-4168-8e0e-3b738781b7b3', NULL, '{"explanation": "Мельница передана для диагностики опорного узла."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1327'),
	(197, NULL, 4, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:03:20.954972+03', '0a11ea82-9009-4168-8e0e-3b738781b7b3', '{"status": "Waiting"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1327'),
	(198, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:03:20.961676+03', '0a11ea82-9009-4168-8e0e-3b738781b7b3', NULL, '{"id": 4, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Resume', 'a604bbc4-2032-4392-b9e0-a758ee9be182', '\x7ffd428fedc9bd98860946d69927dc9a039e9cc10590823487bb9dad16b6ff68', '1327'),
	(199, NULL, 4, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:14:21.07047+03', 'af2f1f89-c490-43c8-bf03-768b6d326b26', NULL, '{"reason": "Other", "explanation": "Запрошены результаты предыдущего осмотра, чтобы сравнить ширину дорожки контакта ролика."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1336'),
	(200, NULL, 4, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:14:21.07047+03', 'af2f1f89-c490-43c8-bf03-768b6d326b26', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1336'),
	(201, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:14:21.076575+03', 'af2f1f89-c490-43c8-bf03-768b6d326b26', NULL, '{"id": 4, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', '626bcf50-5f2e-4e4a-a153-277b85e577fe', '\x45c642dac31b2198c311aac075a55ae268d8c6bdb825f0046d714e4812f5eaf5', '1336'),
	(202, NULL, 4, NULL, 1, 199, 'WaitingFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:31:21.228842+03', 'f1681572-3c94-4104-8b07-f5264b4ef197', NULL, '{"explanation": "Карта предыдущего осмотра получена. Проверка ролика и крепления продолжена."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1347'),
	(203, NULL, 4, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-14 09:31:21.228842+03', 'f1681572-3c94-4104-8b07-f5264b4ef197', '{"status": "Waiting"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1347'),
	(204, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:31:21.235437+03', 'f1681572-3c94-4104-8b07-f5264b4ef197', NULL, '{"id": 4, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Resume', 'cb850257-706a-49d3-8fb2-880f4e2bb63e', '\x3620771ae4101b89dfa27825ff34c71fd3187b582d1fea0b268d87d5a69c369c', '1347'),
	(205, NULL, 4, NULL, NULL, NULL, 'Comment', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:42:21.360897+03', '46ab6600-e1b1-4bb6-9f0b-9ab5e4e1ab64', NULL, '{"body": "При повторном наблюдении стук локализован у опоры барабана. Подозрение на неравномерный контакт ролика внесено в карту ТО."}', NULL, NULL, NULL, NULL, NULL, '1357'),
	(206, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:42:21.364405+03', '46ab6600-e1b1-4bb6-9f0b-9ab5e4e1ab64', NULL, '{"id": 4, "event_id": 205}', NULL, NULL, 'RepairComment.Add', '5699cc84-033b-4a88-8ef1-ad03020291ad', '\x1cf35d0aa86b51be825a392a7295bd9b5e2c1fa06f4ca7a54684558e790bc915', '1357'),
	(207, NULL, 4, NULL, NULL, 205, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-14 09:42:21.360897+03', '46ab6600-e1b1-4bb6-9f0b-9ab5e4e1ab64', NULL, '{"version": 1, "event_at": "2026-12-14T06:42:21.360897Z", "event_key": "v1:repair:event:205", "recipient_ids": [2, 3], "source_event_id": 205, "notification_kind": "RepairComment"}', NULL, NULL, NULL, NULL, NULL, '1357');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(208, NULL, 5, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 10:26:21.600455+03', '292850ba-33bc-42a3-aa8b-62ce700d00e5', NULL, '{"status": "New", "site_id": 1, "subject": "Задержка сигнала положения загрузочной заслонки", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Конвейерная электропечь БЛОК-5М", "inventory_number": "MK-0352", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1372'),
	(209, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 10:26:21.603432+03', '292850ba-33bc-42a3-aa8b-62ce700d00e5', NULL, '{"id": 5}', NULL, NULL, 'RepairRequest.Create', '463f5616-b924-4a65-afd5-4bca62e35081', '\x92554b5ea18e460ec07d91685ab1955ae045adc5153884ae2bcde2a5aeb4ffc9', '1372'),
	(210, NULL, 5, NULL, NULL, 208, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 10:26:21.600455+03', '292850ba-33bc-42a3-aa8b-62ce700d00e5', NULL, '{"version": 1, "event_at": "2026-12-14T07:26:21.600455Z", "event_key": "v1:repair:event:208", "recipient_ids": [2], "source_event_id": 208, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1372'),
	(211, NULL, 5, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-14 10:31:21.774341+03', '0a472e14-01db-4be6-a9ee-9835e529071c', NULL, '{"revision": 1, "deadline_at": "2026-12-14T14:21:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1383'),
	(212, NULL, 5, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-14 10:31:21.770233+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '1383'),
	(213, NULL, 5, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 10:31:21.770233+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-14T11:21:00Z"}', NULL, NULL, NULL, NULL, NULL, '1383'),
	(214, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 10:31:21.775529+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', NULL, '{"id": 5, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '8e873664-4ac6-467a-a7b4-9f515328472e', '\x381aae7e7cdded3d739944d45a1830c8531698d540d056ccf121fb5326610983', '1383'),
	(215, NULL, 5, NULL, NULL, 212, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 10:31:21.770233+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', NULL, '{"version": 1, "event_at": "2026-12-14T07:31:21.770233Z", "event_key": "v1:repair:event:212", "recipient_ids": [6], "source_event_id": 212, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1383'),
	(216, NULL, 5, NULL, NULL, 213, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 10:31:21.770233+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', NULL, '{"version": 1, "event_at": "2026-12-14T07:31:21.770233Z", "event_key": "v1:repair:event:213", "recipient_ids": [6], "source_event_id": 213, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1383'),
	(217, NULL, 6, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 13:35:21.972549+03', '556d48d8-9ccc-4c76-8ad9-2700a980376f', NULL, '{"status": "New", "site_id": 1, "subject": "Сигнал низкого уровня смазки при прогоне", "priority": "Low", "site_name": "Участок металлокерамики", "equipment_name": "Шаровая мельница МШКМП 120", "inventory_number": "MK-0108", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1395'),
	(218, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 13:35:21.975434+03', '556d48d8-9ccc-4c76-8ad9-2700a980376f', NULL, '{"id": 6}', NULL, NULL, 'RepairRequest.Create', '37382a04-4700-4a71-929b-a6d216cbbd38', '\x7431530d00c34ca1b3991839770cb17f2849df184524c9e2206f2564fc921c97', '1395'),
	(219, NULL, 6, NULL, NULL, 217, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 13:35:21.972549+03', '556d48d8-9ccc-4c76-8ad9-2700a980376f', NULL, '{"version": 1, "event_at": "2026-12-14T10:35:21.972549Z", "event_key": "v1:repair:event:217", "recipient_ids": [2], "source_event_id": 217, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1395'),
	(220, NULL, 6, NULL, NULL, NULL, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 13:41:22.086298+03', '419a4df1-7e84-4ada-8f80-703ff8614625', '{"status": "New"}', '{"status": "Cancelled"}', NULL, 'Мастер подтвердил, что сигнал относится к соседней мельнице. Для этой установки ремонт не требуется.', NULL, NULL, NULL, '1404'),
	(221, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 13:41:22.089054+03', '419a4df1-7e84-4ada-8f80-703ff8614625', NULL, '{"id": 6, "status": "Cancelled", "changed": true}', NULL, NULL, 'RepairWorkflow.Cancel', '55d7877c-7640-4dec-8c62-d18039a2cb39', '\x151f1f9702200dc05c8e6741a1c01d405c0f82bc3bdabe07c490a0fe785f3ea3', '1404'),
	(222, NULL, 7, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:12:22.256631+03', '0d0b577e-965e-4942-a540-0f32b3f8b72f', NULL, '{"status": "New", "site_id": 1, "subject": "Редкая потеря отметки исходного положения стола", "priority": "Low", "site_name": "Участок металлокерамики", "equipment_name": "Вертикальный шлифовальный станок MKY7840", "inventory_number": "MK-0227", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1415'),
	(223, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:12:22.259276+03', '0d0b577e-965e-4942-a540-0f32b3f8b72f', NULL, '{"id": 7}', NULL, NULL, 'RepairRequest.Create', '78623803-44b4-4646-8f76-fd9f1a8bd2d4', '\x72ddf880e7a95b51acfcf9853cdf6e7ed3736f92a1e7045507fe74f9bfbcbe27', '1415'),
	(224, NULL, 7, NULL, NULL, 222, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:12:22.256631+03', '0d0b577e-965e-4942-a540-0f32b3f8b72f', NULL, '{"version": 1, "event_at": "2026-12-14T12:12:22.256631Z", "event_key": "v1:repair:event:222", "recipient_ids": [2], "source_event_id": 222, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1415'),
	(225, NULL, 7, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-14 15:17:22.419827+03', '17672555-ef73-4902-9f05-7679a89466d0', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1426'),
	(226, NULL, 7, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-14 15:17:22.415885+03', '10efd772-389e-4a44-bf12-e05a740cfca0', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '1426'),
	(227, NULL, 7, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:17:22.415885+03', '10efd772-389e-4a44-bf12-e05a740cfca0', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T13:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '1426'),
	(228, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:17:22.421162+03', '10efd772-389e-4a44-bf12-e05a740cfca0', NULL, '{"id": 7, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '85884733-c666-46cf-8689-4683baaf2484', '\x869bf2c3662953b65cb94c9a7ef676131c5edb2554ee06c0d864accecbec0834', '1426'),
	(229, NULL, 7, NULL, NULL, 226, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:17:22.415885+03', '10efd772-389e-4a44-bf12-e05a740cfca0', NULL, '{"version": 1, "event_at": "2026-12-14T12:17:22.415885Z", "event_key": "v1:repair:event:226", "recipient_ids": [6], "source_event_id": 226, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1426'),
	(230, NULL, 7, NULL, NULL, 227, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:17:22.415885+03', '10efd772-389e-4a44-bf12-e05a740cfca0', NULL, '{"version": 1, "event_at": "2026-12-14T12:17:22.415885Z", "event_key": "v1:repair:event:227", "recipient_ids": [6], "source_event_id": 227, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1426'),
	(231, NULL, 7, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:19:22.533716+03', '283bd31e-411b-4499-8848-fa9e5112ea61', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "CTRL", "name": "КИП и автоматика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 3}', NULL, NULL, NULL, NULL, NULL, '1435'),
	(232, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-14 15:19:22.537517+03', '283bd31e-411b-4499-8848-fa9e5112ea61', NULL, '{"id": 7, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'b72c8220-f188-451c-a567-ceb3dfdf3d28', '\xd99840d76412d9a3b6c6a28e9b0278370bbac0e63581cb732fdfb677a8ea15f9', '1435');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(233, NULL, 7, NULL, 1, NULL, 'EpisodeStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-14 15:27:22.696402+03', 'b22bf34e-4162-4220-bb4b-4d05e7e303ed', NULL, '{"name": "Власов Алексей Петрович", "assignee_id": 6}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1445'),
	(234, NULL, 7, NULL, 1, NULL, 'Participant', NULL, NULL, 6, '2026-12-14 15:27:22.696402+03', '5ef59ad6-be61-4e05-b3f7-93704ffebd6b', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1445'),
	(237, NULL, 7, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-14 15:27:22.696402+03', 'b22bf34e-4162-4220-bb4b-4d05e7e303ed', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1445'),
	(238, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-14 15:27:22.703731+03', 'b22bf34e-4162-4220-bb4b-4d05e7e303ed', NULL, '{"id": 7, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', 'a4f892d8-fe46-4d36-b960-84b8a8e54a13', '\x1bffaf16097bebc4c26ce4a36acca721f9c7a6db3ef65aad063c3df005c23629', '1445'),
	(239, NULL, 7, NULL, 1, NULL, 'ResultSubmitted', 6, 'Власов Алексей Петрович', 6, '2026-12-14 15:41:22.935904+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', NULL, '{"cause": "На контрольных циклах отказ входного сигнала не воспроизвёлся.", "outcome": "NotConfirmed", "participants": [{"id": 6, "name": "Власов Алексей Петрович"}], "category_notes": null, "work_performed": "Проверен возврат стола в нескольких циклах. Датчик каждый раз фиксировал исходное положение.", "recommendations": "При повторении указать время события и номер программы обработки.", "fault_category_id": 3, "observed_condition": "Operational", "fault_category_code": "CTRL", "fault_category_name": "КИП и автоматика"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1455'),
	(240, NULL, 7, NULL, 1, NULL, 'EpisodeFinished', 6, 'Власов Алексей Петрович', 6, '2026-12-14 15:41:22.935904+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', NULL, '{"outcome": "Submitted"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1455'),
	(241, NULL, 7, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-14 15:41:22.944347+03', '2bd45400-e4d8-467f-afb7-f81c894f1791', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1455'),
	(242, NULL, 7, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-14 15:41:22.935904+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1455'),
	(243, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-14 15:41:22.945131+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', NULL, '{"id": 7, "episode": 1, "event_id": 239, "result_event_id": 239}', NULL, NULL, 'RepairResult.Submit', '8c266e8b-2c5c-4fde-b1e7-475cecb082c0', '\x563e4a66130d0374e2dba90d342f1197765e481df3894dc54fb6ff551831e93e', '1455'),
	(244, NULL, 7, NULL, NULL, 239, 'NotificationRequested', 6, 'Власов Алексей Петрович', NULL, '2026-12-14 15:41:22.935904+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', NULL, '{"version": 1, "event_at": "2026-12-14T12:41:22.935904Z", "event_key": "v1:repair:event:239", "recipient_ids": [3], "source_event_id": 239, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1455'),
	(245, NULL, 7, NULL, 1, 239, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:49:23.116271+03', '30decd61-ce28-476c-add2-9d45e0ebec2d', NULL, '{"notes": "При повторной проверке пропусков сигнала нет. Результат принят.", "decision": "Accepted"}', NULL, NULL, NULL, NULL, NULL, '1469'),
	(246, NULL, 7, NULL, 1, 245, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:49:23.116271+03', '30decd61-ce28-476c-add2-9d45e0ebec2d', '{"status": "Completed"}', '{"status": "Closed"}', NULL, 'При повторной проверке пропусков сигнала нет. Результат принят.', NULL, NULL, NULL, '1469'),
	(247, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-14 15:49:23.122403+03', '30decd61-ce28-476c-add2-9d45e0ebec2d', NULL, '{"id": 7, "episode": 1, "event_id": 245, "result_event_id": 239}', NULL, NULL, 'RepairResult.Accept', '936921f3-f6e7-4c81-a6a8-6c92fdf4706e', '\x3bc403286c5acb0b03a16f8de9d1b66e5ba0c58c3f48ccdbe6235c6ac2c3fac5', '1469'),
	(248, NULL, 8, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 08:06:23.400589+03', 'ab01aa97-d321-4b55-86c2-6d61cdb567ec', NULL, '{"status": "New", "site_id": 1, "subject": "Следы охлаждающей жидкости рядом с кожухом", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Вертикальный шлифовальный станок MKY7840", "inventory_number": "MK-0227", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1482'),
	(249, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 08:06:23.403359+03', 'ab01aa97-d321-4b55-86c2-6d61cdb567ec', NULL, '{"id": 8}', NULL, NULL, 'RepairRequest.Create', '493e4fd4-7dfb-4611-a235-36fba2b79550', '\xddd60c7df67c40daa4f0da9a828f9df1c526f30d5ceace69c69483075731a18e', '1482'),
	(250, NULL, 8, NULL, NULL, 248, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 08:06:23.400589+03', 'ab01aa97-d321-4b55-86c2-6d61cdb567ec', NULL, '{"version": 1, "event_at": "2026-12-15T05:06:23.400589Z", "event_key": "v1:repair:event:248", "recipient_ids": [2], "source_event_id": 248, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1482'),
	(251, NULL, 9, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 10:04:23.568613+03', '147024dd-14dd-48ac-8f0c-f9875a452917', NULL, '{"status": "New", "site_id": 1, "subject": "Неровный ход механизма правки", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Вертикальный шлифовальный станок MKY7840", "inventory_number": "MK-0227", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1494'),
	(252, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 10:04:23.571309+03', '147024dd-14dd-48ac-8f0c-f9875a452917', NULL, '{"id": 9}', NULL, NULL, 'RepairRequest.Create', 'adbdd19c-5798-4178-91c9-43a62ff65bba', '\x2883ea90b25f17003ddb52e65c072d9aa6c2d361a49fa8f970a68fe2188e1c53', '1494'),
	(253, NULL, 9, NULL, NULL, 251, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 10:04:23.568613+03', '147024dd-14dd-48ac-8f0c-f9875a452917', NULL, '{"version": 1, "event_at": "2026-12-15T07:04:23.568613Z", "event_key": "v1:repair:event:251", "recipient_ids": [2], "source_event_id": 251, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1494'),
	(254, NULL, 9, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-15 10:09:23.725412+03', '318aa999-059e-4842-8b43-b633af6bd9a3', NULL, '{"revision": 1, "deadline_at": "2026-12-23T09:15:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1505'),
	(255, NULL, 9, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-15 10:09:23.722107+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1505'),
	(256, NULL, 9, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:09:23.722107+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-23T06:15:00Z"}', NULL, NULL, NULL, NULL, NULL, '1505'),
	(257, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:09:23.726589+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', NULL, '{"id": 9, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'e8be8601-9e7b-4ddf-8886-64eb17a9ad8a', '\xd670052c383625843731c3522e9973dd4417ccd5fa4df57d991310e2b9acac49', '1505'),
	(258, NULL, 9, NULL, NULL, 255, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:09:23.722107+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', NULL, '{"version": 1, "event_at": "2026-12-15T07:09:23.722107Z", "event_key": "v1:repair:event:255", "recipient_ids": [4], "source_event_id": 255, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1505'),
	(259, NULL, 9, NULL, NULL, 256, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:09:23.722107+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', NULL, '{"version": 1, "event_at": "2026-12-15T07:09:23.722107Z", "event_key": "v1:repair:event:256", "recipient_ids": [4], "source_event_id": 256, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1505');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(260, NULL, 9, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:11:23.839188+03', '986e7908-f09a-46ae-96aa-ec57c03901cf', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1514'),
	(261, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 10:11:23.842704+03', '986e7908-f09a-46ae-96aa-ec57c03901cf', NULL, '{"id": 9, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '10ee5a05-054a-4a1a-8fe5-83796011d5fd', '\x1f7d0a5d8060c1f17e3aa8d1254b082bf9e567eacf6470606fa2c4fbe500fa89', '1514'),
	(262, NULL, 9, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-15 10:19:24.018508+03', 'dbd99086-b0d1-4da1-805d-aca599efc212', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1524'),
	(266, NULL, 9, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-15 10:19:24.018508+03', 'dbd99086-b0d1-4da1-805d-aca599efc212', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1524'),
	(267, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-15 10:19:24.025494+03', 'dbd99086-b0d1-4da1-805d-aca599efc212', NULL, '{"id": 9, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '12f92d8a-3976-4bf2-bd78-9978eaf3e403', '\xffc579d3cc110b5f6787a7668cee1633724ef5dcd681ff8e944a3b573597f75f', '1524'),
	(268, NULL, 9, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-15 10:30:24.129897+03', '47c05cfb-c8d5-4831-ae3a-1a686689b45c', NULL, '{"reason": "EquipmentAccess", "explanation": "Станок занят обработкой партии деталей. Время передачи в ремонт уточняется у мастера."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1533'),
	(269, NULL, 9, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-15 10:30:24.129897+03', '47c05cfb-c8d5-4831-ae3a-1a686689b45c', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1533'),
	(270, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-15 10:30:24.136991+03', '47c05cfb-c8d5-4831-ae3a-1a686689b45c', NULL, '{"id": 9, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', 'bdba9ce7-8752-445b-8adf-adb5a48d5006', '\x1aa813212f168a26c37d11425dc07d33f19b133826fd7ac0c446538f9bc34481', '1533'),
	(271, NULL, 10, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 14:47:24.348536+03', '9b5e67d3-2240-4d09-a605-71959c85cd75', NULL, '{"status": "New", "site_id": 1, "subject": "Задержка подтверждения исходного положения", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Пресс-автомат Grabener GK-180", "inventory_number": "MK-0153", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1547'),
	(272, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 14:47:24.35074+03', '9b5e67d3-2240-4d09-a605-71959c85cd75', NULL, '{"id": 10}', NULL, NULL, 'RepairRequest.Create', '3b240c60-268f-4ded-8c20-ee84f78ffc77', '\xae3d85865d3baa204f6bc1e66428879c06cc06e0e5329d1b79f8f144dcb93333', '1547'),
	(273, NULL, 10, NULL, NULL, 271, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-15 14:47:24.348536+03', '9b5e67d3-2240-4d09-a605-71959c85cd75', NULL, '{"version": 1, "event_at": "2026-12-15T11:47:24.348536Z", "event_key": "v1:repair:event:271", "recipient_ids": [2], "source_event_id": 271, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1547'),
	(274, NULL, 10, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-15 14:52:24.507313+03', 'd60adb3f-d0a5-47d8-ae34-27537f19a126', NULL, '{"revision": 1, "deadline_at": "2026-12-20T13:45:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1558'),
	(275, NULL, 10, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-15 14:52:24.504148+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '1558'),
	(276, NULL, 10, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:52:24.504148+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T10:45:00Z"}', NULL, NULL, NULL, NULL, NULL, '1558'),
	(277, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:52:24.508477+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', NULL, '{"id": 10, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '7adf4364-7c6b-4b3c-849b-a7801c32fde3', '\xc4bd7b72b01836a813ebf841353e1b8d1d317ec67dd7aa518595b4c1653effa8', '1558'),
	(278, NULL, 10, NULL, NULL, 275, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:52:24.504148+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', NULL, '{"version": 1, "event_at": "2026-12-15T11:52:24.504148Z", "event_key": "v1:repair:event:275", "recipient_ids": [6], "source_event_id": 275, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1558'),
	(279, NULL, 10, NULL, NULL, 276, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:52:24.504148+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', NULL, '{"version": 1, "event_at": "2026-12-15T11:52:24.504148Z", "event_key": "v1:repair:event:276", "recipient_ids": [6], "source_event_id": 276, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1558'),
	(280, NULL, 10, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:54:24.605301+03', '5fb4bd93-e2e9-4ca8-a85a-8da5df2918a9', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "CTRL", "name": "КИП и автоматика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 3}', NULL, NULL, NULL, NULL, NULL, '1567'),
	(281, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-15 14:54:24.608314+03', '5fb4bd93-e2e9-4ca8-a85a-8da5df2918a9', NULL, '{"id": 10, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '1097b9a2-595e-4f8c-8e9a-86640a74e5ee', '\x3b313e9f3bf7325e82973894b13bc5d863be8e8a5820068c91570cc2da37f147', '1567'),
	(282, NULL, 10, NULL, 1, NULL, 'EpisodeStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-15 15:02:24.765344+03', 'be698ddd-65be-4658-adf8-152614432a6b', NULL, '{"name": "Власов Алексей Петрович", "assignee_id": 6}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1577'),
	(283, NULL, 10, NULL, 1, NULL, 'Participant', NULL, NULL, 6, '2026-12-15 15:02:24.765344+03', 'ba468578-07de-4da4-9d1c-dd5d1a614592', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1577'),
	(286, NULL, 10, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-15 15:02:24.765344+03', 'be698ddd-65be-4658-adf8-152614432a6b', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1577'),
	(287, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-15 15:02:24.771896+03', 'be698ddd-65be-4658-adf8-152614432a6b', NULL, '{"id": 10, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '0d7df182-0d3a-48a6-93d4-8313a8e9c824', '\x3c6689b6ca6c16c780b5cd6a898b2b6624d05ab4ae7c8aa4379753532f51476b', '1577'),
	(288, NULL, 10, NULL, NULL, NULL, 'Comment', 6, 'Власов Алексей Петрович', NULL, '2026-12-15 15:13:24.871417+03', 'a57946f6-d0ad-4577-83ad-ef1138ef7183', NULL, '{"body": "Время срабатывания датчика сверено с журналом. Результаты переданы мастеру участка."}', NULL, NULL, NULL, NULL, NULL, '1587'),
	(289, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-15 15:13:24.873417+03', 'a57946f6-d0ad-4577-83ad-ef1138ef7183', NULL, '{"id": 10, "event_id": 288}', NULL, NULL, 'RepairComment.Add', 'f91a7219-dce1-4aa0-bbca-0bcc82e15c93', '\x31db77102cb66efea41ef70bb052e67088618d48d431495bc0ee0beffca73dce', '1587');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(365, NULL, 15, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-17 08:50:28.401891+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '1798'),
	(290, NULL, 10, NULL, NULL, 288, 'NotificationRequested', 6, 'Власов Алексей Петрович', NULL, '2026-12-15 15:13:24.871417+03', 'a57946f6-d0ad-4577-83ad-ef1138ef7183', NULL, '{"version": 1, "event_at": "2026-12-15T12:13:24.871417Z", "event_key": "v1:repair:event:288", "recipient_ids": [2, 3], "source_event_id": 288, "notification_kind": "RepairComment"}', NULL, NULL, NULL, NULL, NULL, '1587'),
	(291, NULL, 11, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:12:25.089691+03', '91f5d9ab-fa17-4bb2-bbf6-dde9988f083f', NULL, '{"status": "New", "site_id": 1, "subject": "Заготовка смещается относительно упора", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Пресс-автомат Grabener GK-180", "inventory_number": "MK-0153", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1602'),
	(292, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:12:25.092117+03', '91f5d9ab-fa17-4bb2-bbf6-dde9988f083f', NULL, '{"id": 11}', NULL, NULL, 'RepairRequest.Create', '51652eda-9c16-4bcf-8b4e-0aba90f11299', '\xb8663dfe0fe0bb457bad98b362f8385968d628e79f503bedb9d9196820a9dbd9', '1602'),
	(293, NULL, 11, NULL, NULL, 291, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:12:25.089691+03', '91f5d9ab-fa17-4bb2-bbf6-dde9988f083f', NULL, '{"version": 1, "event_at": "2026-12-16T05:12:25.089691Z", "event_key": "v1:repair:event:291", "recipient_ids": [2], "source_event_id": 291, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1602'),
	(294, NULL, 11, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-16 08:17:25.248477+03', '54aa36bf-5b46-4ed5-9bbc-bd873760c4dd', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1613'),
	(295, NULL, 11, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-16 08:17:25.245259+03', 'f17b130e-4d84-43ab-8147-55e27f245718', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1613'),
	(296, NULL, 11, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:17:25.245259+03', 'f17b130e-4d84-43ab-8147-55e27f245718', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T13:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '1613'),
	(297, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:17:25.249866+03', 'f17b130e-4d84-43ab-8147-55e27f245718', NULL, '{"id": 11, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '9c73231f-80fd-44cb-aad4-2090c8e568f4', '\xc57bfe5e23dd35fa39871e99f211eb371718b9e764bfa7c074580adbdcbfba90', '1613'),
	(298, NULL, 11, NULL, NULL, 295, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:17:25.245259+03', 'f17b130e-4d84-43ab-8147-55e27f245718', NULL, '{"version": 1, "event_at": "2026-12-16T05:17:25.245259Z", "event_key": "v1:repair:event:295", "recipient_ids": [4], "source_event_id": 295, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1613'),
	(299, NULL, 11, NULL, NULL, 296, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:17:25.245259+03', 'f17b130e-4d84-43ab-8147-55e27f245718', NULL, '{"version": 1, "event_at": "2026-12-16T05:17:25.245259Z", "event_key": "v1:repair:event:296", "recipient_ids": [4], "source_event_id": 296, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1613'),
	(300, NULL, 11, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:19:25.34708+03', '288337b6-a6c1-4e6a-97c5-2335488c221f', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1622'),
	(301, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 08:19:25.350311+03', '288337b6-a6c1-4e6a-97c5-2335488c221f', NULL, '{"id": 11, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '2b120bb1-4a2a-46dc-b44f-ae0b9754701f', '\x455163b9617a1dcf347cf59de7b4ddb634c8fe2bea745256bcd03e2b77438c75', '1622'),
	(302, NULL, 11, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 08:27:25.504265+03', '3dba5d02-2e1e-4f59-84ce-6c9c758bb2f5', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1632'),
	(303, NULL, 11, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-16 08:27:25.504265+03', '46e989eb-0b36-4f3a-9a85-d687adb01f12', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1632'),
	(306, NULL, 11, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 08:27:25.504265+03', '3dba5d02-2e1e-4f59-84ce-6c9c758bb2f5', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1632'),
	(307, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-16 08:27:25.511123+03', '3dba5d02-2e1e-4f59-84ce-6c9c758bb2f5', NULL, '{"id": 11, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '2d68175b-0f93-4524-a627-117d75b2d74f', '\xc571c0148590bf347f46a744b4d92919d330d5a8a47114bfd158c48e5772e178', '1632'),
	(308, NULL, 11, NULL, 1, NULL, 'ResultSubmitted', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 08:41:25.609953+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', NULL, '{"cause": "В креплении позиционирующего упора оснастки появился люфт.", "outcome": "Resolved", "participants": [{"id": 4, "name": "Белов Сергей Игоревич"}], "category_notes": null, "work_performed": "Осмотрели крепление и заменили изношенный элемент оснастки. На контрольных образцах положение метки стало повторяемым.", "recommendations": null, "fault_category_id": 1, "observed_condition": "Operational", "fault_category_code": "MECH", "fault_category_name": "Механика"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1642'),
	(309, NULL, 11, NULL, 1, NULL, 'EpisodeFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 08:41:25.609953+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', NULL, '{"outcome": "Submitted"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1642'),
	(310, NULL, 11, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-16 08:41:25.616609+03', '5bc817ae-9adf-4586-80c3-2df66d8afa2d', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1642'),
	(311, NULL, 11, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 08:41:25.609953+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1642'),
	(312, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-16 08:41:25.617393+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', NULL, '{"id": 11, "episode": 1, "event_id": 308, "result_event_id": 308}', NULL, NULL, 'RepairResult.Submit', 'a4ccc433-57a8-4fd8-b549-f3dac5c47a61', '\x61a7d816029efe2ba421b77d7296180f7796b4d7849b63777bccda0e502aa6a2', '1642'),
	(313, NULL, 11, NULL, NULL, 308, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-16 08:41:25.609953+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', NULL, '{"version": 1, "event_at": "2026-12-16T05:41:25.609953Z", "event_key": "v1:repair:event:308", "recipient_ids": [3], "source_event_id": 308, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1642'),
	(314, NULL, 11, NULL, 1, 308, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:49:25.776774+03', 'c8a5b8f3-7f0a-4b4a-8941-90a4390db360', NULL, '{"notes": "Проверена установка трёх заготовок подряд. Смещения нет.", "decision": "Accepted"}', NULL, NULL, NULL, NULL, NULL, '1656'),
	(315, NULL, 11, NULL, 1, 314, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:49:25.776774+03', 'c8a5b8f3-7f0a-4b4a-8941-90a4390db360', '{"status": "Completed"}', '{"status": "Closed"}', NULL, 'Проверена установка трёх заготовок подряд. Смещения нет.', NULL, NULL, NULL, '1656');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(316, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 08:49:25.781467+03', 'c8a5b8f3-7f0a-4b4a-8941-90a4390db360', NULL, '{"id": 11, "episode": 1, "event_id": 314, "result_event_id": 308}', NULL, NULL, 'RepairResult.Accept', 'a48b2f64-69c2-4fe6-a1d5-5c716e523f3d', '\xe556f60c9e176dae9ca97b088155dd409b737d6a941b0b89af1d3bef6f658f38', '1656'),
	(317, NULL, 12, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 11:15:26.059889+03', '5b8126a8-ed10-404d-878c-ea6d5b71d1f9', NULL, '{"status": "New", "site_id": 1, "subject": "Погасла подсветка зоны загрузки", "priority": "Low", "site_name": "Участок металлокерамики", "equipment_name": "Пресс-автомат Grabener GK-180", "inventory_number": "MK-0153", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1669'),
	(318, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 11:15:26.061974+03', '5b8126a8-ed10-404d-878c-ea6d5b71d1f9', NULL, '{"id": 12}', NULL, NULL, 'RepairRequest.Create', '874f894e-338e-49fa-bbd7-4efc3dca46fd', '\x8c07f27a661876f0758b79d66aa9324ed8d1067344f0cbee682ab466f759f2d2', '1669'),
	(319, NULL, 12, NULL, NULL, 317, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 11:15:26.059889+03', '5b8126a8-ed10-404d-878c-ea6d5b71d1f9', NULL, '{"version": 1, "event_at": "2026-12-16T08:15:26.059889Z", "event_key": "v1:repair:event:317", "recipient_ids": [2], "source_event_id": 317, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1669'),
	(320, NULL, 12, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-16 11:20:26.248725+03', '943b1948-147f-438e-ba05-0a0aaedfd344', NULL, '{"revision": 1, "deadline_at": "2026-12-21T15:00:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1680'),
	(321, NULL, 12, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 5, '2026-12-16 11:20:26.245932+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', '{"name": null, "assignee_id": null}', '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', NULL, NULL, NULL, NULL, NULL, '1680'),
	(322, NULL, 12, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:20:26.245932+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T12:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '1680'),
	(323, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:20:26.249881+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', NULL, '{"id": 12, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '4bf30d1f-9096-4a76-b7c1-c5e000efc987', '\xe42cbeb451b875740bab11f78393df8584069906e01afb8b0ab1bff2ed6f8fee', '1680'),
	(324, NULL, 12, NULL, NULL, 321, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:20:26.245932+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', NULL, '{"version": 1, "event_at": "2026-12-16T08:20:26.245932Z", "event_key": "v1:repair:event:321", "recipient_ids": [5], "source_event_id": 321, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1680'),
	(325, NULL, 12, NULL, NULL, 322, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:20:26.245932+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', NULL, '{"version": 1, "event_at": "2026-12-16T08:20:26.245932Z", "event_key": "v1:repair:event:322", "recipient_ids": [5], "source_event_id": 322, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1680'),
	(326, NULL, 12, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:22:26.353245+03', '41db035e-a2e5-499a-981f-5f6137e080f0', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "ELEC", "name": "Электрика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 2}', NULL, NULL, NULL, NULL, NULL, '1689'),
	(327, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:22:26.356511+03', '41db035e-a2e5-499a-981f-5f6137e080f0', NULL, '{"id": 12, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'bc0626d0-bdd9-4052-b436-dc69f8eb7d3d', '\x3613be62ed99f9276b18934d99f4d1a2bb4d124999d2fe527a63699edbe20447', '1689'),
	(328, NULL, 12, NULL, 1, NULL, 'EpisodeStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-16 11:30:26.525168+03', '53afedea-49cf-44a8-80c6-5fe705fc32a0', NULL, '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1699'),
	(329, NULL, 12, NULL, 1, NULL, 'Participant', NULL, NULL, 5, '2026-12-16 11:30:26.525168+03', '17571a0f-3a8a-461a-bf96-cee95700b7e5', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1699'),
	(332, NULL, 12, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-16 11:30:26.525168+03', '53afedea-49cf-44a8-80c6-5fe705fc32a0', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1699'),
	(333, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-16 11:30:26.53141+03', '53afedea-49cf-44a8-80c6-5fe705fc32a0', NULL, '{"id": 12, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', 'd903b962-6374-41a5-9cb7-ef9f477975ba', '\x149befb669de48df40a06752b4aac1ceebcc6b53f836799c8e47e6c965ecce62', '1699'),
	(334, NULL, 12, NULL, 1, NULL, 'EpisodeFinished', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:36:26.749538+03', 'c5f833d3-8c88-4fbd-85eb-555e3292998c', NULL, '{"outcome": "Cancelled"}', NULL, 'Неисправен переносной светильник. Заявка передана электрику участка, ремонт пресса не требуется.', NULL, NULL, NULL, '1708'),
	(335, NULL, 12, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-16 11:36:26.753338+03', '1226b5d1-908d-4dcf-8582-2c5f4089f2e3', NULL, '{"revision": 1, "deadline_at": "2026-12-21T15:00:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1708'),
	(336, NULL, 12, NULL, 1, NULL, 'StatusChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:36:26.749538+03', 'c5f833d3-8c88-4fbd-85eb-555e3292998c', '{"status": "InProgress"}', '{"status": "Cancelled"}', NULL, 'Неисправен переносной светильник. Заявка передана электрику участка, ремонт пресса не требуется.', NULL, NULL, NULL, '1708'),
	(337, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 11:36:26.754126+03', 'c5f833d3-8c88-4fbd-85eb-555e3292998c', NULL, '{"id": 12, "status": "Cancelled", "changed": true}', NULL, NULL, 'RepairWorkflow.Cancel', '7bd11770-4019-488a-adef-12bb1e585f06', '\x4f58f468b47d51348e83acdde517303366992084eca251c7945be468a4e2f742', '1708'),
	(363, NULL, 15, NULL, NULL, 361, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 08:45:28.242711+03', 'f537178d-0903-4e75-860f-b55e79994927', NULL, '{"version": 1, "event_at": "2026-12-17T05:45:28.242711Z", "event_key": "v1:repair:event:361", "recipient_ids": [2], "source_event_id": 361, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1787'),
	(338, NULL, 13, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 13:08:27.090665+03', '2f5147b8-43c3-491e-bc6e-01b417e7577d', NULL, '{"status": "New", "site_id": 1, "subject": "Сколы на кромке после раскроя сырой керамики", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Установка резки сырой керамики", "inventory_number": "MK-0124", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1722'),
	(339, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 13:08:27.093031+03', '2f5147b8-43c3-491e-bc6e-01b417e7577d', NULL, '{"id": 13}', NULL, NULL, 'RepairRequest.Create', '88a81176-248f-4a7a-99b7-d201b643467f', '\x27125493d1bbd000e37321241db03cc9b64220e00185311c9a5e6ca329b884d6', '1722'),
	(340, NULL, 13, NULL, NULL, 338, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 13:08:27.090665+03', '2f5147b8-43c3-491e-bc6e-01b417e7577d', NULL, '{"version": 1, "event_at": "2026-12-16T10:08:27.090665Z", "event_key": "v1:repair:event:338", "recipient_ids": [2], "source_event_id": 338, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1722'),
	(341, NULL, 14, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 15:42:27.2594+03', 'abd76086-4f84-43fb-bd8e-32af6d16dbac', NULL, '{"status": "New", "site_id": 1, "subject": "Следы задира на поверхности прижима", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Установка резки сырой керамики", "inventory_number": "MK-0124", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1734');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(342, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 15:42:27.261632+03', 'abd76086-4f84-43fb-bd8e-32af6d16dbac', NULL, '{"id": 14}', NULL, NULL, 'RepairRequest.Create', '387574fe-64f1-4bc7-9786-af0f4e5d7f74', '\x61338ea04b2893f2bd7140f157ae46cebbc1e2fe97fd27b571074b42eaa1b199', '1734'),
	(343, NULL, 14, NULL, NULL, 341, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-16 15:42:27.2594+03', 'abd76086-4f84-43fb-bd8e-32af6d16dbac', NULL, '{"version": 1, "event_at": "2026-12-16T12:42:27.2594Z", "event_key": "v1:repair:event:341", "recipient_ids": [2], "source_event_id": 341, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1734'),
	(344, NULL, 14, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-16 15:47:27.422837+03', '4fe790f1-069e-4eaa-ad78-1c4f391efda9', NULL, '{"revision": 1, "deadline_at": "2026-12-22T13:45:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1745'),
	(345, NULL, 14, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-16 15:47:27.419457+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1745'),
	(346, NULL, 14, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:47:27.419457+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-22T10:45:00Z"}', NULL, NULL, NULL, NULL, NULL, '1745'),
	(347, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:47:27.424005+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', NULL, '{"id": 14, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '093cdf6b-f999-40d5-bfa3-5c729b2716d6', '\x79ecd274bc0301b083721dd2215c97892cbb947c6dac2834787d58fc8db2c4ec', '1745'),
	(348, NULL, 14, NULL, NULL, 345, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:47:27.419457+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', NULL, '{"version": 1, "event_at": "2026-12-16T12:47:27.419457Z", "event_key": "v1:repair:event:345", "recipient_ids": [4], "source_event_id": 345, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1745'),
	(349, NULL, 14, NULL, NULL, 346, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:47:27.419457+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', NULL, '{"version": 1, "event_at": "2026-12-16T12:47:27.419457Z", "event_key": "v1:repair:event:346", "recipient_ids": [4], "source_event_id": 346, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1745'),
	(350, NULL, 14, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:49:27.520785+03', 'a4c0ae2b-9a99-4d15-9a0c-bce22c101e54', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1754'),
	(351, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-16 15:49:27.523599+03', 'a4c0ae2b-9a99-4d15-9a0c-bce22c101e54', NULL, '{"id": 14, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'db098464-6b49-416b-8f61-501d46649de8', '\x1f095ef1b3e884d1238e208f4d8d8f29e346054c35c2dc3432b2836edb0b7dc3', '1754'),
	(352, NULL, 14, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 15:57:27.677986+03', 'c3f95720-3d79-4ed7-9150-63983316674c', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1764'),
	(353, NULL, 14, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-16 15:57:27.677986+03', 'cccf2bc3-c54e-4647-8eb4-734c43afe8f7', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1764'),
	(356, NULL, 14, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 15:57:27.677986+03', 'c3f95720-3d79-4ed7-9150-63983316674c', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1764'),
	(357, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-16 15:57:27.683973+03', 'c3f95720-3d79-4ed7-9150-63983316674c', NULL, '{"id": 14, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', 'bd30046c-4747-4ad1-8a1b-6cd0a714baac', '\x56dd3e478ca00ede3786bf508aab2f333187afce1041d80f3ea577073a384525', '1764'),
	(358, NULL, 14, NULL, 1, NULL, 'WaitingStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 16:08:27.902341+03', '43265565-3178-4049-9660-92797f17910f', NULL, '{"reason": "ExternalWork", "explanation": "Лаборатория сравнивает отпечаток с поверхностью демонтированной накладки. Заключение ещё не получено."}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1773'),
	(359, NULL, 14, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-16 16:08:27.902341+03', '43265565-3178-4049-9660-92797f17910f', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1773'),
	(360, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-16 16:08:27.907758+03', '43265565-3178-4049-9660-92797f17910f', NULL, '{"id": 14, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', 'fb4d6e5c-e962-443d-8daf-2b605dfcfe84', '\xe8b90c57c013bb2260f075c3773b663806d5bae9da25eb20d5d42d23ad731306', '1773'),
	(361, NULL, 15, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 08:45:28.242711+03', 'f537178d-0903-4e75-860f-b55e79994927', NULL, '{"status": "New", "site_id": 1, "subject": "Не распознаётся метка края пластины", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Установка резки сырой керамики", "inventory_number": "MK-0124", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1787'),
	(366, NULL, 15, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:50:28.401891+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T13:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '1798'),
	(367, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:50:28.406859+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', NULL, '{"id": 15, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '9ba84e08-63e4-4181-a1e6-5732892cd166', '\xc31e01cddec4f6eb1841f067cd578e85c46aec9c2c6d09270b53f911d32615b3', '1798'),
	(368, NULL, 15, NULL, NULL, 365, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:50:28.401891+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', NULL, '{"version": 1, "event_at": "2026-12-17T05:50:28.401891Z", "event_key": "v1:repair:event:365", "recipient_ids": [6], "source_event_id": 365, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1798'),
	(369, NULL, 15, NULL, NULL, 366, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:50:28.401891+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', NULL, '{"version": 1, "event_at": "2026-12-17T05:50:28.401891Z", "event_key": "v1:repair:event:366", "recipient_ids": [6], "source_event_id": 366, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1798'),
	(370, NULL, 15, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:52:28.532925+03', '1c6f2a6f-5c18-453d-b711-e174e6055b5a', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "CTRL", "name": "КИП и автоматика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 3}', NULL, NULL, NULL, NULL, NULL, '1807'),
	(371, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 08:52:28.535557+03', '1c6f2a6f-5c18-453d-b711-e174e6055b5a', NULL, '{"id": 15, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '1292e601-be46-4e80-bbcb-826854510146', '\x46f1a8054024df2946d73a473d2c976571d9b1542a021c295ba2f5a1e97e5880', '1807'),
	(372, NULL, 15, NULL, 1, NULL, 'EpisodeStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-17 09:00:28.677447+03', '982b7cef-cf71-40a0-a0c3-9ad6825e5fac', NULL, '{"name": "Власов Алексей Петрович", "assignee_id": 6}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1817');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(373, NULL, 15, NULL, 1, NULL, 'Participant', NULL, NULL, 6, '2026-12-17 09:00:28.677447+03', 'dedd9c17-bcfe-4d17-bd4c-db62ca7c807c', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1817'),
	(376, NULL, 15, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-17 09:00:28.677447+03', '982b7cef-cf71-40a0-a0c3-9ad6825e5fac', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1817'),
	(377, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-17 09:00:28.683251+03', '982b7cef-cf71-40a0-a0c3-9ad6825e5fac', NULL, '{"id": 15, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '915ed64a-f3cd-46e7-9bb6-b1dce890a4ba', '\xe8f9942840b0cd1097d73b080c08e2ad663344228de8ca9dfe5a6b2ca6fccfdd', '1817'),
	(378, NULL, 1, NULL, NULL, 69, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.759483+03', '56bf5983-1bc3-4355-a96f-e6c3cce8a375', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1823'),
	(379, NULL, 1, NULL, NULL, 74, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.765385+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1826'),
	(380, NULL, 1, NULL, NULL, 75, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.769014+03', 'aa5178ce-42fa-43a8-8b10-a8bceb638b9b', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1828'),
	(381, NULL, 1, NULL, NULL, 101, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.77251+03', 'b3770163-0134-42fc-b49c-cb561b88ac56', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1830'),
	(382, NULL, 1, NULL, NULL, 105, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.775948+03', '0042694f-2d41-48e8-8f62-be48ded6e274', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1832'),
	(383, NULL, 1, NULL, NULL, 110, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.779445+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1834'),
	(384, NULL, 1, NULL, NULL, 111, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.78305+03', '33db8640-2956-47cb-b20e-22ebc4a2b6ff', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1838'),
	(385, NULL, 1, NULL, NULL, 123, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.786566+03', '1d7294e6-4a48-4f79-8d86-aa99e455109c', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1840'),
	(386, NULL, 2, NULL, NULL, 129, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.790331+03', 'cc70dc8a-4681-4334-9129-5d68d780a8d5', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1842'),
	(387, NULL, 2, NULL, NULL, 134, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.795194+03', '95f150c9-2b8f-4431-873c-90e987a9b396', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1844'),
	(388, NULL, 2, NULL, NULL, 135, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.799629+03', '95f150c9-2b8f-4431-873c-90e987a9b396', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1848'),
	(389, NULL, 15, NULL, 1, NULL, 'ResultSubmitted', 6, 'Власов Алексей Петрович', 6, '2026-12-17 09:14:28.798833+03', '06454a5a-9df2-454f-b384-f971af9a700f', NULL, '{"cause": "Крепление датчика ослабло, устойчивость регистрации метки снизилась.", "outcome": "Resolved", "participants": [{"id": 6, "name": "Власов Алексей Петрович"}], "category_notes": null, "work_performed": "Восстановили крепление и проверили регистрацию метки на нескольких контрольных образцах. Сигнал повторяется при всех проверенных положениях.", "recommendations": "При приёмке проверить распознавание метки на контрольном образце.", "fault_category_id": 3, "observed_condition": "Operational", "fault_category_code": "CTRL", "fault_category_name": "КИП и автоматика"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '1846'),
	(390, NULL, 15, NULL, 1, NULL, 'EpisodeFinished', 6, 'Власов Алексей Петрович', 6, '2026-12-17 09:14:28.798833+03', '06454a5a-9df2-454f-b384-f971af9a700f', NULL, '{"outcome": "Submitted"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1846'),
	(391, NULL, 2, NULL, NULL, 155, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.803147+03', '45bb438d-3cac-4e15-806e-a181bdc6c7db', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1850'),
	(392, NULL, 15, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-17 09:14:28.805109+03', 'fdf20993-3c93-4927-8718-517837addc41', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '1846'),
	(393, NULL, 15, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-17 09:14:28.798833+03', '06454a5a-9df2-454f-b384-f971af9a700f', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '1846'),
	(394, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-17 09:14:28.805939+03', '06454a5a-9df2-454f-b384-f971af9a700f', NULL, '{"id": 15, "episode": 1, "event_id": 389, "result_event_id": 389}', NULL, NULL, 'RepairResult.Submit', 'bedffca3-34e8-44f5-bc1b-a1464d7231a4', '\x8a63a67df03ed69c0eecd528e71f969c05018eda29c7a88c12daedf2137af1e6', '1846'),
	(396, NULL, 15, NULL, NULL, 389, 'NotificationRequested', 6, 'Власов Алексей Петрович', NULL, '2026-12-17 09:14:28.798833+03', '06454a5a-9df2-454f-b384-f971af9a700f', NULL, '{"version": 1, "event_at": "2026-12-17T06:14:28.798833Z", "event_key": "v1:repair:event:389", "recipient_ids": [3], "source_event_id": 389, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '1846'),
	(398, NULL, 3, NULL, NULL, 164, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.814019+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1860'),
	(399, NULL, 4, NULL, NULL, 178, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.817752+03', '4fb5472a-3de7-4193-8d77-9cbd147f3e42', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1863'),
	(411, NULL, 8, NULL, NULL, 250, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.883838+03', 'ab01aa97-d321-4b55-86c2-6d61cdb567ec', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1891'),
	(412, NULL, 9, NULL, NULL, 253, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.887321+03', '147024dd-14dd-48ac-8f0c-f9875a452917', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1895');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(413, NULL, 9, NULL, NULL, 258, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.891158+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1897'),
	(414, NULL, 9, NULL, NULL, 259, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.894979+03', '9b347a35-fc6d-4b3b-a844-eca72bdaaba0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1899'),
	(416, NULL, 10, NULL, NULL, 278, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.903149+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1903'),
	(418, NULL, 10, NULL, NULL, 290, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.912207+03', 'a57946f6-d0ad-4577-83ad-ef1138ef7183', NULL, '{"skipped": 0, "version": 1, "inserted": 2, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1907'),
	(420, NULL, 11, NULL, NULL, 298, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.920644+03', 'f17b130e-4d84-43ab-8147-55e27f245718', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1911'),
	(422, NULL, 11, NULL, NULL, 313, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.92901+03', '871295d9-e729-495e-a1d4-b36e09fd2a29', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1915'),
	(424, NULL, 12, NULL, NULL, 324, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.93767+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1919'),
	(426, NULL, 13, NULL, NULL, 340, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.946344+03', '2f5147b8-43c3-491e-bc6e-01b417e7577d', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1924'),
	(436, NULL, 16, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-17 11:08:29.267228+03', 'b88f90bb-4746-491f-a8ed-60f5f75383c6', NULL, '{"revision": 1, "deadline_at": "2026-12-21T15:00:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '1953'),
	(437, NULL, 16, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-17 11:08:29.264601+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '1953'),
	(438, NULL, 16, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:08:29.264601+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T12:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '1953'),
	(439, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:08:29.268405+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', NULL, '{"id": 16, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'a7509659-22fb-460b-8569-fbb714ae8d43', '\x92401b15661d8a931abcb325f00c525c07f90419f796317d0243760fcc32e785', '1953'),
	(440, NULL, 16, NULL, NULL, 437, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:08:29.264601+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', NULL, '{"version": 1, "event_at": "2026-12-17T08:08:29.264601Z", "event_key": "v1:repair:event:437", "recipient_ids": [4], "source_event_id": 437, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '1953'),
	(441, NULL, 16, NULL, NULL, 438, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:08:29.264601+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', NULL, '{"version": 1, "event_at": "2026-12-17T08:08:29.264601Z", "event_key": "v1:repair:event:438", "recipient_ids": [4], "source_event_id": 438, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '1953'),
	(442, NULL, 16, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:10:29.364735+03', '915e4ce0-e785-45de-bb10-791d74c7f731', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '1962'),
	(443, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 11:10:29.367411+03', '915e4ce0-e785-45de-bb10-791d74c7f731', NULL, '{"id": 16, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '576aafa2-5d4a-461f-95bd-adb83bdc430c', '\x00becba6c5d823b74cefd46b639488d67b33e2af3dc2bfb656792b1280d13d3a', '1962'),
	(450, NULL, 16, NULL, NULL, NULL, 'Comment', 4, 'Белов Сергей Игоревич', NULL, '2026-12-17 11:29:29.703967+03', '3bc0d4fb-0879-4679-9836-e1f78b81e492', NULL, '{"body": "На образцах с начала и конца прогона полосы совпадают по положению. Проверка разливочной головки продолжается."}', NULL, NULL, NULL, NULL, NULL, '1982'),
	(451, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-17 11:29:29.705882+03', '3bc0d4fb-0879-4679-9836-e1f78b81e492', NULL, '{"id": 16, "event_id": 450}', NULL, NULL, 'RepairComment.Add', '384d2901-d37a-4304-983d-3dbae32a1b6c', '\xcd280ba2e1c431dc2d19c9fb6b6fdc8771a1ff352cd3bfba75163daba5bc135f', '1982'),
	(452, NULL, 16, NULL, NULL, 450, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-17 11:29:29.703967+03', '3bc0d4fb-0879-4679-9836-e1f78b81e492', NULL, '{"version": 1, "event_at": "2026-12-17T08:29:29.703967Z", "event_key": "v1:repair:event:450", "recipient_ids": [2, 3], "source_event_id": 450, "notification_kind": "RepairComment"}', NULL, NULL, NULL, NULL, NULL, '1982'),
	(453, NULL, 17, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 14:55:29.918598+03', 'f92e373c-7a56-480a-8477-e524a4b82abe', NULL, '{"status": "New", "site_id": 1, "subject": "Прерывается индикация привода подложки", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Установка литья керамической ленты", "inventory_number": "MK-0119", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1997'),
	(454, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 14:55:29.920562+03', 'f92e373c-7a56-480a-8477-e524a4b82abe', NULL, '{"id": 17}', NULL, NULL, 'RepairRequest.Create', 'f6f82bcb-41c9-46bb-92bf-3dd54a2218ad', '\x629bdf195ac630de3fdd28abc705d9a32c426b8a20aaa6b8f5ead6a0b9488032', '1997'),
	(395, NULL, 3, NULL, NULL, 158, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.806774+03', 'b5e96d76-8596-4108-90fe-938f16264fa2', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1855'),
	(397, NULL, 3, NULL, NULL, 163, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.810422+03', '90c98e7f-5c46-4295-bc92-2b97969ec73a', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1858'),
	(400, NULL, 4, NULL, NULL, 183, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.82142+03', '1171da97-c977-4eef-aa7f-c9da180a366b', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1867'),
	(401, NULL, 4, NULL, NULL, 184, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.824965+03', '1171da97-c977-4eef-aa7f-c9da180a366b', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1869');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(402, NULL, 4, NULL, NULL, 207, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.831374+03', '46ab6600-e1b1-4bb6-9f0b-9ab5e4e1ab64', NULL, '{"skipped": 0, "version": 1, "inserted": 2, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1871'),
	(403, NULL, 5, NULL, NULL, 210, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.835312+03', '292850ba-33bc-42a3-aa8b-62ce700d00e5', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1874'),
	(404, NULL, 5, NULL, NULL, 215, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.83917+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1876'),
	(405, NULL, 5, NULL, NULL, 216, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.842822+03', '18c25ea6-e17d-460a-b718-47a946b8ec58', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1878'),
	(406, NULL, 6, NULL, NULL, 219, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.846325+03', '556d48d8-9ccc-4c76-8ad9-2700a980376f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1880'),
	(407, NULL, 7, NULL, NULL, 224, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.849791+03', '0d0b577e-965e-4942-a540-0f32b3f8b72f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1882'),
	(408, NULL, 7, NULL, NULL, 229, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.853271+03', '10efd772-389e-4a44-bf12-e05a740cfca0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1884'),
	(409, NULL, 7, NULL, NULL, 230, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.856836+03', '10efd772-389e-4a44-bf12-e05a740cfca0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1886'),
	(410, NULL, 7, NULL, NULL, 244, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 09:14:28.880083+03', '385d9d0c-a508-414d-a1e9-f7a2e0ef9666', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1888'),
	(415, NULL, 10, NULL, NULL, 273, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.898902+03', '9b5e67d3-2240-4d09-a605-71959c85cd75', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1901'),
	(417, NULL, 10, NULL, NULL, 279, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.907326+03', '2e57f1a1-f675-4549-a1ec-560d4f70495c', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1905'),
	(419, NULL, 11, NULL, NULL, 293, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.916331+03', '91f5d9ab-fa17-4bb2-bbf6-dde9988f083f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1909'),
	(421, NULL, 11, NULL, NULL, 299, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.924799+03', 'f17b130e-4d84-43ab-8147-55e27f245718', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1913'),
	(423, NULL, 12, NULL, NULL, 319, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.933369+03', '5b8126a8-ed10-404d-878c-ea6d5b71d1f9', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1917'),
	(425, NULL, 12, NULL, NULL, 325, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.941986+03', 'a05f03b8-dfaa-438b-9480-224f2b8a3fd1', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1921'),
	(427, NULL, 14, NULL, NULL, 343, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.950573+03', 'abd76086-4f84-43fb-bd8e-32af6d16dbac', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1926'),
	(428, NULL, 14, NULL, NULL, 348, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.954827+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1929'),
	(429, NULL, 14, NULL, NULL, 349, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.958588+03', '9d546550-6ff1-49f6-8bbd-c01e4d31e1af', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1931'),
	(430, NULL, 15, NULL, NULL, 363, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.962182+03', 'f537178d-0903-4e75-860f-b55e79994927', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1933'),
	(431, NULL, 15, NULL, NULL, 368, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.965747+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1935'),
	(432, NULL, 15, NULL, NULL, 369, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-17 11:03:28.969308+03', '44f508a6-f5f3-430e-a5e8-893e46cff195', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '1937'),
	(433, NULL, 16, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 11:03:29.0159+03', 'dbe51657-48c5-42f4-a4c7-d7fbc5dec6b6', NULL, '{"status": "New", "site_id": 1, "subject": "Продольные полосы на керамической ленте", "priority": "High", "site_name": "Участок металлокерамики", "equipment_name": "Установка литья керамической ленты", "inventory_number": "MK-0119", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '1942'),
	(434, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 11:03:29.018764+03', 'dbe51657-48c5-42f4-a4c7-d7fbc5dec6b6', NULL, '{"id": 16}', NULL, NULL, 'RepairRequest.Create', '50e1003d-b9af-415f-939a-1ff337b703e1', '\xe5a4fee9d784d19a66963fb1d8e6935a998c23070a68519516ddc8fc8bff2072', '1942'),
	(435, NULL, 16, NULL, NULL, 433, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 11:03:29.0159+03', 'dbe51657-48c5-42f4-a4c7-d7fbc5dec6b6', NULL, '{"version": 1, "event_at": "2026-12-17T08:03:29.0159Z", "event_key": "v1:repair:event:433", "recipient_ids": [2], "source_event_id": 433, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1942'),
	(444, NULL, 16, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-17 11:18:29.552141+03', 'bfab3651-33c7-420e-8bb8-49d6b7007458', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1972');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(445, NULL, 16, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-17 11:18:29.552141+03', '00a72239-a44e-4fd2-a50c-5839a7137ef5', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '1972'),
	(448, NULL, 16, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-17 11:18:29.552141+03', 'bfab3651-33c7-420e-8bb8-49d6b7007458', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '1972'),
	(449, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-17 11:18:29.560574+03', 'bfab3651-33c7-420e-8bb8-49d6b7007458', NULL, '{"id": 16, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', 'd36d4dc9-d572-41b2-999b-fe8b7b9000b3', '\x95ddf27ba9aaa3275483c48b55ddf4100a21d8593ac93b0e85b10814d7b92ea2', '1972'),
	(456, NULL, 17, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-17 15:00:30.172377+03', 'a7e481fe-fb5c-40ce-a19c-a0541062064c', NULL, '{"revision": 1, "deadline_at": "2026-12-22T09:15:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '2008'),
	(455, NULL, 17, NULL, NULL, 453, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-17 14:55:29.918598+03', 'f92e373c-7a56-480a-8477-e524a4b82abe', NULL, '{"version": 1, "event_at": "2026-12-17T11:55:29.918598Z", "event_key": "v1:repair:event:453", "recipient_ids": [2], "source_event_id": 453, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '1997'),
	(464, NULL, 17, NULL, 1, NULL, 'EpisodeStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-17 15:10:30.547544+03', '63b1e29c-404f-4c42-bf4e-8d41de103e73', NULL, '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2027'),
	(465, NULL, 17, NULL, 1, NULL, 'Participant', NULL, NULL, 5, '2026-12-17 15:10:30.547544+03', '70b745f6-9f65-4b11-9c53-5a9e6d673480', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '2027'),
	(468, NULL, 17, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-17 15:10:30.547544+03', '63b1e29c-404f-4c42-bf4e-8d41de103e73', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2027'),
	(469, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-17 15:10:30.554072+03', '63b1e29c-404f-4c42-bf4e-8d41de103e73', NULL, '{"id": 17, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '9ba9a8eb-02c8-42b4-8678-1666dabd7d3d', '\xc1e9f4083f51ec91c4969e0eb0b29a56bf8589356ffb13a5e159e203a513901d', '2027'),
	(470, NULL, 17, NULL, 1, NULL, 'WaitingStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-17 15:21:30.647941+03', 'd8d4979b-8040-4198-9476-761579b31234', NULL, '{"reason": "Approval", "explanation": "Повторный пуск согласуется с мастером после сверки записей с панели оператора."}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2036'),
	(471, NULL, 17, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-17 15:21:30.647941+03', 'd8d4979b-8040-4198-9476-761579b31234', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2036'),
	(472, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-17 15:21:30.653328+03', 'd8d4979b-8040-4198-9476-761579b31234', NULL, '{"id": 17, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', 'befbea46-8495-4ff0-bc03-0223ea544d7f', '\xbdc610d5b362202f7f4aeb4d41799c9bafbcc3b335e8961a9ec6b279030f4476', '2036'),
	(473, NULL, 18, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 08:32:30.962073+03', 'd99dde07-ba54-4e6e-ac5b-4f5e68edced9', NULL, '{"status": "New", "site_id": 1, "subject": "Нестабильная регистрация уровня в ёмкости подачи", "priority": "Low", "site_name": "Участок металлокерамики", "equipment_name": "Установка литья керамической ленты", "inventory_number": "MK-0119", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '2050'),
	(474, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 08:32:30.964315+03', 'd99dde07-ba54-4e6e-ac5b-4f5e68edced9', NULL, '{"id": 18}', NULL, NULL, 'RepairRequest.Create', '8f4f8ef7-22c0-475d-b177-2e8635139784', '\xc7fd3e4d27b141730fba97a9ee1e6f9ac1e49d2e6c00fb57fc44156948eae097', '2050'),
	(475, NULL, 18, NULL, NULL, 473, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 08:32:30.962073+03', 'd99dde07-ba54-4e6e-ac5b-4f5e68edced9', NULL, '{"version": 1, "event_at": "2026-12-18T05:32:30.962073Z", "event_key": "v1:repair:event:473", "recipient_ids": [2], "source_event_id": 473, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '2050'),
	(479, NULL, 19, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-18 11:12:31.295703+03', '9f2018cf-8431-4060-a57d-1804f0b5b88e', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '2073'),
	(480, NULL, 19, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-18 11:12:31.292384+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '2073'),
	(481, NULL, 19, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:12:31.292384+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T13:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '2073'),
	(482, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:12:31.296907+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', NULL, '{"id": 19, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'ba33d8a3-9fa7-41e3-aeec-59f06c76b7af', '\xa68821a7b0b4e5ac4e39526fef9cc565c62af98e8224b1fece7ba591578417ac', '2073'),
	(483, NULL, 19, NULL, NULL, 480, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:12:31.292384+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', NULL, '{"version": 1, "event_at": "2026-12-18T08:12:31.292384Z", "event_key": "v1:repair:event:480", "recipient_ids": [4], "source_event_id": 480, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '2073'),
	(484, NULL, 19, NULL, NULL, 481, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:12:31.292384+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', NULL, '{"version": 1, "event_at": "2026-12-18T08:12:31.292384Z", "event_key": "v1:repair:event:481", "recipient_ids": [4], "source_event_id": 481, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '2073'),
	(485, NULL, 19, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:14:31.405278+03', 'ba219b1c-c08e-4c37-9f41-2a75d19120c0', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '2082'),
	(486, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 11:14:31.408315+03', 'ba219b1c-c08e-4c37-9f41-2a75d19120c0', NULL, '{"id": 19, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '5898754b-924e-4a69-97f8-829fd6fe3883', '\x86ffb3f6d808bcb416aca4b86a2f050b41823cd553f6d2d89c2508bdd2f91186', '2082'),
	(493, NULL, 19, NULL, 1, NULL, 'ResultSubmitted', 4, 'Белов Сергей Игоревич', 4, '2026-12-18 11:36:31.771768+03', '5e849961-811a-4574-b857-d1e96653e548', NULL, '{"cause": "На доступном участке направляющей обнаружены загрязнение и повреждённый съёмный элемент защиты.", "outcome": "Resolved", "participants": [{"id": 4, "name": "Белов Сергей Игоревич"}], "category_notes": null, "work_performed": "Направляющая очищена, повреждённый элемент защиты заменён. При контрольных проходах стол перемещается равномерно.", "recommendations": null, "fault_category_id": 1, "observed_condition": "Operational", "fault_category_code": "MECH", "fault_category_name": "Механика"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '2102'),
	(457, NULL, 17, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 5, '2026-12-17 15:00:30.169642+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', '{"name": null, "assignee_id": null}', '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', NULL, NULL, NULL, NULL, NULL, '2008');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(458, NULL, 17, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:00:30.169642+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-22T06:15:00Z"}', NULL, NULL, NULL, NULL, NULL, '2008'),
	(459, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:00:30.173755+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', NULL, '{"id": 17, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '7502657d-a1a0-434d-a73d-619bf9c01590', '\xbb6587320c8e882622a07d9f0473ae7955cfc6d00719719192077ddb8cf20881', '2008'),
	(460, NULL, 17, NULL, NULL, 457, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:00:30.169642+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', NULL, '{"version": 1, "event_at": "2026-12-17T12:00:30.169642Z", "event_key": "v1:repair:event:457", "recipient_ids": [5], "source_event_id": 457, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '2008'),
	(461, NULL, 17, NULL, NULL, 458, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:00:30.169642+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', NULL, '{"version": 1, "event_at": "2026-12-17T12:00:30.169642Z", "event_key": "v1:repair:event:458", "recipient_ids": [5], "source_event_id": 458, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '2008'),
	(462, NULL, 17, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:02:30.398348+03', '6cfb445a-60c7-45e9-b7af-202143fbcdf4', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "ELEC", "name": "Электрика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 2}', NULL, NULL, NULL, NULL, NULL, '2017'),
	(463, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-17 15:02:30.400977+03', '6cfb445a-60c7-45e9-b7af-202143fbcdf4', NULL, '{"id": 17, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '91557ea4-d15f-426e-9b21-8dece1b71aee', '\xd86de198e18bbffa978f6dd90cfe474722583c69457bfa2714b3eb4d1fe61909', '2017'),
	(476, NULL, 19, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 11:07:31.131985+03', '6d603af2-a26d-4ea6-84f2-bc1bcf2414ed', NULL, '{"status": "New", "site_id": 1, "subject": "Стол неравномерно перемещается на пробном проходе", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Торцешлифовальный полуавтомат МШ273", "inventory_number": "MK-0214", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '2062'),
	(477, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 11:07:31.134203+03', '6d603af2-a26d-4ea6-84f2-bc1bcf2414ed', NULL, '{"id": 19}', NULL, NULL, 'RepairRequest.Create', '53973ba5-96ba-4b1f-a733-19f6a238e2ee', '\xa4cc644aa48a6da4869269ba741320edc9bb975d64b7f373ec64f4b84be276ec', '2062'),
	(478, NULL, 19, NULL, NULL, 476, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 11:07:31.131985+03', '6d603af2-a26d-4ea6-84f2-bc1bcf2414ed', NULL, '{"version": 1, "event_at": "2026-12-18T08:07:31.131985Z", "event_key": "v1:repair:event:476", "recipient_ids": [2], "source_event_id": 476, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '2062'),
	(487, NULL, 19, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-18 11:22:31.565704+03', 'cde7e671-d922-43ac-ad8f-1a222b8150ea', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2092'),
	(488, NULL, 19, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-18 11:22:31.565704+03', '358d81c6-a27c-400f-a27c-764c1b6002dd', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '2092'),
	(491, NULL, 19, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-18 11:22:31.565704+03', 'cde7e671-d922-43ac-ad8f-1a222b8150ea', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2092'),
	(492, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-18 11:22:31.573341+03', 'cde7e671-d922-43ac-ad8f-1a222b8150ea', NULL, '{"id": 19, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '3bb4a5e5-2373-4d60-afc5-daf78f602a7c', '\x0c94955c5cf0dc7c990a196d98471cd613214eb8da27d426ad0b028c18cf2a39', '2092'),
	(502, NULL, 20, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-18 13:33:32.149505+03', '29f1b994-0d18-4601-b879-e00ad54593b2', NULL, '{"revision": 1, "deadline_at": "2026-12-21T15:00:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '2129'),
	(503, NULL, 20, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 5, '2026-12-18 13:33:32.146524+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', '{"name": null, "assignee_id": null}', '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', NULL, NULL, NULL, NULL, NULL, '2129'),
	(504, NULL, 20, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:33:32.146524+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T12:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '2129'),
	(505, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:33:32.150656+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', NULL, '{"id": 20, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'a2d3d049-c01b-48d1-98a5-310cc8552a08', '\x46178d93b45bd0c519ed0006eae9d15b5c470331ccc23903ea18e2d784286b86', '2129'),
	(506, NULL, 20, NULL, NULL, 503, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:33:32.146524+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', NULL, '{"version": 1, "event_at": "2026-12-18T10:33:32.146524Z", "event_key": "v1:repair:event:503", "recipient_ids": [5], "source_event_id": 503, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '2129'),
	(507, NULL, 20, NULL, NULL, 504, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:33:32.146524+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', NULL, '{"version": 1, "event_at": "2026-12-18T10:33:32.146524Z", "event_key": "v1:repair:event:504", "recipient_ids": [5], "source_event_id": 504, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '2129'),
	(508, NULL, 20, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:35:32.248888+03', 'f17e1bec-bbad-41e7-916e-afa7e0b1f6b4', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "ELEC", "name": "Электрика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 2}', NULL, NULL, NULL, NULL, NULL, '2138'),
	(509, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-18 13:35:32.251558+03', 'f17e1bec-bbad-41e7-916e-afa7e0b1f6b4', NULL, '{"id": 20, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '8fec831d-5c0e-4243-aeb1-b43192a0b099', '\x2d546562e55590d02e4aa87a19f9b3fc12034f3d5a6ebc6a3c38a17ce31e842d', '2138'),
	(522, NULL, 21, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-19 08:22:33.031992+03', '23609e9d-8899-497b-97d0-ea5ed5ece5a4', NULL, '{"revision": 1, "deadline_at": "2026-12-20T09:15:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '2182'),
	(523, NULL, 21, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 4, '2026-12-19 08:22:33.029048+03', '55268701-e319-4caf-afbf-4adcb2db14aa', '{"name": null, "assignee_id": null}', '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', NULL, NULL, NULL, NULL, NULL, '2182'),
	(494, NULL, 19, NULL, 1, NULL, 'EpisodeFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-18 11:36:31.771768+03', '5e849961-811a-4574-b857-d1e96653e548', NULL, '{"outcome": "Submitted"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2102'),
	(495, NULL, 19, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-18 11:36:31.777776+03', '8a0ef0a6-f9b9-4476-aed5-dfd4b0618a02', NULL, '{"revision": 1, "deadline_at": "2026-12-20T16:30:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '2102');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(496, NULL, 19, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-18 11:36:31.771768+03', '5e849961-811a-4574-b857-d1e96653e548', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2102'),
	(497, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-18 11:36:31.778563+03', '5e849961-811a-4574-b857-d1e96653e548', NULL, '{"id": 19, "episode": 1, "event_id": 493, "result_event_id": 493}', NULL, NULL, 'RepairResult.Submit', '887d76cb-ddb5-409b-9c4f-e44cc63470dc', '\x4fdead4b30ebffd6a9cb88353fe7e32a438a880819c9bc743964c2f98c06364e', '2102'),
	(498, NULL, 19, NULL, NULL, 493, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-18 11:36:31.771768+03', '5e849961-811a-4574-b857-d1e96653e548', NULL, '{"version": 1, "event_at": "2026-12-18T08:36:31.771768Z", "event_key": "v1:repair:event:493", "recipient_ids": [3], "source_event_id": 493, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '2102'),
	(499, NULL, 20, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 13:28:31.991329+03', '864d81da-4c88-4113-854b-b9da181ca51c', NULL, '{"status": "New", "site_id": 1, "subject": "На панели исчез журнал состояния нагрева", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Конвейерная электропечь БЛОК-5М", "inventory_number": "MK-0352", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '2118'),
	(500, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 13:28:31.993737+03', '864d81da-4c88-4113-854b-b9da181ca51c', NULL, '{"id": 20}', NULL, NULL, 'RepairRequest.Create', 'c2210275-52e8-4740-80b3-9600de49a115', '\x787e4d89e24b8fd6cdd9b2f6272cf10ab99c1d75aaf8d17fc2de52d4238b7463', '2118'),
	(501, NULL, 20, NULL, NULL, 499, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-18 13:28:31.991329+03', '864d81da-4c88-4113-854b-b9da181ca51c', NULL, '{"version": 1, "event_at": "2026-12-18T10:28:31.991329Z", "event_key": "v1:repair:event:499", "recipient_ids": [2], "source_event_id": 499, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '2118'),
	(510, NULL, 20, NULL, 1, NULL, 'EpisodeStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-18 13:43:32.41013+03', '795b2dd9-1782-480e-b957-23c734acec47', NULL, '{"name": "Кузнецов Виктор Олегович", "assignee_id": 5}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2148'),
	(511, NULL, 20, NULL, 1, NULL, 'Participant', NULL, NULL, 5, '2026-12-18 13:43:32.41013+03', '85bdd136-df48-4e4b-9bfc-924025e207e7', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '2148'),
	(514, NULL, 20, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-18 13:43:32.41013+03', '795b2dd9-1782-480e-b957-23c734acec47', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2148'),
	(515, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-18 13:43:32.416395+03', '795b2dd9-1782-480e-b957-23c734acec47', NULL, '{"id": 20, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '7a5e46cf-1e2c-4f38-8104-ba30c2c9fcfa', '\xe3baf3f6c4a802d46e01c6be8900d0fc83334eb19601bdc9ff8b4a9bfdaa2514', '2148'),
	(516, NULL, 20, NULL, 1, NULL, 'WaitingStarted', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-18 13:54:32.51013+03', '25b69b08-8d8d-427d-ad26-d20867004f00', NULL, '{"reason": "Other", "explanation": "Запрошена резервная копия журнала для сверки времени сбоя с записью регистратора."}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2157'),
	(517, NULL, 20, NULL, 1, NULL, 'StatusChanged', 5, 'Кузнецов Виктор Олегович', 5, '2026-12-18 13:54:32.51013+03', '25b69b08-8d8d-427d-ad26-d20867004f00', '{"status": "InProgress"}', '{"status": "Waiting"}', '{"actual_id": 5, "delegated": false, "actual_name": "Кузнецов Виктор Олегович", "assigned_id": 5, "acting_reason": null, "assigned_name": "Кузнецов Виктор Олегович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2157'),
	(518, NULL, NULL, NULL, NULL, NULL, 'Command', 5, 'Кузнецов Виктор Олегович', NULL, '2026-12-18 13:54:32.516168+03', '25b69b08-8d8d-427d-ad26-d20867004f00', NULL, '{"id": 20, "status": "Waiting", "changed": true}', NULL, NULL, 'RepairWorkflow.Wait', 'aa304092-0124-4d6f-8c09-b832c47ae236', '\x33228995c3ad4c4483c8aa5b85ef8809dc562fef9d25b987e6e5ad365128247c', '2157'),
	(519, NULL, 21, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:17:32.757257+03', '1ad39607-5926-449e-87af-30ce0c7123c0', NULL, '{"status": "New", "site_id": 1, "subject": "Следы просыпи вокруг загрузочного люка барабана", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Шаровая мельница МШКМП 120", "inventory_number": "MK-0108", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '2171'),
	(520, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:17:32.759355+03', '1ad39607-5926-449e-87af-30ce0c7123c0', NULL, '{"id": 21}', NULL, NULL, 'RepairRequest.Create', '38d1f466-f279-4f81-afbe-979b015835d5', '\xd2467914bee1f4056db229221bea69773306cb9cf8a4eaaeff849f44cc103986', '2171'),
	(521, NULL, 21, NULL, NULL, 519, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:17:32.757257+03', '1ad39607-5926-449e-87af-30ce0c7123c0', NULL, '{"version": 1, "event_at": "2026-12-19T05:17:32.757257Z", "event_key": "v1:repair:event:519", "recipient_ids": [2], "source_event_id": 519, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '2171'),
	(530, NULL, 21, NULL, 1, NULL, 'EpisodeStarted', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 08:32:33.510047+03', '128e8e8d-7a4c-48e6-b593-c2fab50320d1', NULL, '{"name": "Белов Сергей Игоревич", "assignee_id": 4}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2201'),
	(531, NULL, 21, NULL, 1, NULL, 'Participant', NULL, NULL, 4, '2026-12-19 08:32:33.510047+03', '632f3c93-0e55-44f0-9110-884863fd9fbe', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '2201'),
	(534, NULL, 21, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 08:32:33.510047+03', '128e8e8d-7a4c-48e6-b593-c2fab50320d1', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2201'),
	(524, NULL, 21, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:22:33.029048+03', '55268701-e319-4caf-afbf-4adcb2db14aa', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-20T06:15:00Z"}', NULL, NULL, NULL, NULL, NULL, '2182'),
	(525, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:22:33.033178+03', '55268701-e319-4caf-afbf-4adcb2db14aa', NULL, '{"id": 21, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', '3611a8c5-6ae4-40fe-8d35-ccafaf738964', '\x1908cf7a2ee73b97f8ec5e1df24f47aecd28d92f444dec679400cec7fb35fe53', '2182'),
	(526, NULL, 21, NULL, NULL, 523, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:22:33.029048+03', '55268701-e319-4caf-afbf-4adcb2db14aa', NULL, '{"version": 1, "event_at": "2026-12-19T05:22:33.029048Z", "event_key": "v1:repair:event:523", "recipient_ids": [4], "source_event_id": 523, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '2182'),
	(527, NULL, 21, NULL, NULL, 524, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:22:33.029048+03', '55268701-e319-4caf-afbf-4adcb2db14aa', NULL, '{"version": 1, "event_at": "2026-12-19T05:22:33.029048Z", "event_key": "v1:repair:event:524", "recipient_ids": [4], "source_event_id": 524, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '2182'),
	(528, NULL, 21, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:24:33.253778+03', '0308943f-4a61-49ec-8bb5-fb6a8405876c', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "MECH", "name": "Механика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 1}', NULL, NULL, NULL, NULL, NULL, '2191'),
	(529, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 08:24:33.257647+03', '0308943f-4a61-49ec-8bb5-fb6a8405876c', NULL, '{"id": 21, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', 'aeb37eaa-5a14-48eb-872f-e215e8f12b53', '\xa472ff6e3fa0814b051cad399cbe3a03eb51a678f0299831b166b15e54f15cbc', '2191');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(536, NULL, 21, NULL, 1, NULL, 'ResultSubmitted', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 08:46:33.615525+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', NULL, '{"cause": "Уплотнение загрузочного люка сместилось и неплотно прилегало к посадочной поверхности.", "outcome": "Resolved", "participants": [{"id": 4, "name": "Белов Сергей Игоревич"}], "category_notes": null, "work_performed": "Восстановили посадку уплотнения. После контрольного цикла следов просыпи на наружной поверхности барабана не обнаружили.", "recommendations": null, "fault_category_id": 1, "observed_condition": "Operational", "fault_category_code": "MECH", "fault_category_name": "Механика"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '2211'),
	(537, NULL, 21, NULL, 1, NULL, 'EpisodeFinished', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 08:46:33.615525+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', NULL, '{"outcome": "Submitted"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2211'),
	(538, NULL, 21, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-19 08:46:33.622062+03', '383e511e-88b4-4819-b122-b86624dcc51b', NULL, '{"revision": 1, "deadline_at": "2026-12-20T09:15:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '2211'),
	(539, NULL, 21, NULL, 1, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 08:46:33.615525+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 4, "delegated": false, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2211'),
	(540, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 08:46:33.622853+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', NULL, '{"id": 21, "episode": 1, "event_id": 536, "result_event_id": 536}', NULL, NULL, 'RepairResult.Submit', '59c560f8-eb18-46e1-9f0e-ed18cc668874', '\xb4a1ab72976207df6fc57a920175b2718440b261b3272e57ba4b192cbde50dc6', '2211'),
	(541, NULL, 21, NULL, NULL, 536, 'NotificationRequested', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 08:46:33.615525+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', NULL, '{"version": 1, "event_at": "2026-12-19T05:46:33.615525Z", "event_key": "v1:repair:event:536", "recipient_ids": [3], "source_event_id": 536, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '2211'),
	(542, NULL, 21, NULL, 1, 536, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:54:33.778363+03', '9b869098-2428-47ff-9014-66373b099a48', NULL, '{"notes": "После независимого контрольного наблюдения зона люка осталась чистой.", "decision": "Accepted"}', NULL, NULL, NULL, NULL, NULL, '2225'),
	(543, NULL, 21, NULL, 1, 542, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:54:33.778363+03', '9b869098-2428-47ff-9014-66373b099a48', '{"status": "Completed"}', '{"status": "Closed"}', NULL, 'После независимого контрольного наблюдения зона люка осталась чистой.', NULL, NULL, NULL, '2225'),
	(544, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 08:54:33.783164+03', '9b869098-2428-47ff-9014-66373b099a48', NULL, '{"id": 21, "episode": 1, "event_id": 542, "result_event_id": 536}', NULL, NULL, 'RepairResult.Accept', '5e0bc855-378a-40fd-9a84-3a4d4b4f1275', '\x1a700e74ba17eeb58a094da2f04137eadb0e87ef39b7612292ae45c1a6009b54', '2225'),
	(548, NULL, 22, NULL, NULL, NULL, 'DeadlineSet', NULL, NULL, NULL, '2026-12-19 09:41:34.091234+03', '92da5a9a-702c-4ca3-a06d-04a2907a6a8c', NULL, '{"revision": 1, "deadline_at": "2026-12-21T13:45:00+03:00"}', NULL, NULL, NULL, NULL, NULL, '2249'),
	(549, NULL, 22, NULL, NULL, NULL, 'AssignmentChanged', 2, 'Лебедев Илья Сергеевич', 6, '2026-12-19 09:41:34.088092+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', '{"name": null, "assignee_id": null}', '{"name": "Власов Алексей Петрович", "assignee_id": 6}', NULL, NULL, NULL, NULL, NULL, '2249'),
	(550, NULL, 22, NULL, NULL, NULL, 'DeadlineChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:41:34.088092+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', '{"revision": 0, "deadline_at": null}', '{"revision": 1, "deadline_at": "2026-12-21T10:45:00Z"}', NULL, NULL, NULL, NULL, NULL, '2249'),
	(551, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:41:34.092408+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', NULL, '{"id": 22, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Assign', 'b4249c27-4d27-461d-84d4-3cdc4b0ed64d', '\xc91f8563e049e08ce77d208545abc8e629ee6bb35b89fd3eada2481adef17600', '2249'),
	(552, NULL, 22, NULL, NULL, 549, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:41:34.088092+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', NULL, '{"version": 1, "event_at": "2026-12-19T06:41:34.088092Z", "event_key": "v1:repair:event:549", "recipient_ids": [6], "source_event_id": 549, "notification_kind": "RepairAssigned"}', NULL, NULL, NULL, NULL, NULL, '2249'),
	(553, NULL, 22, NULL, NULL, 550, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:41:34.088092+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', NULL, '{"version": 1, "event_at": "2026-12-19T06:41:34.088092Z", "event_key": "v1:repair:event:550", "recipient_ids": [6], "source_event_id": 550, "notification_kind": "RepairDeadlineChanged"}', NULL, NULL, NULL, NULL, NULL, '2249'),
	(679, NULL, NULL, 6, NULL, 625, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.451355+03', '55b09fbf-2277-44f2-a99c-3c367dcdbdf6', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2791'),
	(535, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 08:32:33.515779+03', '128e8e8d-7a4c-48e6-b593-c2fab50320d1', NULL, '{"id": 21, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '377cfc5c-2cdc-4800-b4a5-86b44302330f', '\x876ae0d1ec32344ae714a575b58a5c9ca19a1023f84e92731cc6f4a4bfa4932b', '2201'),
	(545, NULL, 22, NULL, NULL, NULL, 'Created', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 09:36:33.94137+03', '3ad91cb3-21c9-40cb-93f5-48a49ed532fc', NULL, '{"status": "New", "site_id": 1, "subject": "Счётчик пропускает отдельные циклы пресса", "priority": "Medium", "site_name": "Участок металлокерамики", "equipment_name": "Пресс-автомат Grabener GK-180", "inventory_number": "MK-0153", "fault_category_id": null}', NULL, NULL, NULL, NULL, NULL, '2238'),
	(546, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 09:36:33.943713+03', '3ad91cb3-21c9-40cb-93f5-48a49ed532fc', NULL, '{"id": 22}', NULL, NULL, 'RepairRequest.Create', '1f9cb7d7-38cd-4250-bf54-94354954cb39', '\x291f16147711bc062c1f36b60bf754ad98be3ce4ffa861a75bbe5f0c39bf0c6f', '2238'),
	(547, NULL, 22, NULL, NULL, 545, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 09:36:33.94137+03', '3ad91cb3-21c9-40cb-93f5-48a49ed532fc', NULL, '{"version": 1, "event_at": "2026-12-19T06:36:33.94137Z", "event_key": "v1:repair:event:545", "recipient_ids": [2], "source_event_id": 545, "notification_kind": "RepairCreated"}', NULL, NULL, NULL, NULL, NULL, '2238'),
	(556, NULL, 22, NULL, 1, NULL, 'EpisodeStarted', 6, 'Власов Алексей Петрович', 6, '2026-12-19 09:51:34.452495+03', '764ba541-861c-43b3-ba30-b54ba7299838', NULL, '{"name": "Власов Алексей Петрович", "assignee_id": 6}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2268'),
	(557, NULL, 22, NULL, 1, NULL, 'Participant', NULL, NULL, 6, '2026-12-19 09:51:34.452495+03', '3ca07fbd-6faa-4fb2-91de-f02755dba26d', NULL, '{"basis": "Assigned"}', NULL, NULL, NULL, NULL, NULL, '2268'),
	(560, NULL, 22, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-19 09:51:34.452495+03', '764ba541-861c-43b3-ba30-b54ba7299838', '{"status": "New"}', '{"status": "InProgress"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2268'),
	(561, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 09:51:34.459086+03', '764ba541-861c-43b3-ba30-b54ba7299838', NULL, '{"id": 22, "status": "InProgress", "changed": true}', NULL, NULL, 'RepairWorkflow.Start', '9d6ffcbf-de52-44c4-b5bf-61a78dfff4be', '\xf050830fc9b5311f31f9bea7b997b92b77275ed8fe407875d363edfdb38403b4', '2268'),
	(577, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:41:35.436104+03', 'a2cd7e91-5448-4b8f-9f0b-5c8640206916', NULL, '{"Id": 5}', NULL, NULL, 'Maintenance.TemplateCreate', 'a2a791e4-2a99-4f4e-b7c9-888512c84e59', '\x1a7e2956c01bf53865e5d4af44cb52351bbff73d9f0e1b128fb369f082f205ba', '2354');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(578, NULL, NULL, 1, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:05:35.680228+03', '42701a88-6d36-4ece-93a6-29d667cad903', NULL, '{"notes": "После замены вставки муфты проверить шпиндельный узел и показания датчика вибрации.", "title": "Периодическое ТО шпиндельного узла", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступные поверхности и крепления ограждений шпиндельного узла."}, {"position": 2, "description": "Проверить показания контрольной индикации при пробном прогоне."}, {"position": 3, "description": "Сверить отметку о состоянии муфты с журналом предыдущего обслуживания."}], "assignee_id": 4, "template_id": 1, "equipment_id": 15, "assignee_name": "Белов Сергей Игоревич", "equipment_name": "Торцешлифовальный полуавтомат МШ273", "planned_end_at": "2026-12-19T08:55:00Z", "planned_minutes": 45, "related_task_id": null, "inventory_number": "MK-0214", "planned_start_at": "2026-12-19T08:10:00Z"}', NULL, NULL, NULL, NULL, NULL, '2366'),
	(579, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:05:35.680799+03', '42701a88-6d36-4ece-93a6-29d667cad903', NULL, '{"Id": 1, "Version": 2367, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', 'f7d74bd9-7155-4a40-9981-9af287c5d448', '\xc28c62ce8bd38bdec54c15a22274e352e156f8c519bb858cfabd08b667ff37ca', '2366'),
	(580, NULL, NULL, 1, NULL, 578, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:05:35.680228+03', '42701a88-6d36-4ece-93a6-29d667cad903', NULL, '{"version": 1, "event_at": "2026-12-19T08:05:35.680228Z", "event_key": "v1:maintenance:event:578", "recipient_ids": [4], "source_event_id": 578, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2366'),
	(594, NULL, NULL, 2, NULL, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:50:36.665302+03', '884024a3-d4fe-4017-8b27-559ee8ac5edf', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "InProgress", "started_at": "2026-12-19T08:50:36.665302Z", "assignee_id": 4, "finished_at": null, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2442'),
	(595, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:50:36.667598+03', '884024a3-d4fe-4017-8b27-559ee8ac5edf', NULL, '{"id": 2, "version": 2443}', NULL, NULL, 'MaintenanceExecution.Start', 'c68424dd-fb5e-49ce-844f-2c78f0039188', '\x886859d8c84465d2c6bd325e1f9d49467a6e6ba0a2c1e2726cefd9d05d19dcda', '2442'),
	(596, NULL, NULL, 2, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:53:36.753428+03', '49a1fb57-9d94-4320-ba83-fbf7ffbd6f4b', '{"outcome": null, "position": 1, "marked_at": null, "description": "Осмотреть доступные поверхности барабана и ограждений опорных узлов.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T08:53:36.753428Z", "assignee_id": 4, "description": "Осмотреть доступные поверхности барабана и ограждений опорных узлов.", "explanation": "Видимые участки барабана и ограждений осмотрены. Повреждений не выявлено.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2452'),
	(597, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:53:36.756381+03', '49a1fb57-9d94-4320-ba83-fbf7ffbd6f4b', NULL, '{"id": 2, "version": 2453}', NULL, NULL, 'MaintenanceExecution.Mark', '54da3f43-4b4a-4cbc-a7c1-bda22680cb94', '\x0298d058dce19036bb83119ac4f80b390ad6436da8b535a4336c54f760d694e3', '2452'),
	(616, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 13:12:38.056913+03', '059425b2-b901-46e1-b143-76acdd102307', NULL, '{"id": 5, "version": 2547}', NULL, NULL, 'MaintenanceExecution.Mark', 'c9ebd5f1-29fd-4db9-82fb-da1994a29a89', '\x488364aa04cf502a962f91bf0ad111e6b13b7b62c44e8dede0bd93288974db4d', '2546'),
	(554, NULL, 22, NULL, NULL, NULL, 'CategoryChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:43:34.192786+03', '017f349f-746f-456a-87bf-c6fe893a69f1', '{"code": null, "name": null, "notes": null, "confirmed_by": null, "confirmed_by_id": null, "fault_category_id": null}', '{"code": "CTRL", "name": "КИП и автоматика", "notes": null, "confirmed_by": "Лебедев Илья Сергеевич", "confirmed_by_id": 2, "fault_category_id": 3}', NULL, NULL, NULL, NULL, NULL, '2258'),
	(555, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 09:43:34.195906+03', '017f349f-746f-456a-87bf-c6fe893a69f1', NULL, '{"id": 22, "status": "New", "changed": true}', NULL, NULL, 'RepairWorkflow.Category', '98f43629-42d6-44dd-9b50-a69a7d7cca90', '\x36fef9a69defccfda5dac03d6182cf6033f62eba59c46db2fa13ab8d8e4144f9', '2258'),
	(562, NULL, 22, NULL, 1, NULL, 'ResultSubmitted', 6, 'Власов Алексей Петрович', 6, '2026-12-19 10:05:34.558975+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', NULL, '{"cause": "В непрерывном контрольном прогоне пропуск не наблюдался, первопричина пока не определена.", "outcome": "NotConfirmed", "participants": [{"id": 6, "name": "Власов Алексей Петрович"}], "category_notes": null, "work_performed": "Сравнили показания счётчика с журналом контрольной серии. Расхождений в этой серии не обнаружили.", "recommendations": null, "fault_category_id": 3, "observed_condition": "Limited", "fault_category_code": "CTRL", "fault_category_name": "КИП и автоматика"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "document_copies": [], "difference_reason": null}', NULL, NULL, NULL, NULL, '2278'),
	(563, NULL, 22, NULL, 1, NULL, 'EpisodeFinished', 6, 'Власов Алексей Петрович', 6, '2026-12-19 10:05:34.558975+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', NULL, '{"outcome": "Submitted"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2278'),
	(564, NULL, 22, NULL, NULL, NULL, 'DeadlineClosed', NULL, NULL, NULL, '2026-12-19 10:05:34.565042+03', '6646017b-5fab-4a6e-9112-ef23451ca980', NULL, '{"revision": 1, "deadline_at": "2026-12-21T13:45:00+03:00", "was_overdue": false}', NULL, NULL, NULL, NULL, NULL, '2278'),
	(565, NULL, 22, NULL, 1, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-19 10:05:34.558975+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', '{"status": "InProgress"}', '{"status": "Completed"}', '{"actual_id": 6, "delegated": false, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2278'),
	(566, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 10:05:34.565786+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', NULL, '{"id": 22, "episode": 1, "event_id": 562, "result_event_id": 562}', NULL, NULL, 'RepairResult.Submit', '7d377369-ec9f-4ab8-9be0-9214394602d5', '\xdc55dc606f48a0309036d95131e42f6ddd14185b96f33cca655cd8cdbbc222a1', '2278'),
	(567, NULL, 22, NULL, NULL, 562, 'NotificationRequested', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 10:05:34.558975+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', NULL, '{"version": 1, "event_at": "2026-12-19T07:05:34.558975Z", "event_key": "v1:repair:event:562", "recipient_ids": [3], "source_event_id": 562, "notification_kind": "RepairResultSubmitted"}', NULL, NULL, NULL, NULL, NULL, '2278'),
	(568, NULL, 22, NULL, 1, 562, 'Acceptance', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 10:13:34.719804+03', '7706880f-c13e-449a-a318-7044099d8bac', NULL, '{"notes": "В непрерывной серии расхождений нет. При повторении сбоя зафиксировать длительность паузы.", "decision": "Accepted"}', NULL, NULL, NULL, NULL, NULL, '2292'),
	(569, NULL, 22, NULL, 1, 568, 'StatusChanged', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 10:13:34.719804+03', '7706880f-c13e-449a-a318-7044099d8bac', '{"status": "Completed"}', '{"status": "Closed"}', NULL, 'В непрерывной серии расхождений нет. При повторении сбоя зафиксировать длительность паузы.', NULL, NULL, NULL, '2292'),
	(570, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 10:13:34.724242+03', '7706880f-c13e-449a-a318-7044099d8bac', NULL, '{"id": 22, "episode": 1, "event_id": 568, "result_event_id": 562}', NULL, NULL, 'RepairResult.Accept', 'b955695c-3648-4458-b0d5-cf3adf1dfded', '\x87e96fc4b0d607f591d8963e6ee5f0af68223de67561e4a866d50fde95f91279', '2292'),
	(571, NULL, 22, NULL, 1, 562, 'StatusChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:21:34.874703+03', '1bf00e7e-15da-414e-b951-35cb3d0e35c8', '{"status": "Closed"}', '{"status": "New"}', NULL, 'После остановки между партиями первый цикл снова не попал в журнал. Нужна проверка счётчика после паузы.', NULL, NULL, NULL, '2305'),
	(572, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:21:34.877787+03', '1bf00e7e-15da-414e-b951-35cb3d0e35c8', NULL, '{"id": 22, "episode": 1, "event_id": 571, "result_event_id": 562}', NULL, NULL, 'RepairResult.Reopen', 'b0d7f46c-35a4-4c58-8df3-007d7e1e6b00', '\x4066629373fb9d3828addeb38c27e41a765c7ea96674311af37dc730febdbe32', '2305'),
	(573, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:25:35.02333+03', 'e4d947d7-df28-493c-b797-b3ce73b41c05', NULL, '{"Id": 1}', NULL, NULL, 'Maintenance.TemplateCreate', '0878f762-875a-4e71-83b8-71b3830bd961', '\xe7486a9e4b6be77bd6381caa13babb321391db91e1a2da11bc048d13796798a3', '2316'),
	(574, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:29:35.136649+03', '3f60eb31-dd17-4508-b5fd-2e08b0de7535', NULL, '{"Id": 2}', NULL, NULL, 'Maintenance.TemplateCreate', '14b53df6-7d1b-4af0-86b6-5f1be2afce53', '\x05b2461faed3da8ce27f47a9f5dbcbb5c59730cad57988192c276b22214e6799', '2325'),
	(575, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:33:35.227735+03', '98aed856-1430-4c83-b9c1-828b13bc734f', NULL, '{"Id": 3}', NULL, NULL, 'Maintenance.TemplateCreate', '12275a27-5cd3-4ee7-b2cf-3b4d3d82c797', '\x0401b16d51b133800e7dcd07fac1852ff2078504756750adf0e2e83d13dc8fc9', '2334'),
	(576, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 10:37:35.305699+03', '37fdf49d-6624-44a7-98b3-841f2f23787d', NULL, '{"Id": 4}', NULL, NULL, 'Maintenance.TemplateCreate', '9a6f47dd-2cff-4d63-a818-f867862da0e1', '\x14f689920444c3b373654f67db690d167d4d3ff68bf0940ca032095b5163f1d3', '2343');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(581, NULL, NULL, 1, NULL, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:11:35.943312+03', '62c65733-21ce-4aa7-8ae9-6822e6169f5b', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "InProgress", "started_at": "2026-12-19T08:11:35.943312Z", "assignee_id": 4, "finished_at": null, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2378'),
	(582, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:11:35.95121+03', '62c65733-21ce-4aa7-8ae9-6822e6169f5b', NULL, '{"id": 1, "version": 2379}', NULL, NULL, 'MaintenanceExecution.Start', '8d905005-4ee1-4dc5-82b1-e0d8c637b4da', '\xf6bc901b2869817d937354fb28aa65c2a52324c2d4f3eb68967c267c00b6d32d', '2378'),
	(680, NULL, NULL, 7, NULL, 636, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.456301+03', '83f74a6c-8196-4a90-a3fe-2bca6fbf0f3c', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2793'),
	(681, NULL, NULL, 8, NULL, 639, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.46133+03', '5b7e424d-1822-43c6-8907-8afcb432e038', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2795'),
	(583, NULL, NULL, 1, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:14:36.056332+03', 'c3214dda-b665-43d6-b9ba-d7e41d5d822b', '{"outcome": null, "position": 1, "marked_at": null, "description": "Осмотреть доступные поверхности и крепления ограждений шпиндельного узла.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T08:14:36.056332Z", "assignee_id": 4, "description": "Осмотреть доступные поверхности и крепления ограждений шпиндельного узла.", "explanation": "Крепления и ограждения осмотрены, отклонений не обнаружено.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2388'),
	(584, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:14:36.062196+03', 'c3214dda-b665-43d6-b9ba-d7e41d5d822b', NULL, '{"id": 1, "version": 2389}', NULL, NULL, 'MaintenanceExecution.Mark', 'cd031d9d-707c-4f87-9938-35bd328b0791', '\x53087f0c8793de73cc1c1d3c795a828d135b73ff30a89e5e14faf1036cf4f001', '2388'),
	(585, NULL, NULL, 1, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:17:36.171624+03', '72261f32-c578-46c9-8d3e-46b3da154b40', '{"outcome": null, "position": 2, "marked_at": null, "description": "Проверить показания контрольной индикации при пробном прогоне.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 2, "marked_at": "2026-12-19T08:17:36.171624Z", "assignee_id": 4, "description": "Проверить показания контрольной индикации при пробном прогоне.", "explanation": "Индикация в ходе пробного прогона стабильна.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2397'),
	(586, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:17:36.174691+03', '72261f32-c578-46c9-8d3e-46b3da154b40', NULL, '{"id": 1, "version": 2398}', NULL, NULL, 'MaintenanceExecution.Mark', '26e99372-8685-494a-9325-c385dce284ed', '\x8e8071b4d84ea67fc274ab1f38304682801d335e0241519e5c07b1a7fcde3c10', '2397'),
	(587, NULL, NULL, 1, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:20:36.273901+03', 'ec46ad0c-cc18-400e-b90a-98fb464843ae', '{"outcome": null, "position": 3, "marked_at": null, "description": "Сверить отметку о состоянии муфты с журналом предыдущего обслуживания.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 3, "marked_at": "2026-12-19T08:20:36.273901Z", "assignee_id": 4, "description": "Сверить отметку о состоянии муфты с журналом предыдущего обслуживания.", "explanation": "Сведения в журнале обслуживания соответствуют результатам осмотра.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2406'),
	(588, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:20:36.27676+03', 'ec46ad0c-cc18-400e-b90a-98fb464843ae', NULL, '{"id": 1, "version": 2407}', NULL, NULL, 'MaintenanceExecution.Mark', '7ed815a5-f0f7-44d2-811d-e76fbcb1bba5', '\xc0a1fb03c0603bc779f8807b4ee1ed9929cb499a7580895fecbe1a123b1ca520', '2406'),
	(589, NULL, NULL, 1, NULL, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:22:36.369259+03', '9a8c5724-a3e0-4819-81e0-dc23290b5ced', '{"status": "InProgress", "started_at": "2026-12-19T08:11:35.943312Z", "finished_at": null}', '{"status": "Completed", "file_ids": [], "started_at": "2026-12-19T08:11:35.943312Z", "assignee_id": 4, "finished_at": "2026-12-19T08:22:36.369259Z", "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "completion_notes": "Пункты карты обслуживания выполнены. Во время контрольного прогона отклонений не обнаружено.", "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2415'),
	(590, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:22:36.374283+03', '9a8c5724-a3e0-4819-81e0-dc23290b5ced', NULL, '{"id": 1, "version": 2416}', NULL, NULL, 'MaintenanceExecution.Complete', 'f2749713-bd81-4dd1-b121-a68abad3a027', '\xd754695e41109346b013f4989833d7ae518d0e2c9409a5becb96225ea34ddb6d', '2415'),
	(591, NULL, NULL, 2, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:44:36.530723+03', 'b6b64cf2-8450-418f-b0fd-993f86a516e0', NULL, '{"notes": "Сопоставить характер стука у опорного ролика с описанием в заявке на ремонт.", "title": "Осмотр барабана и опорных роликов", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступные поверхности барабана и ограждений опорных узлов."}, {"position": 2, "description": "Проверить наличие стука у опорного ролика при вращении барабана."}, {"position": 3, "description": "Осмотреть контур прилегания загрузочного люка."}], "assignee_id": 4, "template_id": 3, "equipment_id": 17, "assignee_name": "Белов Сергей Игоревич", "equipment_name": "Шаровая мельница МШКМП 120", "planned_end_at": "2026-12-19T09:49:00Z", "planned_minutes": 60, "related_task_id": null, "inventory_number": "MK-0108", "planned_start_at": "2026-12-19T08:49:00Z"}', NULL, NULL, NULL, NULL, NULL, '2430'),
	(592, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:44:36.53126+03', 'b6b64cf2-8450-418f-b0fd-993f86a516e0', NULL, '{"Id": 2, "Version": 2431, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', 'bf2fbc4e-d6b8-4c8e-a96c-35c80db0e20c', '\x6ebc3dba1ecf44e8cd65f6e554454f010ae83547c29a049095411ce619bad987', '2430'),
	(593, NULL, NULL, 2, NULL, 591, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 11:44:36.530723+03', 'b6b64cf2-8450-418f-b0fd-993f86a516e0', NULL, '{"version": 1, "event_at": "2026-12-19T08:44:36.530723Z", "event_key": "v1:maintenance:event:591", "recipient_ids": [4], "source_event_id": 591, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2430'),
	(598, NULL, NULL, 2, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:56:36.850018+03', '0ecdc270-e52b-4858-883c-f83e2669746e', '{"outcome": null, "position": 2, "marked_at": null, "description": "Проверить наличие стука у опорного ролика при вращении барабана.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T08:56:36.850018Z", "assignee_id": 4, "description": "Проверить наличие стука у опорного ролика при вращении барабана.", "explanation": "При вращении барабана подтверждён повторяющийся стук, отмеченный в открытой заявке на диагностику опорного ролика.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2461'),
	(599, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:56:36.85344+03', '0ecdc270-e52b-4858-883c-f83e2669746e', NULL, '{"id": 2, "version": 2462}', NULL, NULL, 'MaintenanceExecution.Mark', '5a54bc4a-b7fb-4855-ae2b-2041b7661fc4', '\x918ac94a6fbbdc86a150bbede3b6a6c112489f421106d7399cb3df408f4496da', '2461'),
	(608, NULL, NULL, 4, NULL, NULL, 'StatusChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:39:37.423334+03', '2c7cac2a-b689-41d5-b4b6-ffbd2ca27dab', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "Cancelled", "started_at": null, "assignee_id": 4, "finished_at": "2026-12-19T09:39:37.423334Z"}', NULL, 'Резервное окно отменено. Повторный осмотр согласуют после поступления контактора по открытой ремонтной заявке.', NULL, NULL, NULL, '2509'),
	(609, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:39:37.425797+03', '2c7cac2a-b689-41d5-b4b6-ffbd2ca27dab', NULL, '{"id": 4, "version": 2510}', NULL, NULL, 'MaintenanceExecution.Cancel', '0ec48672-750b-48f9-8b61-7b9f757dcbe3', '\x609da6c23c952d51de29d5617bd2d9ce1cef5790f7663c7e157f74cb4671aae1', '2509'),
	(610, NULL, NULL, 5, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:03:37.696203+03', 'fe07f7da-0f26-486f-8d94-92a33381e67f', NULL, '{"notes": "Сопоставить наблюдения с журналом контрольной серии. Следы охлаждения проверяются по отдельной заявке.", "title": "Обслуживание стола и зоны шлифования", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступные поверхности стола и защитных элементов."}, {"position": 2, "description": "Сверить индикацию положения стола с журналом контрольного прогона."}, {"position": 3, "description": "Проверить наличие следов охлаждающей жидкости снаружи кожуха."}], "assignee_id": 4, "template_id": 4, "equipment_id": 18, "assignee_name": "Белов Сергей Игоревич", "equipment_name": "Вертикальный шлифовальный станок MKY7840", "planned_end_at": "2026-12-19T11:03:00Z", "planned_minutes": 55, "related_task_id": null, "inventory_number": "MK-0227", "planned_start_at": "2026-12-19T10:08:00Z"}', NULL, NULL, NULL, NULL, NULL, '2524'),
	(611, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:03:37.69676+03', 'fe07f7da-0f26-486f-8d94-92a33381e67f', NULL, '{"Id": 5, "Version": 2525, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', '3b99c378-6c0f-4f88-9a30-c926dd96cac4', '\x0924390b5853c49891eac6f5cbcc0fc04292acdc9da379d59722bd98a2b8bd4d', '2524'),
	(612, NULL, NULL, 5, NULL, 610, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:03:37.696203+03', 'fe07f7da-0f26-486f-8d94-92a33381e67f', NULL, '{"version": 1, "event_at": "2026-12-19T10:03:37.696203Z", "event_key": "v1:maintenance:event:610", "recipient_ids": [4], "source_event_id": 610, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2524'),
	(626, NULL, NULL, 6, NULL, NULL, 'StatusChanged', 6, 'Власов Алексей Петрович', 6, '2026-12-19 13:50:38.999845+03', 'e3732cfd-9870-4c36-b2df-cf0b2c01fcf5', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "InProgress", "started_at": "2026-12-19T10:50:38.999845Z", "assignee_id": 6, "finished_at": null, "acting_reason": null, "assignee_name": "Власов Алексей Петрович", "actual_actor_id": 6, "actual_actor_name": "Власов Алексей Петрович", "difference_reason": null}', '{"actual_id": 6, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2600'),
	(627, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 13:50:39.003965+03', 'e3732cfd-9870-4c36-b2df-cf0b2c01fcf5', NULL, '{"id": 6, "version": 2601}', NULL, NULL, 'MaintenanceExecution.Start', '99c11284-0593-403f-9ff3-3bdd1444cc9f', '\xeefb686e585e6acb20ce8b8947389ed77d2b639cffe1363946ff1b03c0120770', '2600'),
	(628, NULL, NULL, 6, NULL, NULL, 'ChecklistMarked', 6, 'Власов Алексей Петрович', 6, '2026-12-19 13:53:39.102756+03', '8022ef0a-739d-4801-b4c6-ba89c6c25453', '{"outcome": null, "position": 1, "marked_at": null, "description": "Осмотреть видимые крепления оснастки и защитные элементы.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T10:53:39.102756Z", "assignee_id": 6, "description": "Осмотреть видимые крепления оснастки и защитные элементы.", "explanation": "Видимые крепления оснастки и защитные элементы осмотрены.", "marked_by_id": 6, "acting_reason": null, "assignee_name": "Власов Алексей Петрович", "actual_actor_id": 6, "actual_actor_name": "Власов Алексей Петрович", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 6, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2610');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(629, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 13:53:39.105752+03', '8022ef0a-739d-4801-b4c6-ba89c6c25453', NULL, '{"id": 6, "version": 2611}', NULL, NULL, 'MaintenanceExecution.Mark', '702faae3-4ee9-4b4b-8b05-93d787e97b92', '\x94843005b27c251a399ba3eab150ab29d56880cf3404009b859e02bd9930b8fe', '2610'),
	(643, NULL, NULL, 9, NULL, NULL, 'StatusChanged', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 15:13:39.796327+03', '3b67c9e3-0bf4-47cd-b488-1a2faf2e7686', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "Cancelled", "started_at": null, "assignee_id": 6, "finished_at": "2026-12-19T12:13:39.796327Z"}', NULL, 'Переналадка перенесена. Новое время осмотра будет согласовано после утверждения графика выпуска.', NULL, NULL, NULL, '2679'),
	(644, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 15:13:39.79853+03', '3b67c9e3-0bf4-47cd-b488-1a2faf2e7686', NULL, '{"id": 9, "version": 2680}', NULL, NULL, 'MaintenanceExecution.Cancel', '40332c27-3eef-4171-9baf-3dccd434fe3f', '\xa502520714cd56b08a92e03995b9d32e8f5fd2799e48de98ac6d8c6acd168914', '2679'),
	(600, NULL, NULL, 2, NULL, NULL, 'IssueLinked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 11:58:36.956711+03', 'b773bce8-fdbf-4b33-ada0-ad2b1c4a38fd', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T08:56:36.850018Z", "description": "Проверить наличие стука у опорного ролика при вращении барабана.", "explanation": "При вращении барабана подтверждён повторяющийся стук, отмеченный в открытой заявке на диагностику опорного ролика.", "marked_by_id": 4, "repair_request_id": null}', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T08:56:36.850018Z", "assignee_id": 4, "description": "Проверить наличие стука у опорного ролика при вращении барабана.", "explanation": "При вращении барабана подтверждён повторяющийся стук, отмеченный в открытой заявке на диагностику опорного ролика.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": 4}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2471'),
	(601, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 11:58:36.968295+03', 'b773bce8-fdbf-4b33-ada0-ad2b1c4a38fd', NULL, '{"id": 2, "version": 2472}', NULL, NULL, 'MaintenanceExecution.Link', '30796fbc-5d0b-4d50-8d1a-e6111a32fd20', '\x77769f0eb0bf9301fdda12cfbaf1c9b324bf4aa8fb86828f16db0436eddade18', '2471'),
	(602, NULL, NULL, 3, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:21:37.140205+03', '5c06cbb9-c739-4c7b-96f6-38d200caf941', NULL, '{"notes": "Сравнить показания каналов во время выдержки, передать замечания следующей смене.", "title": "Плановая проверка каналов контроля температуры", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступные соединения измерительных каналов."}, {"position": 2, "description": "Сопоставить показания каналов на контрольном интервале выдержки."}, {"position": 3, "description": "Отметить изменение показаний относительно предыдущей записи."}], "assignee_id": 6, "template_id": 2, "equipment_id": 16, "assignee_name": "Власов Алексей Петрович", "equipment_name": "Конвейерная электропечь БЛОК-5М", "planned_end_at": "2026-12-21T07:15:00Z", "planned_minutes": 75, "related_task_id": null, "inventory_number": "MK-0352", "planned_start_at": "2026-12-21T06:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '2485'),
	(603, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:21:37.140744+03', '5c06cbb9-c739-4c7b-96f6-38d200caf941', NULL, '{"Id": 3, "Version": 2486, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', 'ea8f27f0-b1a1-4b10-b60a-728d4683ca54', '\x3b1255404cf1009caf12639da8b30b52967b9b84cffd6a46f59fe48650dda779', '2485'),
	(604, NULL, NULL, 3, NULL, 602, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:21:37.140205+03', '5c06cbb9-c739-4c7b-96f6-38d200caf941', NULL, '{"version": 1, "event_at": "2026-12-19T09:21:37.140205Z", "event_key": "v1:maintenance:event:602", "recipient_ids": [6], "source_event_id": 602, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2485'),
	(605, NULL, NULL, 4, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:37:37.236705+03', '8e82eeef-06c7-4eab-86af-1aa5a0273f6a', NULL, '{"notes": "Резервное окно на случай, если диагностика привода насоса потребует проверки контура.", "title": "Внеплановый осмотр контура охлаждения", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступные соединения контура охлаждения."}], "assignee_id": 4, "template_id": null, "equipment_id": 15, "assignee_name": "Белов Сергей Игоревич", "equipment_name": "Торцешлифовальный полуавтомат МШ273", "planned_end_at": "2026-12-22T08:30:00Z", "planned_minutes": 30, "related_task_id": null, "inventory_number": "MK-0214", "planned_start_at": "2026-12-22T08:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '2497'),
	(606, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:37:37.23724+03', '8e82eeef-06c7-4eab-86af-1aa5a0273f6a', NULL, '{"Id": 4, "Version": 2498, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', '5a5932c3-05e9-47af-ba31-270da4b549d6', '\x7b3ad179392e991aacada15f0e6b3d6fb05ad40c34a377a5dd5983df51382f0a', '2497'),
	(607, NULL, NULL, 4, NULL, 605, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 12:37:37.236705+03', '8e82eeef-06c7-4eab-86af-1aa5a0273f6a', NULL, '{"version": 1, "event_at": "2026-12-19T09:37:37.236705Z", "event_key": "v1:maintenance:event:605", "recipient_ids": [4], "source_event_id": 605, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2497'),
	(613, NULL, NULL, 5, NULL, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 13:09:37.845929+03', '97072485-6cf7-450b-9e2a-337115a2a46b', '{"status": "Scheduled", "started_at": null, "finished_at": null}', '{"status": "InProgress", "started_at": "2026-12-19T10:09:37.845929Z", "assignee_id": 4, "finished_at": null, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2536'),
	(614, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 13:09:37.848135+03', '97072485-6cf7-450b-9e2a-337115a2a46b', NULL, '{"id": 5, "version": 2537}', NULL, NULL, 'MaintenanceExecution.Start', '35441b02-74d2-4f70-b6a4-f792ee247196', '\x5dc58d0880b2b7e333a900e427f3c02c056de1cca387e17e565b743fe5133670', '2536'),
	(615, NULL, NULL, 5, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 13:12:38.054006+03', '059425b2-b901-46e1-b143-76acdd102307', '{"outcome": null, "position": 1, "marked_at": null, "description": "Осмотреть доступные поверхности стола и защитных элементов.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 1, "marked_at": "2026-12-19T10:12:38.054006Z", "assignee_id": 4, "description": "Осмотреть доступные поверхности стола и защитных элементов.", "explanation": "Доступные поверхности и крепления защитных элементов осмотрены.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2546'),
	(617, NULL, NULL, 5, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 13:15:38.147386+03', '2625757c-01cf-4c25-bd0f-9b2f13f7c3e8', '{"outcome": null, "position": 2, "marked_at": null, "description": "Сверить индикацию положения стола с журналом контрольного прогона.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Done", "position": 2, "marked_at": "2026-12-19T10:15:38.147386Z", "assignee_id": 4, "description": "Сверить индикацию положения стола с журналом контрольного прогона.", "explanation": "Индикация положения совпала с записью контрольного прогона.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2555'),
	(618, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 13:15:38.150633+03', '2625757c-01cf-4c25-bd0f-9b2f13f7c3e8', NULL, '{"id": 5, "version": 2556}', NULL, NULL, 'MaintenanceExecution.Mark', '42fc03c6-4fc5-4d03-b986-6a04f014a798', '\xe8dc96ee7920c884fec97e7a76087c3cd8242a2201b5a536c790257a2a77ec1d', '2555'),
	(619, NULL, NULL, 5, NULL, NULL, 'ChecklistMarked', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 13:18:38.239955+03', '2d60c906-56d9-4f5b-90f7-7ac9e540e13a', '{"outcome": null, "position": 3, "marked_at": null, "description": "Проверить наличие следов охлаждающей жидкости снаружи кожуха.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "NotApplicable", "position": 3, "marked_at": "2026-12-19T10:18:38.239955Z", "assignee_id": 4, "description": "Проверить наличие следов охлаждающей жидкости снаружи кожуха.", "explanation": "Станок работал без подачи жидкости. Проверка герметичности выделена в отдельную заявку.", "marked_by_id": 4, "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2564'),
	(620, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 13:18:38.243277+03', '2d60c906-56d9-4f5b-90f7-7ac9e540e13a', NULL, '{"id": 5, "version": 2565}', NULL, NULL, 'MaintenanceExecution.Mark', '0af7e23a-a6b9-485e-94d5-853e1596d0c2', '\xdc2d128e170be097fd39fea984ac5d011e167b2e01f2561bc972a16ddf473293', '2564'),
	(621, NULL, NULL, 5, NULL, NULL, 'StatusChanged', 4, 'Белов Сергей Игоревич', 4, '2026-12-19 13:20:38.463902+03', 'b99a6209-1c34-40c3-9d21-64d7d4f77016', '{"status": "InProgress", "started_at": "2026-12-19T10:09:37.845929Z", "finished_at": null}', '{"status": "Completed", "file_ids": [], "started_at": "2026-12-19T10:09:37.845929Z", "assignee_id": 4, "finished_at": "2026-12-19T10:20:38.463902Z", "acting_reason": null, "assignee_name": "Белов Сергей Игоревич", "actual_actor_id": 4, "completion_notes": "Стол и защитные элементы осмотрены. Проверка контура охлаждения остаётся в работе по отдельной заявке.", "actual_actor_name": "Белов Сергей Игоревич", "difference_reason": null}', '{"actual_id": 4, "actual_name": "Белов Сергей Игоревич", "assigned_id": 4, "acting_reason": null, "assigned_name": "Белов Сергей Игоревич", "difference_reason": null}', NULL, NULL, NULL, NULL, '2573'),
	(622, NULL, NULL, NULL, NULL, NULL, 'Command', 4, 'Белов Сергей Игоревич', NULL, '2026-12-19 13:20:38.466334+03', 'b99a6209-1c34-40c3-9d21-64d7d4f77016', NULL, '{"id": 5, "version": 2574}', NULL, NULL, 'MaintenanceExecution.Complete', 'c060d890-7e87-48bc-bca1-cb5da00b150c', '\xa9d76dc1f626f9752f402b36281366c7b35a2541cbe15e14c9526769833f9998', '2573'),
	(623, NULL, NULL, 6, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:44:38.755248+03', '55b09fbf-2277-44f2-a99c-3c367dcdbdf6', NULL, '{"notes": "Проверить оснастку и сопоставить задержку разрешения цикла с диагностической заявкой.", "title": "Проверка оснастки и сигналов положения", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть видимые крепления оснастки и защитные элементы."}, {"position": 2, "description": "Сопоставить сигналы исходного положения с журналом цикла."}, {"position": 3, "description": "Сверить положение контрольного образца с эталонной отметкой."}], "assignee_id": 6, "template_id": 5, "equipment_id": 19, "assignee_name": "Власов Алексей Петрович", "equipment_name": "Пресс-автомат Grabener GK-180", "planned_end_at": "2026-12-19T11:59:00Z", "planned_minutes": 70, "related_task_id": null, "inventory_number": "MK-0153", "planned_start_at": "2026-12-19T10:49:00Z"}', NULL, NULL, NULL, NULL, NULL, '2588'),
	(624, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:44:38.75569+03', '55b09fbf-2277-44f2-a99c-3c367dcdbdf6', NULL, '{"Id": 6, "Version": 2589, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', 'ae5b5392-3a43-492f-8f3e-c83a924b8fd6', '\x53fedb8d328cf0840faa4d0c36a67ceb5ec1272024ebf225e34cbb7b0f002a42', '2588'),
	(625, NULL, NULL, 6, NULL, 623, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 13:44:38.755248+03', '55b09fbf-2277-44f2-a99c-3c367dcdbdf6', NULL, '{"version": 1, "event_at": "2026-12-19T10:44:38.755248Z", "event_key": "v1:maintenance:event:623", "recipient_ids": [6], "source_event_id": 623, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2588'),
	(671, NULL, 22, NULL, NULL, 552, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.396501+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', NULL, '{"skipped": 1, "version": 1, "inserted": 0, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2775'),
	(672, NULL, 22, NULL, NULL, 553, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.400906+03', 'ddce8f83-bf7e-4006-b253-e733e9adb951', NULL, '{"skipped": 1, "version": 1, "inserted": 0, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2777');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(673, NULL, 22, NULL, NULL, 567, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.406187+03', 'c54e94c7-fd69-4ab2-b474-79bf1707f861', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2779'),
	(674, NULL, NULL, 1, NULL, 580, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.414241+03', '42701a88-6d36-4ece-93a6-29d667cad903', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2781'),
	(675, NULL, NULL, 2, NULL, 593, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.420807+03', 'b6b64cf2-8450-418f-b0fd-993f86a516e0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2783'),
	(676, NULL, NULL, 3, NULL, 604, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.436829+03', '5c06cbb9-c739-4c7b-96f6-38d200caf941', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2785'),
	(677, NULL, NULL, 4, NULL, 607, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.441832+03', '8e82eeef-06c7-4eab-86af-1aa5a0273f6a', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2787'),
	(630, NULL, NULL, 6, NULL, NULL, 'ChecklistMarked', 6, 'Власов Алексей Петрович', 6, '2026-12-19 13:56:39.194039+03', '24366b5d-deec-4720-9a8b-e89a16c5c92e', '{"outcome": null, "position": 2, "marked_at": null, "description": "Сопоставить сигналы исходного положения с журналом цикла.", "explanation": null, "marked_by_id": null, "repair_request_id": null}', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T10:56:39.194039Z", "assignee_id": 6, "description": "Сопоставить сигналы исходного положения с журналом цикла.", "explanation": "На контрольном цикле повторилась задержка подтверждения исходного положения, описанная в открытой заявке.", "marked_by_id": 6, "acting_reason": null, "assignee_name": "Власов Алексей Петрович", "actual_actor_id": 6, "actual_actor_name": "Власов Алексей Петрович", "difference_reason": null, "repair_request_id": null}', '{"actual_id": 6, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2619'),
	(631, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 13:56:39.196915+03', '24366b5d-deec-4720-9a8b-e89a16c5c92e', NULL, '{"id": 6, "version": 2620}', NULL, NULL, 'MaintenanceExecution.Mark', 'ac44e9fc-233d-4b9c-aec7-baf4a3fe5bb3', '\x9a314c42d9dc162cff4a9c65761bb24cefd5cbc8156084243c36d35fc900baa5', '2619'),
	(634, NULL, NULL, 7, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:20:39.444086+03', '83f74a6c-8196-4a90-a3fe-2bca6fbf0f3c', NULL, '{"notes": "Осмотр провести на оснастке, предназначенной для контрольных пластин.", "title": "Плановый осмотр инструмента и прижима раскроя", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть видимую часть режущего элемента и контактную накладку прижима."}, {"position": 2, "description": "Сопоставить кромку контрольного образца с предыдущим образцом."}, {"position": 3, "description": "Записать состояние датчика края на контрольном проходе."}], "assignee_id": 4, "template_id": null, "equipment_id": 20, "assignee_name": "Белов Сергей Игоревич", "equipment_name": "Установка резки сырой керамики", "planned_end_at": "2026-12-23T10:45:00Z", "planned_minutes": 45, "related_task_id": null, "inventory_number": "MK-0124", "planned_start_at": "2026-12-23T10:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '2642'),
	(635, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:20:39.444527+03', '83f74a6c-8196-4a90-a3fe-2bca6fbf0f3c', NULL, '{"Id": 7, "Version": 2643, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', 'addaf970-2337-4bc4-9933-0b04872683b6', '\x9c7ab3184f17b9f5222f7e3be320d0760e0c27f0b42e01902ed86448d9104a28', '2642'),
	(636, NULL, NULL, 7, NULL, 634, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:20:39.444086+03', '83f74a6c-8196-4a90-a3fe-2bca6fbf0f3c', NULL, '{"version": 1, "event_at": "2026-12-19T11:20:39.444086Z", "event_key": "v1:maintenance:event:634", "recipient_ids": [4], "source_event_id": 634, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2642'),
	(637, NULL, NULL, 8, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:37:39.548663+03', '5b7e424d-1822-43c6-8907-8afcb432e038', NULL, '{"notes": "Сохранить наблюдения о состоянии головки и подложки рядом с контрольными образцами ленты.", "title": "Проверка узла подачи и разливочной головки", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть доступный участок разливочной головки на наличие видимых остатков материала."}, {"position": 2, "description": "Сопоставить состояние подложки с внешним видом контрольной ленты."}, {"position": 3, "description": "Сверить запись об уровне в журнале разливки."}], "assignee_id": 5, "template_id": null, "equipment_id": 21, "assignee_name": "Кузнецов Виктор Олегович", "equipment_name": "Установка литья керамической ленты", "planned_end_at": "2026-12-24T08:35:00Z", "planned_minutes": 65, "related_task_id": null, "inventory_number": "MK-0119", "planned_start_at": "2026-12-24T07:30:00Z"}', NULL, NULL, NULL, NULL, NULL, '2654'),
	(638, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:37:39.549204+03', '5b7e424d-1822-43c6-8907-8afcb432e038', NULL, '{"Id": 8, "Version": 2655, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', '2314c82d-c617-4e9d-b55c-c4db7cba7a1a', '\x176ae8f17fdce7a7147282f06eb2b4d285706a3e8a10baf1c814f76e525cb9cc', '2654'),
	(639, NULL, NULL, 8, NULL, 637, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 14:37:39.548663+03', '5b7e424d-1822-43c6-8907-8afcb432e038', NULL, '{"version": 1, "event_at": "2026-12-19T11:37:39.548663Z", "event_key": "v1:maintenance:event:637", "recipient_ids": [5], "source_event_id": 637, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2654'),
	(640, NULL, NULL, 9, NULL, NULL, 'Created', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 15:11:39.710167+03', '4c1e108a-bc63-46b6-a659-4a21075f8716', NULL, '{"notes": "Проверить крепления после перехода на следующую партию заготовок.", "title": "Осмотр пресса после смены оснастки", "status": "Scheduled", "site_id": 1, "checklist": [{"position": 1, "description": "Осмотреть видимые крепления оснастки и защитные элементы."}, {"position": 2, "description": "Сопоставить сигналы исходного положения с журналом цикла."}, {"position": 3, "description": "Сверить положение контрольного образца с эталонной отметкой."}], "assignee_id": 6, "template_id": 5, "equipment_id": 19, "assignee_name": "Власов Алексей Петрович", "equipment_name": "Пресс-автомат Grabener GK-180", "planned_end_at": "2026-12-26T12:50:00Z", "planned_minutes": 50, "related_task_id": null, "inventory_number": "MK-0153", "planned_start_at": "2026-12-26T12:00:00Z"}', NULL, NULL, NULL, NULL, NULL, '2669'),
	(641, NULL, NULL, NULL, NULL, NULL, 'Command', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 15:11:39.710825+03', '4c1e108a-bc63-46b6-a659-4a21075f8716', NULL, '{"Id": 9, "Version": 2670, "RelatedId": null}', NULL, NULL, 'Maintenance.Create', '618cff2c-9e51-4e31-a31f-7f923d74cf07', '\x6751c72b80b0da3895aa9dffe28fd97a366e4da05a03983533ec67b937e931ef', '2669'),
	(642, NULL, NULL, 9, NULL, 640, 'NotificationRequested', 2, 'Лебедев Илья Сергеевич', NULL, '2026-12-19 15:11:39.710167+03', '4c1e108a-bc63-46b6-a659-4a21075f8716', NULL, '{"version": 1, "event_at": "2026-12-19T12:11:39.710167Z", "event_key": "v1:maintenance:event:640", "recipient_ids": [6], "source_event_id": 640, "notification_kind": "MaintenanceAssigned"}', NULL, NULL, NULL, NULL, NULL, '2669'),
	(678, NULL, NULL, 5, NULL, 612, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.446649+03', 'fe07f7da-0f26-486f-8d94-92a33381e67f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2789'),
	(632, NULL, NULL, 6, NULL, NULL, 'IssueLinked', 6, 'Власов Алексей Петрович', 6, '2026-12-19 13:58:39.289873+03', '9128c0b9-cd6d-4cc5-9328-827c59d0e58d', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T10:56:39.194039Z", "description": "Сопоставить сигналы исходного положения с журналом цикла.", "explanation": "На контрольном цикле повторилась задержка подтверждения исходного положения, описанная в открытой заявке.", "marked_by_id": 6, "repair_request_id": null}', '{"outcome": "Issue", "position": 2, "marked_at": "2026-12-19T10:56:39.194039Z", "assignee_id": 6, "description": "Сопоставить сигналы исходного положения с журналом цикла.", "explanation": "На контрольном цикле повторилась задержка подтверждения исходного положения, описанная в открытой заявке.", "marked_by_id": 6, "acting_reason": null, "assignee_name": "Власов Алексей Петрович", "actual_actor_id": 6, "actual_actor_name": "Власов Алексей Петрович", "difference_reason": null, "repair_request_id": 10}', '{"actual_id": 6, "actual_name": "Власов Алексей Петрович", "assigned_id": 6, "acting_reason": null, "assigned_name": "Власов Алексей Петрович", "difference_reason": null}', NULL, NULL, NULL, NULL, '2629'),
	(633, NULL, NULL, NULL, NULL, NULL, 'Command', 6, 'Власов Алексей Петрович', NULL, '2026-12-19 13:58:39.295382+03', '9128c0b9-cd6d-4cc5-9328-827c59d0e58d', NULL, '{"id": 6, "version": 2630}', NULL, NULL, 'MaintenanceExecution.Link', '6477af99-af97-4332-94a0-0f9226793c71', '\xa7e3c2272da173bad66dcb08777b10863ce72d99b6833fbda4e55196bada9a3d', '2629'),
	(645, NULL, 3, NULL, NULL, NULL, 'Comment', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 16:48:40.852338+03', '0a4d86e0-33f2-446a-a576-79eb6f2b2eef', NULL, '{"body": "Пост 1, участок шлифования. В ведомости отмечены место установки станка и ответственный за оборудование."}', NULL, NULL, NULL, NULL, NULL, '2713'),
	(646, NULL, NULL, NULL, NULL, NULL, 'Command', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 16:48:40.885426+03', '0a4d86e0-33f2-446a-a576-79eb6f2b2eef', NULL, '{"id": 3, "event_id": 645}', NULL, NULL, 'RepairComment.Add', 'e2c481c0-dc96-5809-8a16-e4f64b257ed6', '\x73f29dbed1dddda6a28aa563ed54b23dbe3523a5d93d388e810e85149a61b1f9', '2713'),
	(647, NULL, 3, NULL, NULL, 645, 'NotificationRequested', 3, 'Орлов Дмитрий Павлович', NULL, '2026-12-19 16:48:40.852338+03', '0a4d86e0-33f2-446a-a576-79eb6f2b2eef', NULL, '{"version": 1, "event_at": "2026-12-19T13:48:40.852338Z", "event_key": "v1:repair:event:645", "recipient_ids": [2, 5], "source_event_id": 645, "notification_kind": "RepairComment"}', NULL, NULL, NULL, NULL, NULL, '2713'),
	(648, 15, NULL, NULL, NULL, NULL, 'DocumentAdded', 1, 'Соколов Андрей Викторович', NULL, '2026-12-19 16:48:41.170034+03', '22de57ec-4d5e-4b32-a2bc-e6f68c34861c', NULL, '{"state": "Ready", "title": "Ведомость размещения оборудования", "revision": "Редакция 1", "attachment_id": "bca72713-51e6-4aba-85eb-6dc4417ae9c1", "document_kind": "Other"}', NULL, NULL, NULL, NULL, NULL, '2725'),
	(649, NULL, NULL, NULL, NULL, NULL, 'Command', 1, 'Соколов Андрей Викторович', NULL, '2026-12-19 16:48:41.17048+03', '22de57ec-4d5e-4b32-a2bc-e6f68c34861c', NULL, '{"attachments": ["bca72713-51e6-4aba-85eb-6dc4417ae9c1"], "equipment_id": 15}', NULL, NULL, 'UploadEquipmentDocuments', 'b5fa13d1-d923-54a2-8392-b245629d5006', '\xa4b549e20132d6e5d5ad7e9d3fa1f0cb8055029516a0d70cb0c0a8eaa0ebd30d', '2725'),
	(650, NULL, 15, NULL, NULL, 396, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.156569+03', '06454a5a-9df2-454f-b384-f971af9a700f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2732');
INSERT INTO mars.work_events (id, equipment_id, repair_request_id, maintenance_task_id, episode_ordinal, related_event_id, kind, actor_id, actor_name, subject_user_id, occurred_at, correlation_id, previous_values, new_values, details, reason, operation_name, client_key, payload_hash, db_transaction) VALUES
	(651, NULL, 16, NULL, NULL, 435, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.28373+03', 'dbe51657-48c5-42f4-a4c7-d7fbc5dec6b6', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2735'),
	(652, NULL, 16, NULL, NULL, 440, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.290407+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2737'),
	(653, NULL, 16, NULL, NULL, 441, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.295606+03', '591ecca2-9ac1-4b0a-8d39-e6576764088f', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2739'),
	(654, NULL, 16, NULL, NULL, 452, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.303783+03', '3bc0d4fb-0879-4679-9836-e1f78b81e492', NULL, '{"skipped": 0, "version": 1, "inserted": 2, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2741'),
	(655, NULL, 17, NULL, NULL, 455, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.309013+03', 'f92e373c-7a56-480a-8477-e524a4b82abe', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2743'),
	(656, NULL, 17, NULL, NULL, 460, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.314262+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2745'),
	(657, NULL, 17, NULL, NULL, 461, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.319349+03', '83ab5883-28aa-4c64-a7a2-5d5c9c317908', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2747'),
	(658, NULL, 18, NULL, NULL, 475, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.324487+03', 'd99dde07-ba54-4e6e-ac5b-4f5e68edced9', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2749'),
	(659, NULL, 19, NULL, NULL, 478, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.337073+03', '6d603af2-a26d-4ea6-84f2-bc1bcf2414ed', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2751'),
	(660, NULL, 19, NULL, NULL, 483, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.342067+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2753'),
	(661, NULL, 19, NULL, NULL, 484, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.346805+03', '7ae0b3ed-42e7-48b3-a0a4-c35e7e74c904', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2755'),
	(662, NULL, 19, NULL, NULL, 498, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.351582+03', '5e849961-811a-4574-b857-d1e96653e548', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2757'),
	(663, NULL, 20, NULL, NULL, 501, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.356373+03', '864d81da-4c88-4113-854b-b9da181ca51c', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2759'),
	(664, NULL, 20, NULL, NULL, 506, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.361421+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2761'),
	(665, NULL, 20, NULL, NULL, 507, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.36672+03', '3db35fc1-b66f-4fea-bf3d-bd82ee0abd38', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2763'),
	(666, NULL, 21, NULL, NULL, 521, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.371703+03', '1ad39607-5926-449e-87af-30ce0c7123c0', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2765'),
	(667, NULL, 21, NULL, NULL, 526, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.376699+03', '55268701-e319-4caf-afbf-4adcb2db14aa', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2767'),
	(668, NULL, 21, NULL, NULL, 527, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.38176+03', '55268701-e319-4caf-afbf-4adcb2db14aa', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2769'),
	(669, NULL, 21, NULL, NULL, 541, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.387035+03', '5628e202-e5f1-4e70-a65f-94805d85e75b', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2771'),
	(670, NULL, 22, NULL, NULL, 547, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.392266+03', '3ad91cb3-21c9-40cb-93f5-48a49ed532fc', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2773'),
	(682, NULL, NULL, 9, NULL, 642, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.466307+03', '4c1e108a-bc63-46b6-a659-4a21075f8716', NULL, '{"skipped": 0, "version": 1, "inserted": 1, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2797'),
	(683, NULL, 3, NULL, NULL, 647, 'NotificationDispatched', NULL, NULL, NULL, '2026-12-19 16:49:03.472019+03', '0a4d86e0-33f2-446a-a576-79eb6f2b2eef', NULL, '{"skipped": 0, "version": 1, "inserted": 2, "duplicates": 0}', NULL, NULL, NULL, NULL, NULL, '2799');

SELECT pg_catalog.setval('mars.audit_events_id_seq', 1, false);

SELECT pg_catalog.setval('mars.equipment_id_seq', 22, true);

SELECT pg_catalog.setval('mars.equipment_sources_id_seq', 22, true);

SELECT pg_catalog.setval('mars.fault_categories_id_seq', 3, true);

SELECT pg_catalog.setval('mars.maintenance_tasks_id_seq', 9, true);

SELECT pg_catalog.setval('mars.maintenance_templates_id_seq', 5, true);

SELECT pg_catalog.setval('mars.notifications_id_seq', 91, true);

SELECT pg_catalog.setval('mars.repair_requests_id_seq', 22, true);

SELECT pg_catalog.setval('mars.role_claims_id_seq', 1, false);

SELECT pg_catalog.setval('mars.roles_id_seq', 6, false);

SELECT pg_catalog.setval('mars.sites_id_seq', 2, true);

SELECT pg_catalog.setval('mars.user_claims_id_seq', 1, false);

SELECT pg_catalog.setval('mars.users_id_seq', 8, true);

SELECT pg_catalog.setval('mars.work_events_id_seq', 683, true);

ALTER TABLE ONLY mars.equipment_sources
    ADD CONSTRAINT "AK_equipment_sources_equipment_id_id" UNIQUE (equipment_id, id);

ALTER TABLE ONLY mars.__ef_migrations_history
    ADD CONSTRAINT "PK___ef_migrations_history" PRIMARY KEY ("MigrationId");

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "PK_attachments" PRIMARY KEY (id);

ALTER TABLE ONLY mars.audit_events
    ADD CONSTRAINT "PK_audit_events" PRIMARY KEY (id);

ALTER TABLE ONLY mars.equipment
    ADD CONSTRAINT "PK_equipment" PRIMARY KEY (id);

ALTER TABLE ONLY mars.equipment_sources
    ADD CONSTRAINT "PK_equipment_sources" PRIMARY KEY (id);

ALTER TABLE ONLY mars.fault_categories
    ADD CONSTRAINT "PK_fault_categories" PRIMARY KEY (id);

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "PK_maintenance_tasks" PRIMARY KEY (id);

ALTER TABLE ONLY mars.maintenance_templates
    ADD CONSTRAINT "PK_maintenance_templates" PRIMARY KEY (id);

ALTER TABLE ONLY mars.notifications
    ADD CONSTRAINT "PK_notifications" PRIMARY KEY (id);

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "PK_repair_requests" PRIMARY KEY (id);

ALTER TABLE ONLY mars.role_claims
    ADD CONSTRAINT "PK_role_claims" PRIMARY KEY (id);

ALTER TABLE ONLY mars.roles
    ADD CONSTRAINT "PK_roles" PRIMARY KEY (id);

ALTER TABLE ONLY mars.sites
    ADD CONSTRAINT "PK_sites" PRIMARY KEY (id);

ALTER TABLE ONLY mars.user_claims
    ADD CONSTRAINT "PK_user_claims" PRIMARY KEY (id);

ALTER TABLE ONLY mars.user_logins
    ADD CONSTRAINT "PK_user_logins" PRIMARY KEY (login_provider, provider_key);

ALTER TABLE ONLY mars.user_roles
    ADD CONSTRAINT "PK_user_roles" PRIMARY KEY (user_id, role_id);

ALTER TABLE ONLY mars.user_sites
    ADD CONSTRAINT "PK_user_sites" PRIMARY KEY (user_id, site_id);

ALTER TABLE ONLY mars.user_tokens
    ADD CONSTRAINT "PK_user_tokens" PRIMARY KEY (user_id, login_provider, name);

ALTER TABLE ONLY mars.users
    ADD CONSTRAINT "PK_users" PRIMARY KEY (id);

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "PK_work_events" PRIMARY KEY (id);

CREATE INDEX "EmailIndex" ON mars.users USING btree (normalized_email);

CREATE INDEX "IX_attachments_equipment_id_confirmation_source_id" ON mars.attachments USING btree (equipment_id, confirmation_source_id);

CREATE UNIQUE INDEX "IX_attachments_equipment_id_document_kind" ON mars.attachments USING btree (equipment_id, document_kind) WHERE ((replaced_at IS NULL) AND ((document_kind)::text = ANY (ARRAY[('Passport'::character varying)::text, ('Photo'::character varying)::text])));

CREATE UNIQUE INDEX "IX_attachments_equipment_source_id" ON mars.attachments USING btree (equipment_source_id);

CREATE INDEX "IX_attachments_hidden_by_id" ON mars.attachments USING btree (hidden_by_id);

CREATE INDEX "IX_attachments_maintenance_task_id" ON mars.attachments USING btree (maintenance_task_id);

CREATE INDEX "IX_attachments_repair_request_id" ON mars.attachments USING btree (repair_request_id);

CREATE INDEX "IX_attachments_uploaded_at" ON mars.attachments USING btree (uploaded_at) WHERE ((state)::text = 'Temporary'::text);

CREATE INDEX "IX_attachments_uploaded_by_id" ON mars.attachments USING btree (uploaded_by_id);

CREATE INDEX "IX_attachments_work_event_id" ON mars.attachments USING btree (work_event_id);

CREATE INDEX "IX_audit_events_actor_id" ON mars.audit_events USING btree (actor_id);

CREATE INDEX "IX_audit_events_correlation_id" ON mars.audit_events USING btree (correlation_id);

CREATE INDEX "IX_audit_events_object_type_object_id_occurred_at" ON mars.audit_events USING btree (object_type, object_id, occurred_at);

CREATE INDEX "IX_audit_events_occurred_at" ON mars.audit_events USING btree (occurred_at);

CREATE INDEX "IX_equipment_custodian_id" ON mars.equipment USING btree (custodian_id);

CREATE UNIQUE INDEX "IX_equipment_normalized_inventory_number" ON mars.equipment USING btree (normalized_inventory_number) WHERE (normalized_inventory_number IS NOT NULL);

CREATE INDEX "IX_equipment_site_id_is_archived_name_id" ON mars.equipment USING btree (site_id, is_archived, name, id);

CREATE INDEX "IX_equipment_sources_verified_by_id" ON mars.equipment_sources USING btree (verified_by_id);

CREATE UNIQUE INDEX "IX_fault_categories_code" ON mars.fault_categories USING btree (code);

CREATE INDEX "IX_maintenance_tasks_assignee_id_status" ON mars.maintenance_tasks USING btree (assignee_id, status);

CREATE INDEX "IX_maintenance_tasks_created_by_id" ON mars.maintenance_tasks USING btree (created_by_id);

CREATE INDEX "IX_maintenance_tasks_equipment_id_planned_start_at_id" ON mars.maintenance_tasks USING btree (equipment_id, planned_start_at, id);

CREATE INDEX "IX_maintenance_tasks_planned_end_at" ON mars.maintenance_tasks USING btree (planned_end_at) WHERE ((voided_at IS NULL) AND ((status)::text = ANY (ARRAY[('Scheduled'::character varying)::text, ('InProgress'::character varying)::text])));

CREATE INDEX "IX_maintenance_tasks_related_task_id" ON mars.maintenance_tasks USING btree (related_task_id);

CREATE INDEX "IX_maintenance_tasks_site_id_planned_start_at_id" ON mars.maintenance_tasks USING btree (site_id, planned_start_at, id) WHERE (voided_at IS NULL);

CREATE INDEX "IX_maintenance_tasks_template_id" ON mars.maintenance_tasks USING btree (template_id);

CREATE INDEX "IX_maintenance_tasks_voided_by_id" ON mars.maintenance_tasks USING btree (voided_by_id);

CREATE UNIQUE INDEX "IX_maintenance_templates_site_id_name" ON mars.maintenance_templates USING btree (site_id, name);

CREATE INDEX "IX_notifications_maintenance_task_id" ON mars.notifications USING btree (maintenance_task_id);

CREATE INDEX "IX_notifications_recipient_id" ON mars.notifications USING btree (recipient_id) WHERE (read_at IS NULL);

CREATE INDEX "IX_notifications_recipient_id_created_at_id" ON mars.notifications USING btree (recipient_id, created_at, id);

CREATE UNIQUE INDEX "IX_notifications_recipient_id_event_key" ON mars.notifications USING btree (recipient_id, event_key);

CREATE INDEX "IX_notifications_repair_request_id" ON mars.notifications USING btree (repair_request_id);

CREATE INDEX "IX_repair_requests_assignee_id_status" ON mars.repair_requests USING btree (assignee_id, status);

CREATE INDEX "IX_repair_requests_author_id" ON mars.repair_requests USING btree (author_id);

CREATE INDEX "IX_repair_requests_category_confirmed_by_id" ON mars.repair_requests USING btree (category_confirmed_by_id);

CREATE INDEX "IX_repair_requests_created_at_id" ON mars.repair_requests USING btree (created_at, id);

CREATE INDEX "IX_repair_requests_deadline_at" ON mars.repair_requests USING btree (deadline_at) WHERE ((status)::text = ANY (ARRAY[('New'::character varying)::text, ('InProgress'::character varying)::text, ('Waiting'::character varying)::text]));

CREATE INDEX "IX_repair_requests_equipment_id_fault_category_id_status" ON mars.repair_requests USING btree (equipment_id, fault_category_id, status);

CREATE INDEX "IX_repair_requests_equipment_id_status_created_at_id" ON mars.repair_requests USING btree (equipment_id, status, created_at, id);

CREATE INDEX "IX_repair_requests_fault_category_id" ON mars.repair_requests USING btree (fault_category_id);

CREATE UNIQUE INDEX "IX_repair_requests_number" ON mars.repair_requests USING btree (number);

CREATE INDEX "IX_repair_requests_related_request_id" ON mars.repair_requests USING btree (related_request_id);

CREATE INDEX "IX_repair_requests_site_id_status_created_at_id" ON mars.repair_requests USING btree (site_id, status, created_at, id);

CREATE INDEX "IX_role_claims_role_id" ON mars.role_claims USING btree (role_id);

CREATE UNIQUE INDEX "IX_sites_code" ON mars.sites USING btree (code);

CREATE INDEX "IX_user_claims_user_id" ON mars.user_claims USING btree (user_id);

CREATE INDEX "IX_user_logins_user_id" ON mars.user_logins USING btree (user_id);

CREATE INDEX "IX_user_roles_role_id" ON mars.user_roles USING btree (role_id);

CREATE UNIQUE INDEX "IX_user_roles_user_id" ON mars.user_roles USING btree (user_id);

CREATE INDEX "IX_user_sites_site_id" ON mars.user_sites USING btree (site_id);

CREATE UNIQUE INDEX "IX_work_events_actor_id_operation_name_client_key" ON mars.work_events USING btree (actor_id, operation_name, client_key) WHERE ((kind)::text = 'Command'::text);

CREATE INDEX "IX_work_events_equipment_id_occurred_at_id" ON mars.work_events USING btree (equipment_id, occurred_at, id);

CREATE INDEX "IX_work_events_maintenance_task_id_occurred_at_id" ON mars.work_events USING btree (maintenance_task_id, occurred_at, id);

CREATE INDEX "IX_work_events_occurred_at" ON mars.work_events USING btree (occurred_at) WHERE ((kind)::text = 'Command'::text);

CREATE UNIQUE INDEX "IX_work_events_related_event_id" ON mars.work_events USING btree (related_event_id) WHERE ((kind)::text = 'WaitingFinished'::text);

CREATE UNIQUE INDEX "IX_work_events_repair_request_id" ON mars.work_events USING btree (repair_request_id) WHERE (((kind)::text = 'Created'::text) AND (repair_request_id IS NOT NULL));

CREATE UNIQUE INDEX "IX_work_events_repair_request_id_episode_ordinal_kind" ON mars.work_events USING btree (repair_request_id, episode_ordinal, kind) WHERE ((kind)::text = ANY (ARRAY[('EpisodeStarted'::character varying)::text, ('EpisodeFinished'::character varying)::text, ('ResultSubmitted'::character varying)::text, ('Acceptance'::character varying)::text]));

CREATE UNIQUE INDEX "IX_work_events_repair_request_id_episode_ordinal_subject_user_~" ON mars.work_events USING btree (repair_request_id, episode_ordinal, subject_user_id) WHERE ((kind)::text = 'Participant'::text);

CREATE INDEX "IX_work_events_repair_request_id_occurred_at_id" ON mars.work_events USING btree (repair_request_id, occurred_at, id);

CREATE INDEX "IX_work_events_subject_user_id" ON mars.work_events USING btree (subject_user_id);

CREATE UNIQUE INDEX "RoleNameIndex" ON mars.roles USING btree (normalized_name);

CREATE UNIQUE INDEX "UserNameIndex" ON mars.users USING btree (normalized_user_name);

CREATE CONSTRAINT TRIGGER active_user_assignments AFTER UPDATE OF is_active ON mars.users DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN ((old.is_active IS DISTINCT FROM new.is_active)) EXECUTE FUNCTION mars.assert_user_work();

CREATE TRIGGER attachment_write BEFORE INSERT OR DELETE OR UPDATE ON mars.attachments FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_attachment();

CREATE TRIGGER audit_events_append_only BEFORE UPDATE ON mars.audit_events FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE CONSTRAINT TRIGGER comment_content AFTER INSERT ON mars.work_events DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (((new.kind)::text = 'Comment'::text)) EXECUTE FUNCTION mars.assert_compact_content();

CREATE TRIGGER equipment_change BEFORE INSERT OR UPDATE ON mars.equipment FOR EACH ROW EXECUTE FUNCTION mars.check_equipment_change();

CREATE CONSTRAINT TRIGGER equipment_change_history AFTER UPDATE ON mars.equipment DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();

CREATE CONSTRAINT TRIGGER equipment_evidence AFTER INSERT OR UPDATE ON mars.equipment DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_equipment_evidence();

CREATE TRIGGER equipment_sources_append_only BEFORE DELETE OR UPDATE ON mars.equipment_sources FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE CONSTRAINT TRIGGER maintenance_change_history AFTER UPDATE ON mars.maintenance_tasks DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();

CREATE TRIGGER maintenance_task_change BEFORE INSERT OR UPDATE ON mars.maintenance_tasks FOR EACH ROW EXECUTE FUNCTION mars.check_maintenance_change();

CREATE TRIGGER maintenance_task_checklist BEFORE INSERT OR UPDATE ON mars.maintenance_tasks FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_checklist();

CREATE TRIGGER maintenance_task_retain BEFORE DELETE ON mars.maintenance_tasks FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER maintenance_template_checklist BEFORE INSERT OR UPDATE OF checklist ON mars.maintenance_templates FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_checklist();

CREATE TRIGGER repair_assigned_participant AFTER UPDATE OF assignee_id ON mars.repair_requests FOR EACH ROW EXECUTE FUNCTION mars.record_compact_participants();

CREATE CONSTRAINT TRIGGER repair_change_history AFTER UPDATE ON mars.repair_requests DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();

CREATE TRIGGER repair_deadline_history AFTER UPDATE ON mars.repair_requests FOR EACH ROW EXECUTE FUNCTION mars.record_compact_deadline();

CREATE TRIGGER repair_episode_participants AFTER INSERT ON mars.work_events FOR EACH ROW WHEN (((new.kind)::text = 'EpisodeStarted'::text)) EXECUTE FUNCTION mars.record_compact_participants();

CREATE CONSTRAINT TRIGGER repair_event_consistency AFTER INSERT ON mars.work_events DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (((new.repair_request_id IS NOT NULL) AND ((new.kind)::text = ANY (ARRAY[('EpisodeStarted'::character varying)::text, ('EpisodeFinished'::character varying)::text, ('WaitingStarted'::character varying)::text, ('WaitingFinished'::character varying)::text, ('ResultSubmitted'::character varying)::text, ('Acceptance'::character varying)::text])))) EXECUTE FUNCTION mars.assert_compact_repair();

CREATE TRIGGER repair_request_change BEFORE INSERT OR UPDATE ON mars.repair_requests FOR EACH ROW EXECUTE FUNCTION mars.check_request_change();

CREATE CONSTRAINT TRIGGER repair_request_consistency AFTER INSERT OR UPDATE ON mars.repair_requests DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_compact_repair();

CREATE CONSTRAINT TRIGGER role_change_assignments AFTER DELETE ON mars.user_roles DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_user_work();

CREATE TRIGGER roles_fixed BEFORE DELETE OR UPDATE ON mars.roles FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE CONSTRAINT TRIGGER site_change_assignments AFTER DELETE ON mars.user_sites DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_user_work();

CREATE TRIGGER site_deactivation BEFORE UPDATE OF is_active ON mars.sites FOR EACH ROW EXECUTE FUNCTION mars.guard_site_deactivation();

CREATE CONSTRAINT TRIGGER source_evidence_file AFTER INSERT ON mars.equipment_sources DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_compact_content();

CREATE TRIGGER source_verification_time BEFORE INSERT ON mars.equipment_sources FOR EACH ROW EXECUTE FUNCTION mars.guard_source_verification_time();

CREATE TRIGGER user_role_lock BEFORE INSERT OR DELETE OR UPDATE ON mars.user_roles FOR EACH ROW EXECUTE FUNCTION mars.guard_user_scope_change();

CREATE TRIGGER user_site_lock BEFORE INSERT OR DELETE OR UPDATE ON mars.user_sites FOR EACH ROW EXECUTE FUNCTION mars.guard_user_scope_change();

CREATE TRIGGER users_retain_history BEFORE DELETE ON mars.users FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER work_event_write BEFORE INSERT OR DELETE OR UPDATE ON mars.work_events FOR EACH ROW EXECUTE FUNCTION mars.guard_work_event();

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_equipment_equipment_id" FOREIGN KEY (equipment_id) REFERENCES mars.equipment(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_equipment_sources_equipment_id_confirmation_sou~" FOREIGN KEY (equipment_id, confirmation_source_id) REFERENCES mars.equipment_sources(equipment_id, id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_equipment_sources_equipment_source_id" FOREIGN KEY (equipment_source_id) REFERENCES mars.equipment_sources(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_maintenance_tasks_maintenance_task_id" FOREIGN KEY (maintenance_task_id) REFERENCES mars.maintenance_tasks(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_repair_requests_repair_request_id" FOREIGN KEY (repair_request_id) REFERENCES mars.repair_requests(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_users_hidden_by_id" FOREIGN KEY (hidden_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_users_uploaded_by_id" FOREIGN KEY (uploaded_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.attachments
    ADD CONSTRAINT "FK_attachments_work_events_work_event_id" FOREIGN KEY (work_event_id) REFERENCES mars.work_events(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.audit_events
    ADD CONSTRAINT "FK_audit_events_users_actor_id" FOREIGN KEY (actor_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.equipment
    ADD CONSTRAINT "FK_equipment_sites_site_id" FOREIGN KEY (site_id) REFERENCES mars.sites(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.equipment_sources
    ADD CONSTRAINT "FK_equipment_sources_equipment_equipment_id" FOREIGN KEY (equipment_id) REFERENCES mars.equipment(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.equipment_sources
    ADD CONSTRAINT "FK_equipment_sources_users_verified_by_id" FOREIGN KEY (verified_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.equipment
    ADD CONSTRAINT "FK_equipment_users_custodian_id" FOREIGN KEY (custodian_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_equipment_equipment_id" FOREIGN KEY (equipment_id) REFERENCES mars.equipment(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_maintenance_tasks_related_task_id" FOREIGN KEY (related_task_id) REFERENCES mars.maintenance_tasks(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_maintenance_templates_template_id" FOREIGN KEY (template_id) REFERENCES mars.maintenance_templates(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_sites_site_id" FOREIGN KEY (site_id) REFERENCES mars.sites(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_users_assignee_id" FOREIGN KEY (assignee_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_users_created_by_id" FOREIGN KEY (created_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_tasks
    ADD CONSTRAINT "FK_maintenance_tasks_users_voided_by_id" FOREIGN KEY (voided_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.maintenance_templates
    ADD CONSTRAINT "FK_maintenance_templates_sites_site_id" FOREIGN KEY (site_id) REFERENCES mars.sites(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.notifications
    ADD CONSTRAINT "FK_notifications_maintenance_tasks_maintenance_task_id" FOREIGN KEY (maintenance_task_id) REFERENCES mars.maintenance_tasks(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.notifications
    ADD CONSTRAINT "FK_notifications_repair_requests_repair_request_id" FOREIGN KEY (repair_request_id) REFERENCES mars.repair_requests(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.notifications
    ADD CONSTRAINT "FK_notifications_users_recipient_id" FOREIGN KEY (recipient_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_equipment_equipment_id" FOREIGN KEY (equipment_id) REFERENCES mars.equipment(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_fault_categories_fault_category_id" FOREIGN KEY (fault_category_id) REFERENCES mars.fault_categories(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_repair_requests_related_request_id" FOREIGN KEY (related_request_id) REFERENCES mars.repair_requests(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_sites_site_id" FOREIGN KEY (site_id) REFERENCES mars.sites(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_users_assignee_id" FOREIGN KEY (assignee_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_users_author_id" FOREIGN KEY (author_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.repair_requests
    ADD CONSTRAINT "FK_repair_requests_users_category_confirmed_by_id" FOREIGN KEY (category_confirmed_by_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.role_claims
    ADD CONSTRAINT "FK_role_claims_roles_role_id" FOREIGN KEY (role_id) REFERENCES mars.roles(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_claims
    ADD CONSTRAINT "FK_user_claims_users_user_id" FOREIGN KEY (user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_logins
    ADD CONSTRAINT "FK_user_logins_users_user_id" FOREIGN KEY (user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_roles
    ADD CONSTRAINT "FK_user_roles_roles_role_id" FOREIGN KEY (role_id) REFERENCES mars.roles(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_roles
    ADD CONSTRAINT "FK_user_roles_users_user_id" FOREIGN KEY (user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_sites
    ADD CONSTRAINT "FK_user_sites_sites_site_id" FOREIGN KEY (site_id) REFERENCES mars.sites(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_sites
    ADD CONSTRAINT "FK_user_sites_users_user_id" FOREIGN KEY (user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.user_tokens
    ADD CONSTRAINT "FK_user_tokens_users_user_id" FOREIGN KEY (user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_equipment_equipment_id" FOREIGN KEY (equipment_id) REFERENCES mars.equipment(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_maintenance_tasks_maintenance_task_id" FOREIGN KEY (maintenance_task_id) REFERENCES mars.maintenance_tasks(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_repair_requests_repair_request_id" FOREIGN KEY (repair_request_id) REFERENCES mars.repair_requests(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_users_actor_id" FOREIGN KEY (actor_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_users_subject_user_id" FOREIGN KEY (subject_user_id) REFERENCES mars.users(id) ON DELETE RESTRICT;

ALTER TABLE ONLY mars.work_events
    ADD CONSTRAINT "FK_work_events_work_events_related_event_id" FOREIGN KEY (related_event_id) REFERENCES mars.work_events(id) ON DELETE RESTRICT;

REVOKE ALL ON DATABASE mars_presentation FROM PUBLIC;
GRANT CONNECT ON DATABASE mars_presentation TO mars_presentation_web;
GRANT USAGE ON SCHEMA mars TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.attachments TO mars_presentation_web;
GRANT UPDATE(state) ON TABLE mars.attachments TO mars_presentation_web;
GRANT UPDATE(hidden_by_id) ON TABLE mars.attachments TO mars_presentation_web;
GRANT UPDATE(hidden_at) ON TABLE mars.attachments TO mars_presentation_web;
GRANT UPDATE(hidden_reason) ON TABLE mars.attachments TO mars_presentation_web;
GRANT UPDATE(replaced_at) ON TABLE mars.attachments TO mars_presentation_web;
GRANT INSERT ON TABLE mars.audit_events TO mars_presentation_web;
GRANT SELECT(id) ON TABLE mars.audit_events TO mars_presentation_web;
GRANT SELECT(correlation_id) ON TABLE mars.audit_events TO mars_presentation_web;
GRANT SELECT(occurred_at) ON TABLE mars.audit_events TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.audit_events_id_seq TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.equipment TO mars_presentation_web;
GRANT SELECT(id) ON TABLE mars.equipment TO mars_presentation_web;
GRANT SELECT(name),UPDATE(name) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(inventory_number) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(model) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(serial_number) ON TABLE mars.equipment TO mars_presentation_web;
GRANT SELECT(site_id),UPDATE(site_id) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(location) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(custodian_id) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(commissioned_on) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(condition) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(condition_notes) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(notes) ON TABLE mars.equipment TO mars_presentation_web;
GRANT SELECT(is_archived),UPDATE(is_archived) ON TABLE mars.equipment TO mars_presentation_web;
GRANT UPDATE(mode) ON TABLE mars.equipment TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.equipment_id_seq TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.equipment_sources TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.equipment_sources_id_seq TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.fault_categories TO mars_presentation_web;
GRANT UPDATE(name) ON TABLE mars.fault_categories TO mars_presentation_web;
GRANT UPDATE(is_active) ON TABLE mars.fault_categories TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.fault_categories_id_seq TO mars_presentation_web;
GRANT SELECT ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(xmin) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(equipment_id),INSERT(equipment_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(site_id),INSERT(site_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(template_id),UPDATE(template_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(related_task_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(title),INSERT(title),UPDATE(title) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(status),INSERT(status),UPDATE(status) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(planned_start_at),UPDATE(planned_start_at) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(planned_minutes),UPDATE(planned_minutes) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(planned_end_at) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(created_by_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(created_at) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(assignee_id),INSERT(assignee_id),UPDATE(assignee_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(notes),UPDATE(notes) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(completion_notes),UPDATE(completion_notes) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT SELECT(voided_at),INSERT(voided_at),UPDATE(voided_at) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(voided_by_id),UPDATE(voided_by_id) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(void_reason),UPDATE(void_reason) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT INSERT(checklist),UPDATE(checklist) ON TABLE mars.maintenance_tasks TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.maintenance_tasks_id_seq TO mars_presentation_web;
GRANT SELECT ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT INSERT(site_id) ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT INSERT(name),UPDATE(name) ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT INSERT(equipment_type),UPDATE(equipment_type) ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT INSERT(is_active),UPDATE(is_active) ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT INSERT(checklist),UPDATE(checklist) ON TABLE mars.maintenance_templates TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.maintenance_templates_id_seq TO mars_presentation_web;
GRANT SELECT ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(recipient_id) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(message) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(created_at) ON TABLE mars.notifications TO mars_presentation_web;
GRANT UPDATE(read_at) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(event_key) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(kind) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(maintenance_task_id) ON TABLE mars.notifications TO mars_presentation_web;
GRANT INSERT(repair_request_id) ON TABLE mars.notifications TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.notifications_id_seq TO mars_presentation_web;
GRANT SELECT(xmin) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(number) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(equipment_id),INSERT(equipment_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(site_id),INSERT(site_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(equipment_name),INSERT(equipment_name) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(inventory_number),INSERT(inventory_number) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(author_id),INSERT(author_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(subject),INSERT(subject),UPDATE(subject) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(description),INSERT(description),UPDATE(description) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(priority),INSERT(priority),UPDATE(priority) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(status),UPDATE(status) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(fault_category_id),INSERT(fault_category_id),UPDATE(fault_category_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(category_confirmed_by_id),UPDATE(category_confirmed_by_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(category_notes),UPDATE(category_notes) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(assignee_id),UPDATE(assignee_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(deadline_at),UPDATE(deadline_at) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(deadline_revision) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(related_request_id),INSERT(related_request_id) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(distinct_fault_reason),INSERT(distinct_fault_reason) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(reopen_count) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT SELECT(created_at),INSERT(created_at) ON TABLE mars.repair_requests TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.repair_requests_id_seq TO mars_presentation_web;
GRANT SELECT ON TABLE mars.roles TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.sites TO mars_presentation_web;
GRANT UPDATE(code) ON TABLE mars.sites TO mars_presentation_web;
GRANT UPDATE(name) ON TABLE mars.sites TO mars_presentation_web;
GRANT UPDATE(is_active) ON TABLE mars.sites TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.sites_id_seq TO mars_presentation_web;
GRANT SELECT,INSERT,DELETE ON TABLE mars.user_roles TO mars_presentation_web;
GRANT SELECT,INSERT,DELETE ON TABLE mars.user_sites TO mars_presentation_web;
GRANT SELECT,INSERT,DELETE,UPDATE ON TABLE mars.user_tokens TO mars_presentation_web;
GRANT SELECT,INSERT,UPDATE ON TABLE mars.users TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.users_id_seq TO mars_presentation_web;
GRANT SELECT,INSERT ON TABLE mars.work_events TO mars_presentation_web;
GRANT USAGE ON SEQUENCE mars.work_events_id_seq TO mars_presentation_web;
