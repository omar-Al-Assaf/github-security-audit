CREATE INDEX tenant_audit_history ON tenant_audit_event (occurred_at DESC, audit_event_id DESC);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.record_report_view(p_job uuid, p_actor uuid, p_other uuid, p_plan uuid) RETURNS boolean
LANGUAGE sql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $report$
    WITH logged AS (
        INSERT INTO tenant_audit_event (connection_id, actor_account_id, action, target_kind, target_key)
        SELECT j.connection_id, p_actor, 'view_report', 'assessment',
            concat_ws('/', j.job_id::text, p_other::text, p_plan::text)
        FROM work_job j WHERE j.job_id = p_job AND j.kind = 'Assessment' AND p_actor IS NOT NULL
          AND (p_other IS NULL OR EXISTS (SELECT FROM work_job o WHERE o.job_id = p_other AND o.kind = 'Assessment'))
          AND (p_plan IS NULL OR EXISTS (
              SELECT FROM repair_plan p JOIN assessment a ON a.assessment_id = p.baseline_assessment_id
              WHERE p.job_id = p_plan AND a.job_id = p_job))
        RETURNING audit_event_id
    )
    SELECT EXISTS (SELECT FROM logged);
$report$;

REVOKE ALL ON FUNCTION %1$I.record_report_view(uuid, uuid, uuid, uuid) FROM PUBLIC;
    $definition$, tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_report_audit_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_report_audit_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT SELECT ON tenant_audit_event TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION record_report_view(uuid, uuid, uuid, uuid) TO %I', web_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
