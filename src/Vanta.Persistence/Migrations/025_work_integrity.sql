ALTER TABLE tenant_identity ADD COLUMN pending_job_limit integer CHECK (pending_job_limit > 0);

CREATE INDEX work_job_pending_capacity ON work_job (job_id)
    WHERE status IN ('Queued', 'RetryWaiting', 'Running');

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.enforce_pending_job_limit() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $guard$
DECLARE capacity integer;
BEGIN
    IF NOT EXISTS (SELECT FROM admitted_jobs) THEN RETURN NULL; END IF;
    SELECT pending_job_limit INTO capacity FROM tenant_identity WHERE singleton FOR SHARE;
    IF capacity IS NULL THEN RETURN NULL; END IF;

    -- With READ COMMITTED the count after the lock also sees the admissions that just committed.
    IF current_setting('transaction_isolation') <> 'read committed' THEN
        RAISE EXCEPTION 'Admission requires READ COMMITTED';
    END IF;
    PERFORM pg_advisory_xact_lock(hashtextextended('vanta:pending:' || TG_TABLE_SCHEMA, 0));
    IF (SELECT count(*) FROM (SELECT FROM work_job WHERE status IN ('Queued', 'RetryWaiting', 'Running')
            LIMIT capacity::bigint + 1) pending) > capacity THEN
        RAISE EXCEPTION 'Tenant pending job capacity reached'
            USING ERRCODE = 'check_violation', CONSTRAINT = 'work_job_pending_capacity';
    END IF;
    RETURN NULL;
END;
$guard$;
REVOKE ALL ON FUNCTION %1$I.enforce_pending_job_limit() FROM PUBLIC;

CREATE FUNCTION %1$I.require_assessment_evidence() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $guard$
BEGIN
    IF NOT EXISTS (SELECT FROM check_result_evidence WHERE assessment_id = NEW.assessment_id) THEN
        RAISE EXCEPTION 'A published assessment requires linked evidence' USING ERRCODE = 'check_violation';
    END IF;
    RETURN NULL;
END;
$guard$;
REVOKE ALL ON FUNCTION %1$I.require_assessment_evidence() FROM PUBLIC;
    $definition$, tenant_schema);
END;
$migration$;

CREATE TRIGGER work_job_pending_capacity AFTER INSERT ON work_job
REFERENCING NEW TABLE AS admitted_jobs FOR EACH STATEMENT EXECUTE FUNCTION enforce_pending_job_limit();

CREATE CONSTRAINT TRIGGER assessment_requires_evidence AFTER INSERT ON assessment
DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION require_assessment_evidence();
