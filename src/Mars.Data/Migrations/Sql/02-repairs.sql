CREATE FUNCTION mars.check_request_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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
                SELECT FROM repair_results r
                JOIN acceptances a ON a.result_id = r.id
                WHERE r.episode_id = (SELECT id FROM repair_episodes WHERE request_id = OLD.id ORDER BY ordinal DESC LIMIT 1)
                    AND a.decision = CASE WHEN NEW.status = 'Closed' THEN 'Accepted' ELSE 'Returned' END) THEN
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

CREATE TRIGGER repair_request_change BEFORE INSERT OR UPDATE ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.check_request_change();

CREATE FUNCTION mars.record_request_deadline() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF NEW.deadline_at IS DISTINCT FROM OLD.deadline_at
        OR (OLD.status IN ('New', 'InProgress', 'Waiting') AND NEW.status IN ('Completed', 'Closed', 'Cancelled')) THEN
        UPDATE request_deadlines SET ended_at = statement_timestamp()
            WHERE request_id = OLD.id AND revision = OLD.deadline_revision AND ended_at IS NULL;
    END IF;
    IF NEW.deadline_at IS NOT NULL AND NEW.deadline_at IS DISTINCT FROM OLD.deadline_at THEN
        INSERT INTO request_deadlines (request_id, revision, due_at)
            VALUES (NEW.id, NEW.deadline_revision, NEW.deadline_at);
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER repair_deadline_history AFTER UPDATE ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.record_request_deadline();

CREATE FUNCTION mars.guard_deadline_history() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Deadline history cannot be deleted' USING ERRCODE = '23514';
    END IF;
    IF OLD.ended_at IS NOT NULL OR NEW.ended_at IS NULL OR
        ROW(NEW.request_id, NEW.revision, NEW.due_at, NEW.effective_at)
        IS DISTINCT FROM ROW(OLD.request_id, OLD.revision, OLD.due_at, OLD.effective_at) THEN
        RAISE EXCEPTION 'A historic deadline may only be marked as superseded once' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER request_deadlines_preserve_history BEFORE UPDATE OR DELETE ON mars.request_deadlines
FOR EACH ROW EXECUTE FUNCTION mars.guard_deadline_history();

CREATE FUNCTION mars.guard_repair_episode() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    request repair_requests%ROWTYPE;
    previous repair_episodes%ROWTYPE;
    next_ordinal integer;
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Repair episodes cannot be deleted' USING ERRCODE = '23514';
    END IF;

    SELECT * INTO request FROM repair_requests WHERE id = NEW.request_id FOR UPDATE;
    IF TG_OP = 'INSERT' THEN
        SELECT * INTO previous FROM repair_episodes WHERE request_id = NEW.request_id ORDER BY ordinal DESC LIMIT 1;
        next_ordinal := coalesce(previous.ordinal, 0) + 1;
        IF NEW.ordinal <> next_ordinal OR NEW.started_at < request.created_at
            OR NEW.started_at < previous.ended_at OR NEW.ended_at IS NOT NULL OR request.status NOT IN ('New', 'InProgress') OR request.assignee_id IS NULL THEN
            RAISE EXCEPTION 'Invalid start of a repair episode' USING ERRCODE = '23514';
        END IF;
        PERFORM mars.assert_eligible_assignee(NEW.actual_assignee_id, request.site_id);
    ELSE
        IF OLD.ended_at IS NOT NULL OR ROW(NEW.id, NEW.request_id, NEW.ordinal, NEW.started_at)
            IS DISTINCT FROM ROW(OLD.id, OLD.request_id, OLD.ordinal, OLD.started_at) THEN
            RAISE EXCEPTION 'Past repair episode data is immutable' USING ERRCODE = '23514';
        END IF;
        IF NEW.actual_assignee_id IS DISTINCT FROM OLD.actual_assignee_id THEN
            PERFORM mars.assert_eligible_assignee(NEW.actual_assignee_id, request.site_id);
        END IF;
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER repair_episode_write BEFORE INSERT OR UPDATE OR DELETE ON mars.repair_episodes
FOR EACH ROW EXECUTE FUNCTION mars.guard_repair_episode();

CREATE FUNCTION mars.record_episode_participants() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF TG_TABLE_NAME = 'repair_episodes' THEN
        INSERT INTO episode_participants (episode_id, user_id, basis)
            SELECT NEW.id, assignee_id, 'Assigned' FROM repair_requests WHERE id = NEW.request_id
            ON CONFLICT DO NOTHING;
        INSERT INTO episode_participants (episode_id, user_id, basis)
            VALUES (NEW.id, NEW.actual_assignee_id, 'ActualAssignee') ON CONFLICT DO NOTHING;
    ELSIF NEW.assignee_id IS DISTINCT FROM OLD.assignee_id AND NEW.assignee_id IS NOT NULL THEN
        INSERT INTO episode_participants (episode_id, user_id, basis)
            SELECT id, NEW.assignee_id, 'Assigned' FROM repair_episodes
            WHERE request_id = NEW.id AND ended_at IS NULL ON CONFLICT DO NOTHING;
    END IF;
    RETURN NULL;
END
$$;

CREATE TRIGGER repair_episode_participants AFTER INSERT OR UPDATE OF actual_assignee_id ON mars.repair_episodes
FOR EACH ROW EXECUTE FUNCTION mars.record_episode_participants();

CREATE TRIGGER repair_assigned_participant AFTER UPDATE OF assignee_id ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.record_episode_participants();

CREATE FUNCTION mars.guard_episode_participant() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    PERFORM r.id FROM repair_requests r JOIN repair_episodes e ON e.request_id = r.id
        WHERE e.id = NEW.episode_id FOR UPDATE OF r;
    IF EXISTS (SELECT FROM acceptances a JOIN repair_results result ON a.result_id = result.id
        WHERE result.episode_id = NEW.episode_id) THEN
        RAISE EXCEPTION 'An accepted or returned episode cannot gain participants' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER episode_participant_insert BEFORE INSERT ON mars.episode_participants
FOR EACH ROW EXECUTE FUNCTION mars.guard_episode_participant();

CREATE TRIGGER episode_participants_append_only BEFORE UPDATE OR DELETE ON mars.episode_participants
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.guard_waiting_interval() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    episode repair_episodes%ROWTYPE;
BEGIN
    IF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Waiting history cannot be deleted' USING ERRCODE = '23514';
    END IF;
    SELECT * INTO episode FROM repair_episodes WHERE id = NEW.episode_id FOR UPDATE;
    IF TG_OP = 'UPDATE' THEN
        IF OLD.ended_at IS NOT NULL OR NEW.ended_at IS NULL OR ROW(NEW.id, NEW.episode_id, NEW.started_at, NEW.reason, NEW.explanation)
            IS DISTINCT FROM ROW(OLD.id, OLD.episode_id, OLD.started_at, OLD.reason, OLD.explanation) THEN
            RAISE EXCEPTION 'Waiting intervals can only be closed once' USING ERRCODE = '23514';
        END IF;
    ELSIF episode.ended_at IS NOT NULL OR NEW.started_at < episode.started_at OR NEW.ended_at IS NOT NULL
        OR EXISTS (SELECT FROM waiting_intervals WHERE episode_id = episode.id AND ended_at > NEW.started_at) THEN
        RAISE EXCEPTION 'Waiting must start within an open repair episode' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER repair_waiting_write BEFORE INSERT OR UPDATE OR DELETE ON mars.waiting_intervals
FOR EACH ROW EXECUTE FUNCTION mars.guard_waiting_interval();

CREATE FUNCTION mars.guard_repair_result() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    request repair_requests%ROWTYPE;
BEGIN
    SELECT r.* INTO request FROM repair_requests r JOIN repair_episodes e ON e.request_id = r.id
        WHERE e.id = NEW.episode_id FOR UPDATE OF r;
    IF request.status NOT IN ('InProgress', 'Waiting', 'Completed')
        OR NEW.fault_category_id IS DISTINCT FROM request.fault_category_id
        OR NOT EXISTS (SELECT FROM episode_participants WHERE episode_id = NEW.episode_id AND user_id = NEW.author_id) THEN
        RAISE EXCEPTION 'A repair result requires an active episode, its confirmed category and an acting participant'
            USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER repair_result_insert BEFORE INSERT ON mars.repair_results
FOR EACH ROW EXECUTE FUNCTION mars.guard_repair_result();

CREATE FUNCTION mars.guard_acceptance() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    request repair_requests%ROWTYPE;
    result repair_results%ROWTYPE;
BEGIN
    SELECT * INTO result FROM repair_results WHERE id = NEW.result_id;
    SELECT r.* INTO request FROM repair_requests r JOIN repair_episodes e ON e.request_id = r.id
        WHERE e.id = result.episode_id FOR UPDATE OF r;
    IF request.status IS DISTINCT FROM 'Completed' OR NEW.decided_at < result.submitted_at
        OR result.episode_id IS DISTINCT FROM (
            SELECT id FROM repair_episodes WHERE request_id = request.id ORDER BY ordinal DESC LIMIT 1)
        OR EXISTS (SELECT FROM episode_participants WHERE episode_id = result.episode_id AND user_id = NEW.decided_by_id)
        OR (NEW.decided_by_id <> request.author_id AND coalesce(char_length(btrim(NEW.notes)), 0) = 0) THEN
        RAISE EXCEPTION 'Only a non-participant may review the latest submitted result'
            USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER repair_acceptance_insert BEFORE INSERT ON mars.acceptances
FOR EACH ROW EXECUTE FUNCTION mars.guard_acceptance();

CREATE TRIGGER repair_result_append_only BEFORE UPDATE OR DELETE ON mars.repair_results
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER acceptance_append_only BEFORE UPDATE OR DELETE ON mars.acceptances
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER request_event_append_only BEFORE UPDATE OR DELETE ON mars.request_events
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.assert_repair_consistency() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    request_key bigint;
    request repair_requests%ROWTYPE;
    latest repair_episodes%ROWTYPE;
    active_episode bigint;
    waiting boolean;
    decision text;
BEGIN
    CASE TG_TABLE_NAME
        WHEN 'repair_requests' THEN request_key := NEW.id;
        WHEN 'repair_episodes' THEN request_key := NEW.request_id;
        WHEN 'acceptances' THEN
            SELECT e.request_id INTO request_key FROM repair_episodes e
                JOIN repair_results r ON r.episode_id = e.id WHERE r.id = NEW.result_id;
        ELSE SELECT request_id INTO request_key FROM repair_episodes WHERE id = NEW.episode_id;
    END CASE;

    SELECT * INTO request FROM repair_requests WHERE id = request_key FOR UPDATE;
    IF NOT FOUND THEN RETURN NULL; END IF;

    IF NOT EXISTS (SELECT FROM request_events WHERE request_id = request_key AND kind = 'Created'
        AND actor_id = request.author_id) THEN
        RAISE EXCEPTION 'Repair request requires its initial creation event' USING ERRCODE = '23514';
    END IF;
    SELECT * INTO latest FROM repair_episodes WHERE request_id = request_key ORDER BY ordinal DESC LIMIT 1;
    SELECT id INTO active_episode FROM repair_episodes WHERE request_id = request_key AND ended_at IS NULL;
    SELECT EXISTS (SELECT FROM waiting_intervals WHERE episode_id = active_episode AND ended_at IS NULL) INTO waiting;
    SELECT a.decision INTO decision FROM acceptances a
        JOIN repair_results result ON result.id = a.result_id WHERE result.episode_id = latest.id;

    IF TG_TABLE_NAME = 'repair_requests' AND TG_OP = 'UPDATE' THEN
        IF NEW.status = 'Cancelled' AND (
            (OLD.status IN ('InProgress', 'Waiting') AND latest.outcome IS DISTINCT FROM 'Cancelled')
            OR (OLD.status = 'Completed' AND decision IS NOT NULL)) THEN
            RAISE EXCEPTION 'Cancellation must preserve previous history and close ongoing work as cancelled'
                USING ERRCODE = '23514';
        END IF;
    END IF;

    IF (request.status IN ('InProgress', 'Waiting')) <> (active_episode IS NOT NULL)
        OR (request.status = 'Waiting') <> waiting
        OR (active_episode IS NOT NULL AND active_episode IS DISTINCT FROM latest.id)
        OR (request.status IN ('Completed', 'Closed') AND latest.outcome IS DISTINCT FROM 'Submitted')
        OR (request.status = 'Completed' AND decision IS NOT NULL)
        OR (request.status = 'Closed' AND decision IS DISTINCT FROM 'Accepted') THEN
        RAISE EXCEPTION 'Repair status does not match the latest episode, waiting intervals and acceptance'
            USING ERRCODE = '23514';
    END IF;
    IF EXISTS (SELECT FROM repair_episodes e LEFT JOIN repair_results r ON r.episode_id = e.id
        WHERE e.request_id = request_key AND
        ((coalesce(e.outcome = 'Submitted', false) <> (r.id IS NOT NULL))
            OR (r.id IS NOT NULL AND (r.submitted_at < e.started_at OR r.submitted_at <> e.ended_at))
            OR EXISTS (SELECT FROM waiting_intervals w WHERE w.episode_id = e.id
                AND (w.started_at < e.started_at
                    OR (e.ended_at IS NOT NULL AND (w.ended_at IS NULL OR w.ended_at > e.ended_at)))))) THEN
        RAISE EXCEPTION 'Repair episode dates, waiting intervals or result are inconsistent' USING ERRCODE = '23514';
    END IF;
    RETURN NULL;
END
$$;

CREATE CONSTRAINT TRIGGER repair_request_consistency AFTER INSERT OR UPDATE ON mars.repair_requests
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_repair_consistency();

CREATE CONSTRAINT TRIGGER episode_consistency AFTER INSERT OR UPDATE ON mars.repair_episodes
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_repair_consistency();

CREATE CONSTRAINT TRIGGER waiting_consistency AFTER INSERT OR UPDATE ON mars.waiting_intervals
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_repair_consistency();

CREATE CONSTRAINT TRIGGER result_consistency AFTER INSERT ON mars.repair_results
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_repair_consistency();

CREATE CONSTRAINT TRIGGER acceptance_consistency AFTER INSERT ON mars.acceptances
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_repair_consistency();
