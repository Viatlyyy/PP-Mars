CREATE FUNCTION mars.check_maintenance_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER maintenance_task_change BEFORE INSERT OR UPDATE ON mars.maintenance_tasks
FOR EACH ROW EXECUTE FUNCTION mars.check_maintenance_change();

CREATE TRIGGER maintenance_task_retain BEFORE DELETE ON mars.maintenance_tasks
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.check_maintenance_issue(issue_id bigint, machine_id bigint, started timestamptz)
RETURNS void LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    issue repair_requests%ROWTYPE;
BEGIN
    SELECT * INTO issue FROM repair_requests WHERE id = issue_id FOR SHARE;
    IF NOT FOUND OR issue.equipment_id <> machine_id
        OR issue.status = 'Cancelled'
        OR (issue.status IN ('Completed', 'Closed') AND NOT EXISTS (
            SELECT FROM repair_results result
            WHERE result.episode_id = (SELECT id FROM repair_episodes WHERE request_id = issue.id ORDER BY ordinal DESC LIMIT 1)
                AND result.submitted_at >= started)) THEN
        RAISE EXCEPTION 'Checklist issue needs a valid repair request for the same equipment' USING ERRCODE = '23514';
    END IF;
END
$$;

CREATE FUNCTION mars.guard_maintenance_item() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    task maintenance_tasks%ROWTYPE;
BEGIN
    IF TG_OP = 'DELETE' THEN
        SELECT * INTO task FROM maintenance_tasks WHERE id = OLD.task_id FOR UPDATE;
        IF task.status <> 'Scheduled' OR task.voided_at IS NOT NULL THEN
            RAISE EXCEPTION 'Maintenance checklist cannot be removed after it starts' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;

    IF TG_OP = 'UPDATE' AND ROW(NEW.id, NEW.task_id) IS DISTINCT FROM ROW(OLD.id, OLD.task_id) THEN
        RAISE EXCEPTION 'Checklist items cannot be moved to another task' USING ERRCODE = '23514';
    END IF;
    SELECT * INTO task FROM maintenance_tasks WHERE id = NEW.task_id FOR UPDATE;
    IF task.voided_at IS NOT NULL OR task.status IN ('Completed', 'Cancelled') THEN
        RAISE EXCEPTION 'Finished or voided checklist is immutable' USING ERRCODE = '23514';
    END IF;
    IF task.status = 'Scheduled' AND NEW.outcome IS NOT NULL THEN
        RAISE EXCEPTION 'Checklist items can only be marked during work' USING ERRCODE = '23514';
    END IF;
    IF task.status = 'InProgress' THEN
        IF TG_OP = 'INSERT' OR ROW(NEW.position, NEW.description) IS DISTINCT FROM ROW(OLD.position, OLD.description)
            OR NEW.marked_at < task.started_at THEN
            RAISE EXCEPTION 'Running maintenance preserves its checklist and start time' USING ERRCODE = '23514';
        END IF;
        IF NEW.repair_request_id IS NOT NULL THEN
            PERFORM mars.check_maintenance_issue(NEW.repair_request_id, task.equipment_id, task.started_at);
        END IF;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER maintenance_item_change BEFORE INSERT OR UPDATE OR DELETE ON mars.maintenance_items
FOR EACH ROW EXECUTE FUNCTION mars.guard_maintenance_item();

CREATE FUNCTION mars.assert_maintenance_consistency() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    task maintenance_tasks%ROWTYPE;
    task_key bigint;
    issue_id bigint;
BEGIN
    IF TG_TABLE_NAME = 'maintenance_tasks' THEN
        task_key := NEW.id;
    ELSE
        task_key := OLD.task_id;
    END IF;
    SELECT * INTO task FROM maintenance_tasks WHERE id = task_key FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;

    IF NOT EXISTS (SELECT FROM maintenance_items WHERE task_id = task_key) THEN
        RAISE EXCEPTION 'Maintenance requires at least one checklist item' USING ERRCODE = '23514';
    END IF;
    IF TG_TABLE_NAME = 'maintenance_tasks' AND TG_OP = 'UPDATE' THEN
        IF NEW.status = 'Completed' AND OLD.status <> 'Completed' THEN
            IF EXISTS (SELECT FROM maintenance_items WHERE task_id = task_key
                AND (outcome IS NULL OR marked_at > task.finished_at OR (outcome = 'Issue' AND repair_request_id IS NULL))) THEN
                RAISE EXCEPTION 'Maintenance completion requires all items marked and all issues linked to repairs'
                    USING ERRCODE = '23514';
            END IF;
            FOR issue_id IN SELECT DISTINCT repair_request_id FROM maintenance_items
                WHERE task_id = task_key AND outcome = 'Issue' ORDER BY repair_request_id
            LOOP
                PERFORM mars.check_maintenance_issue(issue_id, task.equipment_id, task.started_at);
            END LOOP;
        END IF;
    END IF;
    RETURN NULL;
END
$$;

CREATE CONSTRAINT TRIGGER maintenance_task_consistency AFTER INSERT OR UPDATE ON mars.maintenance_tasks
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_maintenance_consistency();

CREATE CONSTRAINT TRIGGER maintenance_checklist_nonempty AFTER DELETE ON mars.maintenance_items
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_maintenance_consistency();

CREATE TRIGGER maintenance_event_append_only BEFORE UPDATE OR DELETE ON mars.maintenance_events
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();
