CREATE FUNCTION pg_temp.mars_legacy_event_kind(kind text) RETURNS text
LANGUAGE sql IMMUTABLE AS $body$
    SELECT CASE WHEN kind IN ('Command', 'EpisodeStarted', 'EpisodeFinished', 'Participant', 'WaitingStarted',
            'WaitingFinished', 'ResultSubmitted', 'Acceptance', 'Comment', 'CommentHidden',
            'DeadlineSet', 'DeadlineClosed', 'NotificationQueued')
        THEN 'LegacyEvent' ELSE kind END;
$body$;

CREATE FUNCTION pg_temp.mars_legacy_event_value(value jsonb) RETURNS jsonb
LANGUAGE sql IMMUTABLE STRICT AS $body$
    SELECT CASE WHEN jsonb_typeof(value) = 'object' THEN value ELSE jsonb_build_object('legacy_value', value) END;
$body$;

INSERT INTO mars.work_events (repair_request_id, episode_ordinal, kind, actor_id, actor_name, occurred_at,
    correlation_id, previous_values, new_values, reason, db_transaction, details)
SELECT request_id, episode_ordinal, pg_temp.mars_legacy_event_kind(kind), actor_id, actor_name, occurred_at,
    correlation_id, pg_temp.mars_legacy_event_value(previous_values), pg_temp.mars_legacy_event_value(new_values),
    reason, db_transaction, jsonb_build_object('legacy_table', 'request_events', 'legacy_id', id, 'legacy_kind', kind)
FROM mars.request_events ORDER BY id;

INSERT INTO mars.work_events (equipment_id, kind, actor_id, actor_name, occurred_at, correlation_id,
    previous_values, new_values, reason, db_transaction, details)
SELECT equipment_id, pg_temp.mars_legacy_event_kind(kind), actor_id, actor_name, occurred_at, correlation_id,
    pg_temp.mars_legacy_event_value(previous_values), pg_temp.mars_legacy_event_value(new_values), reason, db_transaction,
    jsonb_build_object('legacy_table', 'equipment_events', 'legacy_id', id, 'legacy_kind', kind)
FROM mars.equipment_events ORDER BY id;

INSERT INTO mars.work_events (maintenance_task_id, kind, actor_id, actor_name, occurred_at, correlation_id,
    previous_values, new_values, reason, db_transaction, details)
SELECT task_id, pg_temp.mars_legacy_event_kind(kind), actor_id, actor_name, occurred_at, correlation_id,
    pg_temp.mars_legacy_event_value(previous_values), pg_temp.mars_legacy_event_value(new_values), reason, db_transaction,
    jsonb_build_object('legacy_table', 'maintenance_events', 'legacy_id', id, 'legacy_kind', kind)
FROM mars.maintenance_events ORDER BY id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, subject_user_id, occurred_at, details)
SELECT request_id, 'EpisodeStarted', ordinal, actual_assignee_id, started_at,
    jsonb_build_object('legacy_table', 'repair_episodes', 'legacy_id', id)
FROM mars.repair_episodes ORDER BY id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, actor_id, actor_name, occurred_at, new_values)
SELECT episode.request_id, 'EpisodeFinished', episode.ordinal, episode.ended_by_id, employee.full_name,
    episode.ended_at, jsonb_build_object('outcome', episode.outcome)
FROM mars.repair_episodes episode JOIN mars.users employee ON employee.id = episode.ended_by_id
WHERE episode.ended_at IS NOT NULL ORDER BY episode.id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, subject_user_id, occurred_at, new_values)
SELECT episode.request_id, 'Participant', episode.ordinal, participant.user_id, participant.first_participated_at,
    jsonb_build_object('basis', participant.basis)
FROM mars.episode_participants participant JOIN mars.repair_episodes episode ON episode.id = participant.episode_id
ORDER BY episode.id, participant.user_id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, occurred_at, new_values, details)
SELECT episode.request_id, 'WaitingStarted', episode.ordinal, waiting.started_at,
    jsonb_build_object('reason', waiting.reason, 'explanation', waiting.explanation),
    jsonb_build_object('legacy_table', 'waiting_intervals', 'legacy_id', waiting.id)
FROM mars.waiting_intervals waiting JOIN mars.repair_episodes episode ON episode.id = waiting.episode_id
ORDER BY waiting.id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, actor_id, actor_name, occurred_at, new_values, details)
SELECT episode.request_id, 'ResultSubmitted', episode.ordinal, result.author_id, employee.full_name, result.submitted_at,
    to_jsonb(result) - ARRAY['id', 'episode_id', 'author_id', 'submitted_at'],
    jsonb_build_object('legacy_table', 'repair_results', 'legacy_id', result.id)
FROM mars.repair_results result JOIN mars.repair_episodes episode ON episode.id = result.episode_id
JOIN mars.users employee ON employee.id = result.author_id ORDER BY result.id;

INSERT INTO mars.work_events (repair_request_id, kind, actor_id, actor_name, occurred_at, new_values, details)
SELECT comment.request_id, 'Comment', comment.author_id, employee.full_name, comment.created_at,
    jsonb_build_object('body', comment.body), jsonb_build_object('legacy_table', 'request_comments', 'legacy_id', comment.id)
FROM mars.request_comments comment JOIN mars.users employee ON employee.id = comment.author_id ORDER BY comment.id;

CREATE TEMP TABLE mars_compact_event_map ON COMMIT DROP AS
SELECT details ->> 'legacy_table' AS source_table, (details ->> 'legacy_id')::bigint AS source_id, id AS event_id
FROM mars.work_events WHERE details ? 'legacy_table';

CREATE UNIQUE INDEX ON mars_compact_event_map (source_table, source_id);
ANALYZE mars_compact_event_map;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, occurred_at, related_event_id)
SELECT episode.request_id, 'WaitingFinished', episode.ordinal, waiting.ended_at, source.event_id
FROM mars.waiting_intervals waiting JOIN mars.repair_episodes episode ON episode.id = waiting.episode_id
JOIN pg_temp.mars_compact_event_map source ON source.source_table = 'waiting_intervals' AND source.source_id = waiting.id
WHERE waiting.ended_at IS NOT NULL ORDER BY waiting.id;

INSERT INTO mars.work_events (repair_request_id, kind, episode_ordinal, actor_id, actor_name, occurred_at, related_event_id, new_values)
SELECT episode.request_id, 'Acceptance', episode.ordinal, acceptance.decided_by_id, employee.full_name,
    acceptance.decided_at, source.event_id, jsonb_build_object('decision', acceptance.decision, 'notes', acceptance.notes)
FROM mars.acceptances acceptance JOIN mars.repair_results result ON result.id = acceptance.result_id
JOIN mars.repair_episodes episode ON episode.id = result.episode_id
JOIN mars.users employee ON employee.id = acceptance.decided_by_id
JOIN pg_temp.mars_compact_event_map source ON source.source_table = 'repair_results' AND source.source_id = result.id
ORDER BY result.id;

UPDATE mars.work_events event SET related_event_id = parent.event_id
FROM mars.request_comments comment
JOIN pg_temp.mars_compact_event_map source ON source.source_table = 'request_comments' AND source.source_id = comment.id
JOIN pg_temp.mars_compact_event_map parent ON parent.source_table = 'request_comments' AND parent.source_id = comment.corrects_comment_id
WHERE event.id = source.event_id;

INSERT INTO mars.work_events (repair_request_id, kind, actor_id, actor_name, occurred_at, related_event_id, reason)
SELECT comment.request_id, 'CommentHidden', comment.hidden_by_id, employee.full_name, comment.hidden_at,
    source.event_id, comment.hidden_reason
FROM mars.request_comments comment JOIN mars.users employee ON employee.id = comment.hidden_by_id
JOIN pg_temp.mars_compact_event_map source ON source.source_table = 'request_comments' AND source.source_id = comment.id
WHERE comment.hidden_at IS NOT NULL ORDER BY comment.id;

INSERT INTO mars.work_events (repair_request_id, kind, occurred_at, new_values)
SELECT request_id, 'DeadlineSet', effective_at, jsonb_build_object('revision', revision, 'deadline_at', due_at)
FROM mars.request_deadlines ORDER BY request_id, revision;

INSERT INTO mars.work_events (repair_request_id, kind, occurred_at, new_values)
SELECT request_id, 'DeadlineClosed', ended_at, jsonb_build_object('revision', revision, 'deadline_at', due_at, 'was_overdue', was_overdue)
FROM mars.request_deadlines WHERE ended_at IS NOT NULL ORDER BY request_id, revision;

INSERT INTO mars.work_events (kind, actor_id, occurred_at, operation_name, client_key, payload_hash, new_values)
SELECT 'Command', user_id, created_at, operation, key, payload_hash, result
FROM mars.operation_keys ORDER BY created_at, user_id, operation, key;

INSERT INTO mars.work_events (repair_request_id, maintenance_task_id, kind, actor_id, actor_name, occurred_at, details)
SELECT queued.request_id, queued.task_id, 'NotificationQueued', queued.actor_id, employee.full_name,
    queued.created_at, to_jsonb(queued)
FROM mars.notification_outbox queued LEFT JOIN mars.users employee ON employee.id = queued.actor_id
ORDER BY queued.id;

UPDATE mars.notifications notice
SET event_key = queued.event_key, kind = queued.kind,
    repair_request_id = queued.request_id, maintenance_task_id = queued.task_id
FROM mars.notification_outbox queued WHERE queued.id = notice.outbox_id;

ALTER TABLE mars.notifications ALTER COLUMN event_key DROP DEFAULT, ALTER COLUMN kind DROP DEFAULT;

UPDATE mars.maintenance_templates template SET checklist = source.checklist
FROM (SELECT template_id, jsonb_agg(to_jsonb(item) - 'template_id' ORDER BY position) AS checklist
    FROM mars.maintenance_template_items item GROUP BY template_id) source
WHERE template.id = source.template_id;

UPDATE mars.maintenance_tasks task SET checklist = source.checklist
FROM (SELECT task_id, jsonb_agg(to_jsonb(item) - ARRAY['task_id', 'id'] ORDER BY position) AS checklist
    FROM mars.maintenance_items item GROUP BY task_id) source
WHERE task.id = source.task_id;

INSERT INTO mars.attachments (id, original_name, size_bytes, media_type, sha256, uploaded_by_id, uploaded_at, state,
    hidden_by_id, hidden_at, hidden_reason, repair_request_id, work_event_id, equipment_source_id, equipment_id,
    document_kind, document_title, document_revision, replaced_at, confirmation_source_id)
SELECT file.id, file.original_name, file.size_bytes, file.media_type, file.sha256, file.uploaded_by_id, file.uploaded_at,
    file.state, file.hidden_by_id, file.hidden_at, file.hidden_reason, link.request_id, event.event_id,
    link.equipment_source_id, doc.equipment_id, doc.kind, doc.title, doc.revision, doc.replaced_at, doc.source_id
FROM mars.stored_files file
LEFT JOIN mars.attachment_links link ON link.file_id = file.id
LEFT JOIN mars.equipment_documents doc ON doc.id = link.equipment_document_id
LEFT JOIN pg_temp.mars_compact_event_map event ON
    (event.source_table = 'request_comments' AND event.source_id = link.comment_id)
    OR (event.source_table = 'repair_results' AND event.source_id = link.repair_result_id)
    OR (event.source_table = 'maintenance_events' AND event.source_id = link.maintenance_event_id);

INSERT INTO mars.audit_events (object_type, object_id, action, actor_id, actor_name, outcome, occurred_at, details)
SELECT 'LegacyReportSnapshot', snapshot.id::text, 'Retired', snapshot.owner_id, employee.full_name,
    'Completed', statement_timestamp(), jsonb_build_object('expires_at', snapshot.expires_at,
        'format_version', snapshot.format_version, 'row_count', jsonb_array_length(snapshot.rows))
FROM mars.report_snapshots snapshot JOIN mars.users employee ON employee.id = snapshot.owner_id
WHERE snapshot.expires_at > statement_timestamp();

DO $validate$
BEGIN
    IF (SELECT count(*) FROM mars.stored_files) <> (SELECT count(*) FROM mars.attachments)
        OR (SELECT count(*) FROM mars.equipment_documents) <> (SELECT count(*) FROM mars.attachments WHERE equipment_id IS NOT NULL)
        OR (SELECT count(*) FROM mars.maintenance_items) <> (
            SELECT coalesce(sum(jsonb_array_length(checklist)), 0) FROM mars.maintenance_tasks)
        OR (SELECT count(*) FROM mars.maintenance_template_items) <> (
            SELECT coalesce(sum(jsonb_array_length(checklist)), 0) FROM mars.maintenance_templates)
        OR EXISTS (SELECT FROM mars.notifications WHERE event_key = '' OR kind = '') THEN
        RAISE EXCEPTION 'Compact migration did not copy all legacy relationships';
    END IF;
END
$validate$;

DROP FUNCTION pg_temp.mars_legacy_event_value(jsonb);
DROP FUNCTION pg_temp.mars_legacy_event_kind(text);
