CREATE FUNCTION mars.reject_history_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    RAISE EXCEPTION 'History in % is append-only', TG_TABLE_NAME USING ERRCODE = '23514';
END
$$;

CREATE TRIGGER equipment_events_append_only BEFORE UPDATE OR DELETE ON mars.equipment_events
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER equipment_sources_append_only BEFORE UPDATE OR DELETE ON mars.equipment_sources
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE FUNCTION mars.guard_source_verification_time() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF NEW.verified_at > clock_timestamp() THEN
        RAISE EXCEPTION 'Source verification cannot be dated in the future' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER source_verification_time BEFORE INSERT ON mars.equipment_sources
FOR EACH ROW EXECUTE FUNCTION mars.guard_source_verification_time();

CREATE FUNCTION mars.assert_write_isolation() RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF current_setting('transaction_isolation') = 'repeatable read' THEN
        RAISE EXCEPTION 'Business writes require READ COMMITTED or SERIALIZABLE isolation' USING ERRCODE = '25000';
    END IF;
END
$$;

CREATE FUNCTION mars.check_equipment_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER equipment_change BEFORE INSERT OR UPDATE ON mars.equipment
FOR EACH ROW EXECUTE FUNCTION mars.check_equipment_change();

CREATE FUNCTION mars.assert_equipment_evidence() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE CONSTRAINT TRIGGER equipment_evidence AFTER INSERT OR UPDATE ON mars.equipment
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_equipment_evidence();

CREATE FUNCTION mars.lock_working_equipment(machine_id bigint, work_site bigint) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE FUNCTION mars.assert_eligible_assignee(employee_id bigint, work_site bigint) RETURNS void
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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
