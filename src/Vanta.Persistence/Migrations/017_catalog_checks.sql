ALTER TABLE check_result DROP CONSTRAINT check_result_check_code_check,
    ADD CONSTRAINT check_result_check_code_check CHECK (check_code ~ '^SC-(0[1-9]|1[0-9]|2[0-4])$'),
    DROP CONSTRAINT check_result_verdict_check,
    ADD CONSTRAINT check_result_verdict_check CHECK (
        verdict IN ('Satisfied', 'Violated', 'Inconclusive')
        OR (check_code ~ '^SC-(10|1[1-9]|2[0-3])$' AND verdict = 'NotApplicable')
    );

ALTER TABLE finding DROP CONSTRAINT finding_scope_kind_check, DROP CONSTRAINT finding_scope_key_check,
    ADD CONSTRAINT finding_scope_kind_check CHECK (
        (scope_kind = 'Branch' AND scope_key LIKE 'refs/heads/_%')
        OR (scope_kind = 'Repository' AND scope_key = 'repository')
    );

-- Extend the current publication and follow-up transaction for catalog checks.
DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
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
        WHEN 'SC-10' THEN 'approve_ruleset_bypass'
        WHEN 'SC-04' THEN 'block_branch_deletion'
        WHEN 'SC-05' THEN 'require_status_checks'
        WHEN 'SC-06' THEN 'require_status_check_sources'
        WHEN 'SC-07' THEN 'dismiss_stale_approvals'
        WHEN 'SC-08' THEN 'require_last_push_approval'
        WHEN 'SC-09' THEN 'require_signed_commits'
        WHEN 'SC-11' THEN 'default_workflow_permissions'
        WHEN 'SC-12' THEN 'workflow_review_approval'
        WHEN 'SC-13' THEN 'allowed_actions'
        WHEN 'SC-14' THEN 'actions_sha_pinning'
        WHEN 'SC-15' THEN 'fork_secrets'
        WHEN 'SC-16' THEN 'fork_write_token'
        WHEN 'SC-17' THEN 'fork_workflow_approval'
        WHEN 'SC-18' THEN 'approved_write_deploy_keys'
        WHEN 'SC-19' THEN 'repository_visibility'
        WHEN 'SC-20' THEN 'secure_webhook_transport'
        WHEN 'SC-21' THEN 'secret_scanning_enabled'
        WHEN 'SC-22' THEN 'push_protection_enabled'
        WHEN 'SC-23' THEN 'dependabot_alert_age'
        WHEN 'SC-24' THEN 'code_scanning_analysis_freshness' END;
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
              ELSE p_required IS NULL AND jsonb_typeof(p_evidence -> 'catalogExpected') = 'object'
                  AND j.input_snapshot -> 'catalogRequirement' = p_evidence -> 'catalogExpected'
          END
          AND CASE published_check
              WHEN 'SC-02' THEN true
              WHEN 'SC-10' THEN
                  (p_observed IS NULL AND p_verdict = 'Inconclusive' AND NOT p_complete)
                  OR (p_observed IS NULL AND p_verdict = 'NotApplicable' AND p_complete)
                  OR (p_observed = 0 AND p_verdict = 'Satisfied' AND p_complete)
                  OR (p_observed > 0 AND p_verdict = 'Violated')
              ELSE CASE WHEN published_check IN ('SC-01', 'SC-03') THEN
                  (p_observed IS NULL AND p_verdict = 'Inconclusive')
                  OR (p_observed = 1 AND p_verdict = 'Satisfied')
                  OR (p_observed = 0 AND p_verdict = 'Violated')
              ELSE p_observed IS NULL AND (
                  (p_verdict = 'Inconclusive' AND NOT p_complete)
                  OR (p_verdict = 'Satisfied' AND p_evidence -> 'catalogObserved' <> 'null'::jsonb)
                  OR (p_verdict = 'NotApplicable' AND p_complete AND published_check ~ '^SC-(1[1-9]|2[0-3])$')
                  OR (p_verdict = 'Violated' AND (p_complete OR published_check IN ('SC-18', 'SC-20', 'SC-23'))
                      AND p_evidence -> 'catalogObserved' <> 'null'::jsonb))
              END
          END
          AND j.input_snapshot #> '{target,repositoryId}' = to_jsonb(p_repository)
          AND j.resolved_branches ->> CAST(p_repository AS text) = p_branch
          AND (p_branch = 'repository') = (published_check ~ '^SC-(1[1-9]|2[0-3])$')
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
        CASE WHEN published_check IN ('SC-01', 'SC-02', 'SC-03', 'SC-10')
            THEN CASE WHEN p_required IS NULL THEN 'true'::jsonb ELSE to_jsonb(p_required) END
            ELSE p_evidence -> 'catalogExpected' END,
        CASE WHEN published_check IN ('SC-01', 'SC-03') THEN to_jsonb(p_observed = 1)
             WHEN published_check IN ('SC-02', 'SC-10') THEN to_jsonb(p_observed)
             ELSE nullif(p_evidence -> 'catalogObserved', 'null'::jsonb) END);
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

CREATE OR REPLACE FUNCTION %1$I.record_finding_occurrences() RETURNS trigger
LANGUAGE plpgsql SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
DECLARE
    result record;
    proof record;
    existing finding%%ROWTYPE;
    tracked_id uuid;
BEGIN
    FOR result IN
        SELECT r.check_result_id, r.assessment_id, r.check_code, r.target_key,
            (a.effective_scope ->> 'repositoryId')::bigint AS repository_id,
            a.collection_started_at, a.collection_finished_at,
            j.input_snapshot ? 'reverificationBaselineId' AS is_reverification
        FROM (SELECT DISTINCT check_result_id, assessment_id FROM published_links) l
        JOIN check_result r USING (check_result_id, assessment_id)
        JOIN assessment a USING (assessment_id)
        JOIN work_job j ON j.job_id = a.job_id
        WHERE r.verdict = 'Violated' AND r.target_key = a.effective_scope ->> 'branch'
    LOOP
        FOR proof IN
            SELECT selected.* FROM (
                SELECT CASE WHEN result.target_key = 'repository' THEN 'repository' ELSE 'branch' END AS subject, e.evidence_id
                FROM finding_result_evidence(result.check_result_id) e
                WHERE (result.check_code IN ('SC-01', 'SC-02', 'SC-03') AND e.source_kind IN ('ClassicProtection', 'Rulesets'))
                    OR (result.check_code ~ '^SC-(0[4-9]|1[1-9]|2[0-4])$'
                        AND e.source_kind = 'CatalogDecision' AND e.fields ->> 'verdict' = 'Violated')
                ORDER BY (e.coverage_limitation IS NOT NULL), e.collected_at DESC, e.evidence_id
                LIMIT 1
            ) selected
            UNION ALL
            SELECT selected.* FROM (
                SELECT DISTINCT ON (actor_proof.subject) actor_proof.subject, actor_proof.evidence_id
                FROM (
                    SELECT finding_ruleset_subject(e.fields, actor) AS subject, e.evidence_id, e.collected_at
                    FROM finding_result_evidence(result.check_result_id) e
                    CROSS JOIN LATERAL jsonb_array_elements(CASE
                        WHEN jsonb_typeof(e.fields -> 'bypassActors') = 'array' THEN e.fields -> 'bypassActors'
                        ELSE '[]'::jsonb END) actor
                    WHERE result.check_code = 'SC-10' AND e.source_kind = 'RulesetBypass'
                        AND e.fields ->> 'listState' = 'Visible' AND actor ->> 'outcome' = 'Violated'
                ) actor_proof
                ORDER BY actor_proof.subject, actor_proof.collected_at DESC, actor_proof.evidence_id
            ) selected
            ORDER BY subject, evidence_id
        LOOP
            INSERT INTO finding (github_repository_id, check_code, scope_kind, scope_key, subject_key,
                last_applied_result_id, last_applied_observed_at)
            VALUES (result.repository_id, result.check_code,
                CASE WHEN result.target_key = 'repository' THEN 'Repository' ELSE 'Branch' END, result.target_key, proof.subject,
                result.check_result_id, result.collection_finished_at)
            ON CONFLICT (github_repository_id, check_code, scope_kind, scope_key, subject_key) DO NOTHING
            RETURNING finding_id INTO tracked_id;

            IF tracked_id IS NOT NULL THEN
                INSERT INTO finding_event (finding_id, event_kind, status, assessment_id)
                VALUES (tracked_id, 'Opened', 'Open', result.assessment_id);
            ELSE
                SELECT * INTO STRICT existing FROM finding
                WHERE github_repository_id = result.repository_id AND check_code = result.check_code
                    AND scope_kind = CASE WHEN result.target_key = 'repository' THEN 'Repository' ELSE 'Branch' END
                    AND scope_key = result.target_key AND subject_key = proof.subject
                FOR UPDATE;
                tracked_id := existing.finding_id;
            END IF;

            INSERT INTO finding_occurrence VALUES
                (tracked_id, result.assessment_id, result.check_result_id, proof.evidence_id)
            ON CONFLICT DO NOTHING;
            IF FOUND AND existing.finding_id = tracked_id AND NOT result.is_reverification
                AND result.collection_started_at > existing.last_applied_observed_at THEN
                UPDATE finding SET last_applied_result_id = result.check_result_id,
                    last_applied_observed_at = result.collection_finished_at,
                    follow_up_version = follow_up_version + 1,
                    status = CASE WHEN status IN ('Open', 'InProgress') THEN status ELSE 'Open' END
                WHERE finding_id = tracked_id;
                IF existing.status NOT IN ('Open', 'InProgress') THEN
                    INSERT INTO finding_event (finding_id, event_kind, status, assessment_id)
                    VALUES (tracked_id, 'Reopened', 'Open', result.assessment_id);
                END IF;
            END IF;
        END LOOP;
    END LOOP;
    RETURN NULL;
END;
$body$;

CREATE OR REPLACE FUNCTION %1$I.reverification_resolution_evidence(p_result uuid, p_check text, p_expected jsonb,
    p_subject text, p_complete boolean) RETURNS uuid
LANGUAGE sql STABLE SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT e.evidence_id FROM finding_result_evidence(p_result) e
    WHERE CASE p_check
        WHEN 'SC-01' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.fields -> 'pullRequestRequired' = 'true'::jsonb
            WHEN 'Rulesets' THEN e.fields #> '{pullRequestRules,0}' IS NOT NULL END
        WHEN 'SC-03' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.fields -> 'forcePushBlocked' = 'true'::jsonb
            WHEN 'Rulesets' THEN e.fields #> '{nonFastForwardRules,0}' IS NOT NULL END
        WHEN 'SC-02' THEN CASE e.source_kind
            WHEN 'ClassicProtection' THEN e.coverage_limitation IS NULL
                AND jsonb_typeof(e.fields -> 'requiredApprovingReviewCount') = 'number'
                AND e.fields -> 'requiredApprovingReviewCount' >= p_expected
            WHEN 'Rulesets' THEN EXISTS (SELECT 1 FROM jsonb_array_elements(
                CASE WHEN jsonb_typeof(e.fields) = 'array' THEN e.fields ELSE '[]'::jsonb END) rule
                WHERE rule ->> 'type' = 'pull_request' AND rule ->> 'exclusionReason' IS NULL
                    AND jsonb_typeof(rule -> 'requiredApprovingReviewCount') = 'number'
                    AND rule -> 'requiredApprovingReviewCount' >= p_expected) END
        WHEN 'SC-10' THEN NOT EXISTS (
            SELECT 1 FROM finding_result_evidence(p_result) d
            WHERE d.coverage_limitation = 'RulesetChangedDuringCollection'
        ) AND CASE e.source_kind
            WHEN 'RulesetBypass' THEN e.fields ->> 'listState' = 'Visible'
                AND finding_ruleset_subject(e.fields, '{}'::jsonb)::jsonb -> 0 = p_subject::jsonb -> 0
                AND finding_ruleset_subject(e.fields, '{}'::jsonb)::jsonb -> 1 = p_subject::jsonb -> 1
                AND e.fields -> 'rulesetId' = p_subject::jsonb -> 2
                AND (EXISTS (SELECT 1 FROM jsonb_array_elements(
                    CASE WHEN jsonb_typeof(e.fields -> 'bypassActors') = 'array'
                        THEN e.fields -> 'bypassActors' ELSE '[]'::jsonb END) actor
                    WHERE finding_ruleset_subject(e.fields, actor) = p_subject AND actor ->> 'outcome' = 'Satisfied')
                OR (e.coverage_limitation IS NULL AND jsonb_typeof(e.fields -> 'bypassActors') = 'array'
                    AND NOT EXISTS (SELECT 1 FROM jsonb_array_elements(e.fields -> 'bypassActors') actor
                        WHERE finding_ruleset_subject(e.fields, actor) = p_subject)))
            WHEN 'Rulesets' THEN p_complete AND NOT EXISTS (
                SELECT 1 FROM finding_result_evidence(p_result) d WHERE d.source_kind = 'RulesetBypass'
                    AND finding_ruleset_subject(d.fields, '{}'::jsonb)::jsonb -> 0 = p_subject::jsonb -> 0
                    AND finding_ruleset_subject(d.fields, '{}'::jsonb)::jsonb -> 1 = p_subject::jsonb -> 1
                    AND d.fields -> 'rulesetId' = p_subject::jsonb -> 2)
            END
        ELSE p_check ~ '^SC-(0[4-9]|1[1-9]|2[0-4])$'
            AND e.source_kind = 'CatalogDecision' AND e.fields ->> 'verdict' = 'Satisfied'
            AND e.fields -> 'expected' = p_expected
        END
    ORDER BY (e.source_kind = 'RulesetBypass') DESC, e.collected_at DESC, e.evidence_id
    LIMIT 1
$body$;
    $definition$, tenant_schema);
END;
$migration$;
