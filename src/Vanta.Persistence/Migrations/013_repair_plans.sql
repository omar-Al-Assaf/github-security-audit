ALTER TABLE work_job DROP CONSTRAINT work_job_kind_check,
    ADD CHECK (kind IN ('Assessment', 'RepairPlan'));

CREATE TABLE repair_objective_version (
    objective_version_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    repository_id bigint NOT NULL CHECK (repository_id > 0),
    branch text NOT NULL CHECK (branch LIKE 'refs/heads/_%'),
    revision integer NOT NULL CHECK (revision > 0),
    approved_by uuid NOT NULL,
    approved_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    specification jsonb NOT NULL CHECK (jsonb_typeof(specification) = 'object'),
    UNIQUE (repository_id, branch, revision)
);

CREATE TABLE repair_plan (
    job_id uuid PRIMARY KEY,
    job_kind text NOT NULL DEFAULT 'RepairPlan' CHECK (job_kind = 'RepairPlan'),
    baseline_assessment_id uuid NOT NULL REFERENCES assessment,
    objective_version_id uuid NOT NULL REFERENCES repair_objective_version,
    result jsonb CHECK (result IS NULL OR jsonb_typeof(result) = 'object'),
    FOREIGN KEY (job_id, job_kind) REFERENCES work_job (job_id, kind),
    UNIQUE (job_id, baseline_assessment_id)
);
CREATE INDEX repair_plan_baseline ON repair_plan (baseline_assessment_id);

ALTER TABLE reverification ADD COLUMN repair_plan_id uuid,
    ADD FOREIGN KEY (repair_plan_id, baseline_assessment_id) REFERENCES repair_plan (job_id, baseline_assessment_id);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.read_repair_basis(p_job uuid)
RETURNS TABLE(check_code text, verdict text, observed jsonb, expected jsonb) LANGUAGE sql STABLE SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT r.check_code, r.verdict, r.observed, r.expected FROM repair_plan p
    JOIN check_result r ON r.assessment_id = p.baseline_assessment_id
    JOIN assessment a ON a.assessment_id = p.baseline_assessment_id
    JOIN repair_objective_version v ON v.objective_version_id = p.objective_version_id
    JOIN work_job j ON j.job_id = p.job_id
    WHERE p.job_id = p_job AND to_jsonb(v.repository_id) = a.effective_scope -> 'repositoryId'
        AND v.branch = a.effective_scope ->> 'branch'
        AND j.input_snapshot #> '{target,repositoryId}' = a.effective_scope -> 'repositoryId'
        AND j.resolved_branches ->> v.repository_id::text = v.branch
$body$;
REVOKE ALL ON FUNCTION %1$I.read_repair_basis(uuid) FROM PUBLIC;

CREATE FUNCTION %1$I.publish_repair_plan(p_job uuid, p_attempt integer, p_result jsonb) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
DECLARE saved_at timestamptz;
BEGIN
    IF jsonb_typeof(p_result) IS DISTINCT FROM 'object'
        OR coalesce(p_result ->> 'status', '') NOT IN (
            'Repaired', 'AlreadySatisfied', 'Incomplete', 'Unsupported', 'Contradictory', 'NoPlanInDomain', 'BudgetExpired') THEN
        RETURN false;
    END IF;

    WITH active_connection AS MATERIALIZED (
        SELECT c.connection_id FROM work_job j JOIN github_connection c USING (connection_id)
        WHERE j.job_id = p_job AND j.kind = 'RepairPlan' AND c.status = 'Active'
            AND to_jsonb(c.github_organization_id) = j.input_snapshot -> 'gitHubOrganizationId'
            AND to_jsonb(c.installation_id) = j.input_snapshot -> 'installationId'
            AND c.repository_access @> jsonb_build_array(j.input_snapshot #> '{target,repositoryId}')
        FOR SHARE OF c
    ), active_job AS MATERIALIZED (
        SELECT j.job_id, j.lease_until, j.deadline_at
        FROM work_job j JOIN active_connection c USING (connection_id) JOIN repair_plan p USING (job_id)
        WHERE j.job_id = p_job AND j.status = 'Running' AND j.active_attempt_no = p_attempt AND p.result IS NULL
        FOR UPDATE OF j
    )
    UPDATE work_job j SET status = 'Completed',
        finished_at = clock_timestamp(), active_attempt_no = NULL, lease_until = NULL, deadline_at = NULL
    FROM active_job a WHERE j.job_id = a.job_id AND a.lease_until > clock_timestamp()
        AND a.deadline_at > clock_timestamp()
    RETURNING j.finished_at INTO saved_at;
    IF NOT FOUND THEN
        RETURN false;
    END IF;

    UPDATE job_attempt SET status = 'Completed', ended_at = saved_at WHERE job_id = p_job AND attempt_no = p_attempt;
    UPDATE repair_plan SET result = p_result WHERE job_id = p_job;
    RETURN true;
END;
$body$;
REVOKE ALL ON FUNCTION %1$I.publish_repair_plan(uuid, integer, jsonb) FROM PUBLIC;

-- Compare effective requirements instead of unrelated changes to the policy document.
CREATE OR REPLACE FUNCTION %1$I.apply_reverification() RETURNS trigger
LANGUAGE plpgsql SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
DECLARE
    comparison record;
    target record;
    proof uuid;
    judgment text;
    decision_reason text;
    next_status text;
    applied_update boolean;
BEGIN
    FOR comparison IN
        SELECT a.job_id, a.assessment_id, r.check_result_id, r.check_code, r.verdict, r.expected,
            a.collection_started_at, a.collection_finished_at, a.coverage -> 'complete' = 'true'::jsonb AS complete,
            a.effective_scope = previous.effective_scope
                AND a.evaluator_version = previous.evaluator_version AND r.check_code = before.check_code
                AND r.question_key = before.question_key AND r.target_key = before.target_key
                AND r.expected = before.expected
                AND (r.check_code <> 'SC-10' OR
                    (current_job.input_snapshot -> 'approvedBypassActors') IS NOT DISTINCT FROM
                    (baseline_job.input_snapshot -> 'approvedBypassActors')) AS equivalent
        FROM (SELECT DISTINCT check_result_id, assessment_id FROM published_links) l
        JOIN check_result r USING (check_result_id, assessment_id)
        JOIN assessment a USING (assessment_id)
        JOIN reverification rv ON rv.job_id = a.job_id AND rv.new_assessment_id IS NULL
        JOIN assessment previous ON previous.assessment_id = rv.baseline_assessment_id
        JOIN work_job current_job ON current_job.job_id = a.job_id
        JOIN work_job baseline_job ON baseline_job.job_id = previous.job_id
        JOIN check_result before ON before.assessment_id = previous.assessment_id
    LOOP
        UPDATE reverification SET new_assessment_id = comparison.assessment_id WHERE job_id = comparison.job_id;
        FOR target IN
            SELECT f.finding_id, f.status, f.subject_key, f.follow_up_version AS current_version,
                t.follow_up_version, f.last_applied_observed_at
            FROM reverification_finding t JOIN finding f USING (finding_id)
            WHERE t.job_id = comparison.job_id ORDER BY f.finding_id FOR UPDATE OF f
        LOOP
            judgment := 'Inconclusive';
            decision_reason := 'InsufficientEvidence';
            applied_update := false;
            proof := NULL;
            IF NOT comparison.equivalent THEN
                decision_reason := 'NonEquivalentAssessment';
            ELSE
                SELECT primary_evidence_id INTO proof FROM finding_occurrence
                WHERE finding_id = target.finding_id AND assessment_id = comparison.assessment_id;
                IF proof IS NOT NULL THEN
                    judgment := 'StillViolated';
                    decision_reason := 'ViolationConfirmed';
                ELSIF comparison.verdict = 'Satisfied'
                    OR comparison.check_code = 'SC-10' AND comparison.verdict IN ('NotApplicable', 'Violated', 'Inconclusive') THEN
                    proof := reverification_resolution_evidence(comparison.check_result_id, comparison.check_code,
                        comparison.expected, target.subject_key, comparison.complete);
                    IF proof IS NOT NULL THEN
                        judgment := 'Resolved';
                        decision_reason := 'ResolutionConfirmed';
                    END IF;
                END IF;
                IF judgment <> 'Inconclusive' THEN
                    IF target.current_version <> target.follow_up_version THEN
                        decision_reason := 'FollowUpChanged';
                    ELSIF comparison.collection_started_at <= target.last_applied_observed_at THEN
                        decision_reason := 'NewerEvidencePresent';
                    ELSE
                        next_status := CASE WHEN judgment = 'Resolved' THEN 'VerifiedResolved'
                            WHEN target.status IN ('Open', 'InProgress') THEN target.status ELSE 'Open' END;
                        UPDATE finding SET last_applied_result_id = comparison.check_result_id,
                            last_applied_observed_at = comparison.collection_finished_at,
                            follow_up_version = follow_up_version + 1, status = next_status
                        WHERE finding_id = target.finding_id;
                        INSERT INTO finding_event (finding_id, event_kind, status, assessment_id, reverification_job_id)
                        VALUES (target.finding_id, CASE WHEN judgment = 'Resolved' THEN 'VerifiedResolved'
                            WHEN target.status <> next_status THEN 'Reopened' ELSE 'Reverified' END,
                            next_status, comparison.assessment_id, comparison.job_id);
                        applied_update := true;
                    END IF;
                END IF;
            END IF;
            UPDATE reverification_finding SET outcome = judgment, reason = decision_reason, applied = applied_update,
                check_result_id = comparison.check_result_id, evidence_id = proof
            WHERE job_id = comparison.job_id AND finding_id = target.finding_id;
        END LOOP;
    END LOOP;
    RETURN NULL;
END;
$body$;
$definition$, tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_assessment_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_assessment_runtime(web_role, worker_role);
    EXECUTE format('GRANT SELECT ON repair_objective_version, repair_plan TO %I, %I', web_role, worker_role);
    EXECUTE format('GRANT INSERT (repository_id, branch, revision, approved_by, specification)
        ON repair_objective_version TO %I', web_role);
    EXECUTE format('GRANT INSERT (job_id, baseline_assessment_id, objective_version_id) ON repair_plan TO %I', web_role);
    EXECUTE format('GRANT SELECT (repair_plan_id), INSERT (repair_plan_id) ON reverification TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION publish_repair_plan(uuid, integer, jsonb) TO %I', worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION read_repair_basis(uuid) TO %I', worker_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
