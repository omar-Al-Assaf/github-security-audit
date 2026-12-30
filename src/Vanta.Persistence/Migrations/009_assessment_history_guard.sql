CREATE FUNCTION reject_final_assessment_history_change() RETURNS trigger
LANGUAGE plpgsql SET search_path TO pg_catalog, pg_temp AS $guard$
BEGIN
    RAISE EXCEPTION 'Final assessment history is immutable' USING ERRCODE = 'check_violation';
END;
$guard$;

CREATE TRIGGER work_job_final_history
BEFORE UPDATE OR DELETE ON work_job
FOR EACH ROW WHEN (OLD.status IN ('Completed', 'Partial', 'Failed', 'Cancelled'))
EXECUTE FUNCTION reject_final_assessment_history_change();

CREATE TRIGGER job_attempt_final_history
BEFORE UPDATE OR DELETE ON job_attempt
FOR EACH ROW WHEN (OLD.status <> 'Running')
EXECUTE FUNCTION reject_final_assessment_history_change();

CREATE FUNCTION require_open_assessment_for_attempt() RETURNS trigger
LANGUAGE plpgsql SET search_path TO pg_catalog, pg_temp AS $guard$
DECLARE
    job_status text;
BEGIN
    -- Lock the same parent row as claiming, cancellation and publication.
    EXECUTE format('SELECT status FROM %I.work_job WHERE job_id = $1 FOR UPDATE', TG_TABLE_SCHEMA)
        INTO job_status USING NEW.job_id;
    IF job_status IN ('Completed', 'Partial', 'Failed', 'Cancelled') THEN
        RAISE EXCEPTION 'Final assessment history is immutable' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END;
$guard$;

CREATE TRIGGER job_attempt_open_parent
BEFORE INSERT ON job_attempt
FOR EACH ROW EXECUTE FUNCTION require_open_assessment_for_attempt();
