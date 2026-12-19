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

CREATE TRIGGER repair_request_change BEFORE INSERT OR UPDATE ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.check_request_change();

CREATE FUNCTION mars.record_compact_deadline() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER repair_deadline_history AFTER UPDATE ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.record_compact_deadline();

CREATE FUNCTION mars.guard_work_event() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER work_event_write BEFORE INSERT OR UPDATE OR DELETE ON mars.work_events
FOR EACH ROW EXECUTE FUNCTION mars.guard_work_event();

CREATE FUNCTION mars.record_compact_participants() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER repair_episode_participants AFTER INSERT ON mars.work_events
FOR EACH ROW WHEN (NEW.kind = 'EpisodeStarted') EXECUTE FUNCTION mars.record_compact_participants();

CREATE TRIGGER repair_assigned_participant AFTER UPDATE OF assignee_id ON mars.repair_requests
FOR EACH ROW EXECUTE FUNCTION mars.record_compact_participants();

CREATE FUNCTION mars.assert_compact_repair() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE CONSTRAINT TRIGGER repair_request_consistency AFTER INSERT OR UPDATE ON mars.repair_requests
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_compact_repair();

CREATE CONSTRAINT TRIGGER repair_event_consistency AFTER INSERT ON mars.work_events DEFERRABLE INITIALLY DEFERRED
FOR EACH ROW WHEN (NEW.repair_request_id IS NOT NULL AND NEW.kind IN ('EpisodeStarted', 'EpisodeFinished',
    'WaitingStarted', 'WaitingFinished', 'ResultSubmitted', 'Acceptance')) EXECUTE FUNCTION mars.assert_compact_repair();
