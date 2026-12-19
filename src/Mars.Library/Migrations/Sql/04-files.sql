CREATE FUNCTION mars.guard_request_comment() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    current_status text;
BEGIN
    IF TG_OP = 'INSERT' THEN
        SELECT status INTO current_status FROM repair_requests WHERE id = NEW.request_id FOR NO KEY UPDATE;
        IF current_status IN ('Closed', 'Cancelled') THEN
            RAISE EXCEPTION 'Closed and cancelled requests cannot receive comments' USING ERRCODE = '23514';
        END IF;
        IF NEW.hidden_at IS NOT NULL THEN
            RAISE EXCEPTION 'A new comment cannot be hidden at creation' USING ERRCODE = '23514';
        END IF;
    ELSIF TG_OP = 'DELETE' THEN
        RAISE EXCEPTION 'Comments must be hidden instead of deleted' USING ERRCODE = '23514';
    ELSIF OLD.hidden_at IS NOT NULL OR NEW.hidden_at IS NULL OR
        ROW(NEW.id, NEW.request_id, NEW.author_id, NEW.created_at, NEW.body, NEW.corrects_comment_id)
        IS DISTINCT FROM ROW(OLD.id, OLD.request_id, OLD.author_id, OLD.created_at, OLD.body, OLD.corrects_comment_id) THEN
        RAISE EXCEPTION 'Submitted comments may only be hidden' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER request_comment_write BEFORE INSERT OR UPDATE OR DELETE ON mars.request_comments
FOR EACH ROW EXECUTE FUNCTION mars.guard_request_comment();

CREATE FUNCTION mars.guard_attachment_link() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    file stored_files%ROWTYPE;
    request_key bigint;
    full_size bigint;
BEGIN
    IF num_nonnulls(NEW.request_id, NEW.comment_id, NEW.repair_result_id, NEW.equipment_document_id,
        NEW.equipment_source_id, NEW.maintenance_event_id) <> 1 THEN
        RAISE EXCEPTION 'A file has exactly one parent' USING ERRCODE = '23514';
    END IF;

    SELECT * INTO file FROM stored_files WHERE id = NEW.file_id FOR UPDATE;
    IF file.state IS DISTINCT FROM 'Ready' THEN
        RAISE EXCEPTION 'Only confirmed files can be attached' USING ERRCODE = '23514';
    END IF;
    IF NEW.request_id IS NOT NULL THEN
        request_key := NEW.request_id;
    ELSIF NEW.comment_id IS NOT NULL THEN
        SELECT request_id INTO request_key FROM request_comments WHERE id = NEW.comment_id;
    ELSIF NEW.repair_result_id IS NOT NULL THEN
        SELECT e.request_id INTO request_key FROM repair_results result
            JOIN repair_episodes e ON e.id = result.episode_id WHERE result.id = NEW.repair_result_id;
    END IF;
    IF request_key IS NOT NULL THEN
        PERFORM id FROM repair_requests WHERE id = request_key FOR UPDATE;
        SELECT coalesce(sum(f.size_bytes), 0) INTO full_size FROM stored_files f
        JOIN (
            SELECT file_id FROM attachment_links WHERE request_id = request_key
            UNION ALL
            SELECT link.file_id FROM attachment_links link
                JOIN request_comments c ON c.id = link.comment_id
                WHERE c.request_id = request_key AND c.hidden_at IS NULL
            UNION ALL
            SELECT link.file_id FROM attachment_links link
                JOIN repair_results result ON result.id = link.repair_result_id
                JOIN repair_episodes e ON e.id = result.episode_id WHERE e.request_id = request_key
        ) related ON related.file_id = f.id WHERE f.state = 'Ready';
        IF full_size + file.size_bytes > 104857600 THEN
            RAISE EXCEPTION 'Repair request attachments exceed 100 MiB' USING ERRCODE = '23514';
        END IF;
    END IF;
    IF NEW.equipment_document_id IS NOT NULL AND EXISTS (
        SELECT FROM equipment_documents d LEFT JOIN equipment_sources s ON s.id = d.source_id
        WHERE d.id = NEW.equipment_document_id AND d.kind = 'Photo'
            AND (file.media_type NOT IN ('image/png', 'image/jpeg')
                OR NOT coalesce(s.confirmed_fields @> '{"photo_allowed":true}'::jsonb, false))) THEN
        RAISE EXCEPTION 'A passport photo requires an image with confirmed permission' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER attachment_confirm BEFORE INSERT ON mars.attachment_links
FOR EACH ROW EXECUTE FUNCTION mars.guard_attachment_link();

CREATE TRIGGER attachment_link_append_only BEFORE UPDATE OR DELETE ON mars.attachment_links
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.guard_file_write() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.state <> 'Temporary' THEN
            RAISE EXCEPTION 'Confirmed file metadata must be retained' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;
    IF ROW(NEW.id, NEW.original_name, NEW.size_bytes, NEW.media_type, NEW.sha256, NEW.uploaded_by_id, NEW.uploaded_at)
        IS DISTINCT FROM ROW(OLD.id, OLD.original_name, OLD.size_bytes, OLD.media_type, OLD.sha256, OLD.uploaded_by_id, OLD.uploaded_at)
        OR (OLD.state, NEW.state) NOT IN (('Temporary', 'Ready'), ('Ready', 'Hidden')) THEN
        RAISE EXCEPTION 'Invalid file metadata edit or file state transition' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER file_metadata_write BEFORE UPDATE OR DELETE ON mars.stored_files
FOR EACH ROW EXECUTE FUNCTION mars.guard_file_write();

CREATE FUNCTION mars.guard_document_revision() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF NOT OLD.is_current OR NEW.is_current OR NEW.replaced_at IS NULL OR
        ROW(NEW.id, NEW.equipment_id, NEW.kind, NEW.title, NEW.revision, NEW.source_id)
        IS DISTINCT FROM ROW(OLD.id, OLD.equipment_id, OLD.kind, OLD.title, OLD.revision, OLD.source_id) THEN
        RAISE EXCEPTION 'A confirmed document can only be marked as replaced' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER equipment_document_revision BEFORE UPDATE ON mars.equipment_documents
FOR EACH ROW EXECUTE FUNCTION mars.guard_document_revision();

CREATE FUNCTION mars.assert_confirmation_links() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    CASE TG_TABLE_NAME
        WHEN 'stored_files' THEN
            IF EXISTS (SELECT FROM stored_files WHERE id = NEW.id AND state <> 'Temporary')
                AND NOT EXISTS (SELECT FROM attachment_links WHERE file_id = NEW.id) THEN
                RAISE EXCEPTION 'A confirmed file requires a business parent' USING ERRCODE = '23514';
            END IF;
        WHEN 'equipment_sources' THEN
            IF NEW.source_url IS NULL AND NOT EXISTS (
                SELECT FROM attachment_links WHERE equipment_source_id = NEW.id) THEN
                RAISE EXCEPTION 'A source needs a URL or an attached document' USING ERRCODE = '23514';
            END IF;
        WHEN 'equipment_documents' THEN
            IF NOT EXISTS (SELECT FROM attachment_links WHERE equipment_document_id = NEW.id) THEN
                RAISE EXCEPTION 'Equipment document needs a confirmed file' USING ERRCODE = '23514';
            END IF;
        WHEN 'request_comments' THEN
            IF coalesce(char_length(btrim(NEW.body)), 0) = 0 AND NOT EXISTS (
                SELECT FROM attachment_links WHERE comment_id = NEW.id) THEN
                RAISE EXCEPTION 'A comment without text needs a confirmed file' USING ERRCODE = '23514';
            END IF;
    END CASE;
    RETURN NULL;
END
$$;

CREATE CONSTRAINT TRIGGER file_parent AFTER INSERT OR UPDATE ON mars.stored_files
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_confirmation_links();

CREATE CONSTRAINT TRIGGER source_evidence_file AFTER INSERT ON mars.equipment_sources
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_confirmation_links();

CREATE CONSTRAINT TRIGGER document_file AFTER INSERT ON mars.equipment_documents
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_confirmation_links();

CREATE CONSTRAINT TRIGGER comment_content AFTER INSERT ON mars.request_comments
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_confirmation_links();
