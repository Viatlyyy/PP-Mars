CREATE FUNCTION mars.guard_operation_key() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.expires_at > statement_timestamp() THEN
            RAISE EXCEPTION 'Operation key has not reached its retention deadline' USING ERRCODE = '23514';
        END IF;
        RETURN OLD;
    END IF;
    IF ROW(NEW.user_id, NEW.operation, NEW.key, NEW.payload_hash, NEW.created_at)
        IS DISTINCT FROM ROW(OLD.user_id, OLD.operation, OLD.key, OLD.payload_hash, OLD.created_at)
        OR (OLD.result IS NOT NULL AND NEW.result IS DISTINCT FROM OLD.result) THEN
        RAISE EXCEPTION 'An operation reservation and its committed result are immutable' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;

CREATE TRIGGER operation_key_retention BEFORE UPDATE OR DELETE ON mars.operation_keys
FOR EACH ROW EXECUTE FUNCTION mars.guard_operation_key();

CREATE FUNCTION mars.assert_operation_finished() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog, mars AS $$
BEGIN
    IF EXISTS (SELECT FROM operation_keys WHERE user_id = NEW.user_id AND operation = NEW.operation
        AND key = NEW.key AND result IS NULL) THEN
        RAISE EXCEPTION 'An operation key cannot be committed without its result' USING ERRCODE = '23514';
    END IF;
    RETURN NULL;
END
$$;

CREATE CONSTRAINT TRIGGER operation_result AFTER INSERT OR UPDATE ON mars.operation_keys
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION mars.assert_operation_finished();
