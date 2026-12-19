CREATE FUNCTION mars.check_compact_checklist(checklist jsonb, minimum_items integer) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE FUNCTION mars.guard_compact_checklist() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER maintenance_task_checklist BEFORE INSERT OR UPDATE ON mars.maintenance_tasks
FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_checklist();

CREATE TRIGGER maintenance_template_checklist BEFORE INSERT OR UPDATE OF checklist ON mars.maintenance_templates
FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_checklist();

CREATE TRIGGER users_retain_history BEFORE DELETE ON mars.users
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.guard_compact_attachment() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER attachment_write BEFORE INSERT OR UPDATE OR DELETE ON mars.attachments
FOR EACH ROW EXECUTE FUNCTION mars.guard_compact_attachment();

CREATE FUNCTION mars.assert_compact_content() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE CONSTRAINT TRIGGER source_evidence_file AFTER INSERT ON mars.equipment_sources
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_compact_content();

CREATE CONSTRAINT TRIGGER comment_content AFTER INSERT ON mars.work_events
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (NEW.kind = 'Comment') EXECUTE FUNCTION mars.assert_compact_content();
