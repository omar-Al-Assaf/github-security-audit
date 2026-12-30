ALTER TABLE check_result DROP CONSTRAINT check_result_check_code_check,
    ADD CONSTRAINT check_result_check_code_check CHECK (check_code IN ('SC-01', 'SC-02', 'SC-03', 'SC-10')),
    DROP CONSTRAINT check_result_verdict_check,
    ADD CONSTRAINT check_result_verdict_check CHECK (
        verdict IN ('Satisfied', 'Violated', 'Inconclusive') OR (check_code = 'SC-10' AND verdict = 'NotApplicable')
    );

-- Preserve the installed routine signature and its runtime role grants.
-- Define the routine and its secure path in one SQL statement, including for autocommit runners.
DO $migration$
DECLARE
    tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE OR REPLACE FUNCTION %1$I.publish_sc02(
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
    published_check text;
    question text;
    readings jsonb;
BEGIN
    -- The original signature and evidence-array format remain valid for workers on migration 007.
    IF jsonb_typeof(p_evidence) = 'array' THEN
        published_check := CASE WHEN p_required IS NULL THEN 'SC-01' ELSE 'SC-02' END;
        readings := p_evidence;
    ELSE
        published_check := p_evidence ->> 'checkId';
        readings := p_evidence -> 'readings';
    END IF;
    question := CASE published_check WHEN 'SC-01' THEN 'require_pull_request'
        WHEN 'SC-02' THEN 'minimum_approvals' WHEN 'SC-03' THEN 'block_force_push'
        WHEN 'SC-10' THEN 'approve_ruleset_bypass' END;
    IF question IS NULL OR jsonb_typeof(readings) IS DISTINCT FROM 'array' THEN
        RETURN false;
    END IF;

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
          AND j.policy_version_id = p_policy AND j.input_snapshot #>> '{target,checkId}' = published_check
          AND CASE published_check
              WHEN 'SC-02' THEN p_required IS NOT NULL AND j.input_snapshot -> 'requiredApprovals' = to_jsonb(p_required)
              WHEN 'SC-01' THEN p_required IS NULL AND j.input_snapshot -> 'requirePullRequest' = 'true'::jsonb
              WHEN 'SC-03' THEN p_required IS NULL AND j.input_snapshot -> 'blockForcePush' = 'true'::jsonb
              WHEN 'SC-10' THEN p_required IS NULL AND j.input_snapshot ? 'approvedBypassActors'
          END
          AND CASE published_check
              WHEN 'SC-02' THEN true
              WHEN 'SC-10' THEN
                  (p_observed IS NULL AND p_verdict = 'Inconclusive' AND NOT p_complete)
                  OR (p_observed IS NULL AND p_verdict = 'NotApplicable' AND p_complete)
                  OR (p_observed = 0 AND p_verdict = 'Satisfied' AND p_complete)
                  OR (p_observed > 0 AND p_verdict = 'Violated')
              ELSE
                  (p_observed IS NULL AND p_verdict = 'Inconclusive')
                  OR (p_observed = 1 AND p_verdict = 'Satisfied')
                  OR (p_observed = 0 AND p_verdict = 'Violated')
          END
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
        jsonb_build_object('repositoryId', p_repository, 'branch', p_branch), published_check || '/1',
        jsonb_build_object('complete', p_complete));
    INSERT INTO check_result (check_result_id, assessment_id, check_code, question_key, target_key,
        verdict, reason_code, explanation, expected, observed)
    VALUES (p_result, p_assessment, published_check, question, p_branch,
        p_verdict, p_reason, p_explanation,
        CASE WHEN p_required IS NULL THEN 'true'::jsonb ELSE to_jsonb(p_required) END,
        CASE WHEN published_check IN ('SC-01', 'SC-03') THEN to_jsonb(p_observed = 1)
             ELSE to_jsonb(p_observed) END);
    WITH saved_evidence AS (
        INSERT INTO evidence (assessment_id, source_kind, source_reference, collected_at, selected_fields, limitation_reason)
        SELECT p_assessment, source, reference, "collectedAt", fields, limitation
        FROM jsonb_to_recordset(readings) AS e(source text, reference text, fields jsonb, limitation text, "collectedAt" timestamptz)
        RETURNING assessment_id, evidence_id
    )
    INSERT INTO check_result_evidence (check_result_id, evidence_id, assessment_id)
    SELECT p_result, evidence_id, assessment_id FROM saved_evidence;
    RETURN true;
END;
$publish$;
    $definition$, tenant_schema);
END;
$migration$;
