LOCK TABLE mars.acceptances, mars.attachment_links, mars.audit_events, mars.episode_participants,
    mars.equipment, mars.equipment_documents, mars.equipment_events, mars.equipment_sources,
    mars.maintenance_events, mars.maintenance_items, mars.maintenance_tasks, mars.maintenance_template_items,
    mars.maintenance_templates, mars.notification_outbox, mars.notifications, mars.operation_keys,
    mars.repair_episodes, mars.repair_requests, mars.repair_results, mars.report_snapshots, mars.request_comments,
    mars.request_deadlines, mars.request_events, mars.stored_files, mars.users, mars.waiting_intervals
IN ACCESS EXCLUSIVE MODE;

DROP TRIGGER repair_request_change ON mars.repair_requests;
DROP TRIGGER repair_deadline_history ON mars.repair_requests;
DROP TRIGGER repair_assigned_participant ON mars.repair_requests;
DROP TRIGGER repair_request_consistency ON mars.repair_requests;
DROP TRIGGER repair_change_history ON mars.repair_requests;
DROP TRIGGER maintenance_task_consistency ON mars.maintenance_tasks;
DROP TRIGGER maintenance_change_history ON mars.maintenance_tasks;
DROP TRIGGER equipment_change_history ON mars.equipment;
DROP TRIGGER source_evidence_file ON mars.equipment_sources;
