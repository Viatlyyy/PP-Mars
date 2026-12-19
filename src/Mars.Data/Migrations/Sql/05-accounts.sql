CREATE FUNCTION mars.guard_user_scope_change() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER user_site_lock BEFORE INSERT OR UPDATE OR DELETE ON mars.user_sites
FOR EACH ROW EXECUTE FUNCTION mars.guard_user_scope_change();

CREATE TRIGGER user_role_lock BEFORE INSERT OR UPDATE OR DELETE ON mars.user_roles
FOR EACH ROW EXECUTE FUNCTION mars.guard_user_scope_change();

CREATE FUNCTION mars.assert_user_work() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE CONSTRAINT TRIGGER active_user_assignments AFTER UPDATE OF is_active ON mars.users
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW WHEN (OLD.is_active IS DISTINCT FROM NEW.is_active)
EXECUTE FUNCTION mars.assert_user_work();

CREATE CONSTRAINT TRIGGER role_change_assignments AFTER DELETE ON mars.user_roles
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_user_work();

CREATE CONSTRAINT TRIGGER site_change_assignments AFTER DELETE ON mars.user_sites
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_user_work();

CREATE FUNCTION mars.guard_site_deactivation() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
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

CREATE TRIGGER site_deactivation BEFORE UPDATE OF is_active ON mars.sites
FOR EACH ROW EXECUTE FUNCTION mars.guard_site_deactivation();

CREATE TRIGGER roles_fixed BEFORE UPDATE OR DELETE ON mars.roles
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();

CREATE TRIGGER audit_events_append_only BEFORE UPDATE ON mars.audit_events
FOR EACH ROW EXECUTE FUNCTION mars.reject_history_change();
