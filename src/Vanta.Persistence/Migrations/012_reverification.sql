ALTER TABLE assessment ADD UNIQUE (job_id, assessment_id);

CREATE TABLE reverification (
    job_id uuid PRIMARY KEY REFERENCES work_job (job_id),
    baseline_assessment_id uuid NOT NULL REFERENCES assessment (assessment_id),
    new_assessment_id uuid,
    checkpoint jsonb CHECK (checkpoint IS NULL OR jsonb_typeof(checkpoint) = 'object'),
    FOREIGN KEY (job_id, new_assessment_id) REFERENCES assessment (job_id, assessment_id),
    CHECK (baseline_assessment_id IS DISTINCT FROM new_assessment_id)
);

CREATE TABLE reverification_finding (
    job_id uuid NOT NULL REFERENCES reverification (job_id),
    finding_id uuid NOT NULL REFERENCES finding (finding_id),
    follow_up_version bigint NOT NULL CHECK (follow_up_version > 0),
    outcome text CHECK (outcome IN ('Resolved', 'StillViolated', 'Inconclusive')),
    reason text,
    applied boolean,
    check_result_id uuid,
    evidence_id uuid,
    PRIMARY KEY (job_id, finding_id),
    FOREIGN KEY (check_result_id, evidence_id) REFERENCES check_result_evidence (check_result_id, evidence_id),
    CHECK (outcome IS NULL OR check_result_id IS NOT NULL AND applied IS NOT NULL),
    CHECK (outcome NOT IN ('Resolved', 'StillViolated') OR evidence_id IS NOT NULL)
);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.save_reverification_checkpoint(p_job uuid, p_attempt integer, p_data jsonb)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
DECLARE current_attempt work_job%%ROWTYPE;
BEGIN
    SELECT * INTO current_attempt FROM work_job WHERE job_id = p_job AND status = 'Running'
        AND active_attempt_no = p_attempt FOR UPDATE;
    IF NOT FOUND OR current_attempt.lease_until <= clock_timestamp()
        OR current_attempt.deadline_at <= clock_timestamp() THEN
        RETURN false;
    END IF;
    UPDATE reverification SET checkpoint = p_data WHERE job_id = p_job AND checkpoint IS NULL;
    RETURN FOUND;
END;
$body$;
REVOKE ALL ON FUNCTION %1$I.save_reverification_checkpoint(uuid, integer, jsonb) FROM PUBLIC;

CREATE FUNCTION %1$I.clear_reverification_checkpoint() RETURNS trigger
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
BEGIN
    UPDATE reverification SET checkpoint = NULL WHERE job_id = NEW.job_id AND checkpoint IS NOT NULL;
    RETURN NULL;
END;
$body$;
REVOKE ALL ON FUNCTION %1$I.clear_reverification_checkpoint() FROM PUBLIC;

CREATE FUNCTION %1$I.reverification_resolution_evidence(p_result uuid, p_check text, p_expected jsonb,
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
        END
    ORDER BY (e.source_kind = 'RulesetBypass') DESC, e.collected_at DESC, e.evidence_id
    LIMIT 1
$body$;

CREATE FUNCTION %1$I.apply_reverification() RETURNS trigger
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
            a.effective_scope = previous.effective_scope AND a.policy_version_id = previous.policy_version_id
                AND a.evaluator_version = previous.evaluator_version AND r.check_code = before.check_code
                AND r.question_key = before.question_key AND r.target_key = before.target_key
                AND r.expected = before.expected AS equivalent
        FROM (SELECT DISTINCT check_result_id, assessment_id FROM published_links) l
        JOIN check_result r USING (check_result_id, assessment_id)
        JOIN assessment a USING (assessment_id)
        JOIN reverification rv ON rv.job_id = a.job_id AND rv.new_assessment_id IS NULL
        JOIN assessment previous ON previous.assessment_id = rv.baseline_assessment_id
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

CREATE TRIGGER clear_reverification_checkpoint
AFTER UPDATE OF status ON work_job
FOR EACH ROW WHEN (OLD.status IS DISTINCT FROM NEW.status AND NEW.status IN ('Completed', 'Partial', 'Failed', 'Cancelled'))
EXECUTE FUNCTION clear_reverification_checkpoint();

CREATE TRIGGER check_result_evidence_20_reverification
AFTER INSERT ON check_result_evidence
REFERENCING NEW TABLE AS published_links
FOR EACH STATEMENT EXECUTE FUNCTION apply_reverification();

-- Run as the tenant schema owner with distinct, non-owner runtime roles.
CREATE OR REPLACE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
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
    EXECUTE format('GRANT SELECT ON finding, finding_occurrence, finding_event, reverification_finding TO %I', web_role);
    EXECUTE format('GRANT SELECT (job_id, baseline_assessment_id, new_assessment_id) ON reverification TO %I', web_role);
    EXECUTE format('GRANT INSERT (job_id, baseline_assessment_id) ON reverification TO %I', web_role);
    EXECUTE format('GRANT INSERT (job_id, finding_id, follow_up_version) ON reverification_finding TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION update_finding_follow_up(uuid, bigint, uuid, text, text, uuid, text) TO %I', web_role);
    EXECUTE format('GRANT SELECT (job_id, checkpoint) ON reverification TO %I', worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION save_reverification_checkpoint(uuid, integer, jsonb) TO %I', worker_role);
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

