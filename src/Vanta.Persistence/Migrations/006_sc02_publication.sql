-- Define the routine and its secure path in one SQL statement, including for autocommit runners.
DO $migration$
DECLARE
    tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.publish_sc02(
    p_job_id uuid, p_attempt_no integer, p_owner bigint, p_repository bigint, p_policy uuid,
    p_required integer, p_branch text, p_complete boolean, p_assessment uuid, p_result uuid,
    p_started timestamptz, p_finished timestamptz, p_verdict text, p_reason text, p_explanation text,
    p_observed integer, p_evidence jsonb
) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp
AS $publish$
DECLARE
    publication_time timestamptz;
BEGIN
    WITH locked_connection AS MATERIALIZED (
        SELECT c.connection_id
        FROM work_job j
        JOIN github_connection c ON c.connection_id = j.connection_id
        WHERE j.kind = 'Assessment'
          AND c.status = 'Active'
          AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
          AND to_jsonb(c.installation_id) = j.input_snapshot -> 'installationId'
          AND c.repository_access @> jsonb_build_array(j.input_snapshot #> '{target,repositoryId}')
          AND j.job_id = p_job_id AND j.status = 'Running' AND j.active_attempt_no = p_attempt_no
          AND c.github_organization_id = p_owner
        FOR SHARE OF c
    ), locked_job AS MATERIALIZED (
        SELECT j.job_id, j.lease_until, j.deadline_at
        FROM locked_connection c JOIN work_job j ON j.connection_id = c.connection_id
        WHERE j.kind = 'Assessment'
          AND j.job_id = p_job_id AND j.status = 'Running' AND j.active_attempt_no = p_attempt_no
          AND j.policy_version_id = p_policy AND j.input_snapshot -> 'requiredApprovals' = to_jsonb(p_required)
          AND j.input_snapshot #> '{target,repositoryId}' = to_jsonb(p_repository)
          AND j.resolved_branches ->> CAST(p_repository AS text) = p_branch
        FOR UPDATE OF j
    )
    UPDATE work_job j SET status = CASE WHEN p_complete THEN 'Completed' ELSE 'Partial' END, finished_at = clock_timestamp(),
        active_attempt_no = NULL, lease_until = NULL, deadline_at = NULL
    FROM locked_job
    WHERE j.job_id = locked_job.job_id AND locked_job.lease_until > clock_timestamp()
        AND locked_job.deadline_at > clock_timestamp()
    RETURNING j.finished_at INTO publication_time;

    IF NOT FOUND THEN
        RETURN false;
    END IF;

    UPDATE job_attempt SET status = 'Completed', ended_at = publication_time
    WHERE job_id = p_job_id AND attempt_no = p_attempt_no;
    INSERT INTO assessment (assessment_id, job_id, job_kind, policy_version_id, collection_started_at,
        collection_finished_at, published_at, effective_scope, evaluator_version, coverage)
    VALUES (p_assessment, p_job_id, 'Assessment', p_policy, p_started, p_finished, publication_time,
        jsonb_build_object('repositoryId', p_repository, 'branch', p_branch), 'SC-02/1',
        jsonb_build_object('complete', p_complete));
    INSERT INTO check_result (check_result_id, assessment_id, check_code, question_key, target_key,
        verdict, reason_code, explanation, expected, observed)
    VALUES (p_result, p_assessment, 'SC-02', 'minimum_approvals', p_branch,
        p_verdict, p_reason, p_explanation, to_jsonb(p_required), to_jsonb(p_observed));
    WITH saved_evidence AS (
        INSERT INTO evidence (assessment_id, source_kind, source_reference, collected_at, selected_fields, limitation_reason)
        SELECT p_assessment, source, reference, "collectedAt", fields, limitation
        FROM jsonb_to_recordset(p_evidence) AS e(source text, reference text, fields jsonb, limitation text, "collectedAt" timestamptz)
        RETURNING assessment_id, evidence_id
    )
    INSERT INTO check_result_evidence (check_result_id, evidence_id, assessment_id)
    SELECT p_result, evidence_id, assessment_id FROM saved_evidence;
    RETURN true;
END;
$publish$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.publish_sc02(uuid, integer, bigint, bigint, uuid, integer, text, boolean, uuid, uuid, timestamptz, timestamptz, text, text, text, integer, jsonb) FROM PUBLIC', tenant_schema);
END;
$migration$;

REVOKE ALL ON assessment, check_result, evidence, check_result_evidence FROM PUBLIC;

-- Run as the tenant schema owner with distinct, non-owner runtime roles.
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql
AS $grant$
BEGIN
    IF web_role = worker_role OR pg_has_role(web_role, current_user, 'MEMBER')
        OR pg_has_role(worker_role, current_user, 'MEMBER')
        OR has_schema_privilege(web_role, current_schema(), 'CREATE')
        OR has_schema_privilege(worker_role, current_schema(), 'CREATE') THEN
        RAISE EXCEPTION 'SC-02 requires separate roles without owner membership or schema CREATE';
    END IF;
    EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I, %I', current_schema(), web_role, worker_role);
    EXECUTE format('REVOKE ALL ON assessment, check_result, evidence, check_result_evidence FROM %I, %I',
        web_role, worker_role);
    IF EXISTS (
        SELECT 1 FROM unnest(ARRAY['assessment', 'check_result', 'evidence', 'check_result_evidence']) AS t(table_name)
        WHERE has_table_privilege(web_role, format('%I.%I', current_schema(), table_name), 'INSERT,UPDATE,DELETE,TRUNCATE')
           OR has_table_privilege(worker_role, format('%I.%I', current_schema(), table_name), 'INSERT,UPDATE,DELETE,TRUNCATE')
           OR has_any_column_privilege(web_role, format('%I.%I', current_schema(), table_name), 'INSERT,UPDATE')
           OR has_any_column_privilege(worker_role, format('%I.%I', current_schema(), table_name), 'INSERT,UPDATE')
    ) THEN
        RAISE EXCEPTION 'SC-02 runtime roles inherit a history write privilege';
    END IF;
    EXECUTE format('GRANT SELECT ON assessment, check_result, evidence, check_result_evidence TO %I', web_role);
    EXECUTE format('GRANT SELECT ON tenant_identity, github_connection, work_job TO %I, %I', web_role, worker_role);
    EXECUTE format('GRANT SELECT ON assessment_scope, policy_version TO %I', web_role);
    EXECUTE format('GRANT INSERT ON work_job TO %I', web_role);
    -- Row locks require UPDATE on at least one column of the locked table.
    EXECUTE format('GRANT UPDATE (connection_id) ON github_connection TO %I, %I', web_role, worker_role);
    EXECUTE format('GRANT UPDATE (scope_id) ON assessment_scope TO %I', web_role);
    EXECUTE format('GRANT UPDATE (policy_version_id) ON policy_version TO %I', web_role);
    EXECUTE format('GRANT SELECT, INSERT ON job_attempt TO %I', worker_role);
    EXECUTE format('GRANT UPDATE (status, ended_at, reason_code) ON job_attempt TO %I', worker_role);
    EXECUTE format('GRANT UPDATE (status, attempt_count, active_attempt_no, lease_until, deadline_at,
        available_at, finished_at, reason_code, resolved_branches) ON work_job TO %I', worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION publish_sc02(uuid, integer, bigint, bigint, uuid, integer, text, boolean, uuid, uuid, timestamptz, timestamptz, text, text, text, integer, jsonb) TO %I', worker_role);
END;
$grant$;

REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
