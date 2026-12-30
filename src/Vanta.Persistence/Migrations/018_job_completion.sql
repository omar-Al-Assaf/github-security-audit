CREATE TABLE job_notification (
    job_id uuid NOT NULL REFERENCES work_job (job_id),
    beneficiary_account_id uuid NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (job_id, beneficiary_account_id)
);
CREATE INDEX job_notification_inbox ON job_notification (beneficiary_account_id, created_at DESC, job_id DESC);
CREATE INDEX work_job_notification_order ON work_job (finished_at, job_id)
    WHERE status IN ('Completed', 'Partial', 'Failed', 'Cancelled');

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.settle_job_notifications() RETURNS integer
LANGUAGE sql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $settle$
    WITH added AS (
        INSERT INTO job_notification (job_id, beneficiary_account_id)
        SELECT j.job_id, j.requester_account_id FROM work_job j
        WHERE j.status IN ('Completed', 'Partial', 'Failed', 'Cancelled')
          AND NOT EXISTS (SELECT FROM job_notification n
              WHERE n.job_id = j.job_id AND n.beneficiary_account_id = j.requester_account_id)
        ORDER BY j.finished_at, j.job_id
        LIMIT 100
        ON CONFLICT DO NOTHING
        RETURNING job_id
    )
    SELECT count(*)::integer FROM added;
$settle$;

CREATE FUNCTION %1$I.read_job_notifications(p_account uuid, p_before uuid)
RETURNS TABLE(job_id uuid, kind text, status text, reason_code text, created_at timestamptz)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $read$
    SELECT j.job_id, j.kind, j.status, j.reason_code, n.created_at
    FROM job_notification n JOIN work_job j USING (job_id)
    WHERE n.beneficiary_account_id = p_account AND j.requester_account_id = p_account
        AND (p_before IS NULL OR (n.created_at, n.job_id) < (
            SELECT before.created_at, before.job_id FROM job_notification before
            WHERE before.job_id = p_before AND before.beneficiary_account_id = p_account))
    ORDER BY n.created_at DESC, n.job_id DESC LIMIT 51;
$read$;

CREATE FUNCTION %1$I.cancel_requested_job(p_job uuid, p_actor uuid, p_admin boolean)
RETURNS TABLE(kind text, status text)
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $cancel$
DECLARE
    target work_job%%ROWTYPE;
    stopped_at timestamptz;
BEGIN
    IF p_actor IS NULL THEN
        RETURN;
    END IF;
    SELECT * INTO target FROM work_job j WHERE j.job_id = p_job AND j.operation = 'run_assessment' FOR UPDATE;
    IF NOT FOUND OR (target.requester_account_id <> p_actor AND p_admin IS NOT TRUE) THEN
        RETURN;
    END IF;
    IF target.status NOT IN ('Queued', 'Running', 'RetryWaiting') THEN
        RETURN QUERY SELECT target.kind, target.status;
        RETURN;
    END IF;
    stopped_at := clock_timestamp();
    UPDATE work_job j SET status = 'Cancelled', finished_at = stopped_at, available_at = NULL,
        lease_until = NULL, deadline_at = NULL, active_attempt_no = NULL, reason_code = 'CancelledByMember'
    WHERE j.job_id = p_job;
    UPDATE job_attempt a SET status = 'Cancelled', ended_at = stopped_at, reason_code = 'CancelledByMember'
    WHERE a.job_id = p_job AND a.attempt_no = target.active_attempt_no AND a.status = 'Running';
    INSERT INTO tenant_audit_event (actor_account_id, action, target_kind, target_key, occurred_at)
    VALUES (p_actor, 'cancel_job', 'work_job', p_job::text, stopped_at);
    RETURN QUERY SELECT target.kind, 'Cancelled'::text;
END;
$cancel$;

CREATE FUNCTION %1$I.audit_job_admission() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $audit$
BEGIN
    INSERT INTO tenant_audit_event (connection_id, actor_account_id, action, target_kind, target_key, occurred_at)
    VALUES (NEW.connection_id, NEW.requester_account_id,
        CASE WHEN NEW.kind = 'RepairPlan' THEN 'request_repair_plan'
            WHEN NEW.input_snapshot ? 'reverificationBaselineId' THEN 'request_reverification'
            ELSE 'request_assessment' END,
        'work_job', NEW.job_id::text, NEW.accepted_at);
    RETURN NEW;
END;
$audit$;

REVOKE ALL ON FUNCTION %1$I.settle_job_notifications() FROM PUBLIC;
REVOKE ALL ON FUNCTION %1$I.read_job_notifications(uuid, uuid) FROM PUBLIC;
REVOKE ALL ON FUNCTION %1$I.cancel_requested_job(uuid, uuid, boolean) FROM PUBLIC;
REVOKE ALL ON FUNCTION %1$I.audit_job_admission() FROM PUBLIC;
    $definition$, tenant_schema);
END;
$migration$;

CREATE TRIGGER work_job_audit_admission AFTER INSERT ON work_job
FOR EACH ROW EXECUTE FUNCTION audit_job_admission();

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_job_completion_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_job_completion_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION read_job_notifications(uuid, uuid), cancel_requested_job(uuid, uuid, boolean) TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION settle_job_notifications() TO %I', worker_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
