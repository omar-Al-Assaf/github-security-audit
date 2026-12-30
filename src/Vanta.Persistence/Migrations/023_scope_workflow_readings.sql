-- Only expose the two workflow observations of the published sibling to its leased peer.
DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.scope_workflow_readings(p_job uuid, p_attempt integer)
RETURNS TABLE(source text, reference text, collected_at timestamptz, fields jsonb)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $read$
    SELECT e.source_kind, e.source_reference, e.collected_at, e.selected_fields -> 'values'
    FROM work_job j
    JOIN work_job peer ON peer.scope_run_id = j.scope_run_id
        AND peer.connection_id = j.connection_id AND peer.policy_version_id = j.policy_version_id
        AND peer.membership_id = j.membership_id AND peer.requester_account_id = j.requester_account_id
        AND peer.authorization_version = j.authorization_version
        AND peer.input_snapshot -> 'gitHubOrganizationId' = j.input_snapshot -> 'gitHubOrganizationId'
        AND peer.input_snapshot #> '{target,repositoryId}' = j.input_snapshot #> '{target,repositoryId}'
        AND peer.input_snapshot -> 'installationId' = j.input_snapshot -> 'installationId'
        AND peer.input_snapshot #>> '{target,checkId}' = CASE j.input_snapshot #>> '{target,checkId}'
            WHEN 'SC-11' THEN 'SC-12' WHEN 'SC-12' THEN 'SC-11' END
    JOIN assessment a ON a.job_id = peer.job_id
    JOIN evidence e USING (assessment_id)
    WHERE j.job_id = p_job AND j.kind = 'Assessment' AND j.status = 'Running' AND j.active_attempt_no = p_attempt
        AND j.lease_until > statement_timestamp() AND j.deadline_at > statement_timestamp()
        AND peer.status = 'Completed'
        -- A newer assessment of this question must not be superseded by an older workflow observation.
        AND NOT EXISTS (
            SELECT FROM assessment newer JOIN check_result r USING (assessment_id)
            WHERE newer.effective_scope = a.effective_scope AND r.check_code = j.input_snapshot #>> '{target,checkId}'
                AND newer.collection_finished_at >= a.collection_started_at)
        AND e.source_kind IN ('RepositoryWorkflowPermissions', 'OrganizationWorkflowPermissions')
        AND e.selected_fields #>> '{vantaRead,readStatus}' = 'Succeeded'
        AND e.selected_fields #>> '{vantaRead,httpStatus}' = '200'
        AND e.limitation_reason IS NULL
$read$;
REVOKE ALL ON FUNCTION %1$I.scope_workflow_readings(uuid, integer) FROM PUBLIC;
    $definition$, tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_workflow_readings_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_workflow_readings_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION scope_workflow_readings(uuid, integer) TO %I', worker_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
