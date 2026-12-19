CREATE FUNCTION mars.assert_change_history() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
DECLARE
    old_data jsonb := to_jsonb(OLD);
    new_data jsonb := to_jsonb(NEW);
    transaction_id text := pg_current_xact_id()::text;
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
            SELECT FROM (
                SELECT kind, previous_values, new_values, reason, occurred_at, db_transaction FROM equipment_events
                    WHERE TG_TABLE_NAME = 'equipment' AND equipment_id = NEW.id
                UNION ALL
                SELECT kind, previous_values, new_values, reason, occurred_at, db_transaction FROM request_events
                    WHERE TG_TABLE_NAME = 'repair_requests' AND request_id = NEW.id
                UNION ALL
                SELECT kind, previous_values, new_values, reason, occurred_at, db_transaction FROM maintenance_events
                    WHERE TG_TABLE_NAME = 'maintenance_tasks' AND task_id = NEW.id
            ) AS event
            WHERE event.kind = change.kind AND event.db_transaction = transaction_id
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

CREATE CONSTRAINT TRIGGER equipment_change_history AFTER UPDATE ON mars.equipment
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();

CREATE CONSTRAINT TRIGGER repair_change_history AFTER UPDATE ON mars.repair_requests
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();

CREATE CONSTRAINT TRIGGER maintenance_change_history AFTER UPDATE ON mars.maintenance_tasks
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_change_history();
