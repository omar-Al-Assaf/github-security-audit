-- Project the two SC-17 questions from the published observation contract, including
-- historical assessments. Neither the frozen policy nor the original result is rewritten.
ALTER TABLE check_result ADD COLUMN effective_question text GENERATED ALWAYS AS (
    CASE WHEN check_code <> 'SC-17' THEN question_key
        WHEN jsonb_typeof(observed) = 'boolean' AND expected ? 'privateApproval'
            THEN question_key || '/private'
        WHEN observed ->> 'approvalPolicy' IN ('first_time_contributors_new_to_github',
            'first_time_contributors', 'all_external_contributors') AND expected ? 'publicApproval'
            THEN question_key || '/public'
    END
) VIRTUAL;

-- Preserve the identity and follow-up of unambiguous findings. A legacy finding that
-- mixed both questions stays historical and cannot be auto-resolved by either one.
UPDATE finding f SET subject_key = history.question
FROM (
    SELECT o.finding_id, min(r.effective_question) AS question
    FROM finding_occurrence o JOIN check_result r USING (check_result_id)
    WHERE r.check_code = 'SC-17'
    GROUP BY o.finding_id
    HAVING count(DISTINCT r.effective_question) = 1 AND bool_and(r.effective_question IS NOT NULL)
) history
WHERE f.finding_id = history.finding_id AND f.check_code = 'SC-17' AND f.subject_key = 'repository';

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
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
            a.collection_started_at, a.collection_finished_at, a.job_id, r.effective_question
        FROM (SELECT DISTINCT check_result_id, assessment_id FROM published_links) l
        JOIN check_result r USING (check_result_id, assessment_id)
        JOIN assessment a USING (assessment_id)
        WHERE r.verdict = 'Violated' AND r.target_key = a.effective_scope ->> 'branch'
    LOOP
        FOR proof IN
            SELECT selected.* FROM (
                SELECT CASE WHEN result.check_code = 'SC-17' THEN result.effective_question
                    WHEN result.target_key = 'repository' THEN 'repository' ELSE 'branch' END AS subject, e.evidence_id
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
            -- Only selected findings are handled by the subsequent reverification trigger.
            IF FOUND AND existing.finding_id = tracked_id
                AND result.collection_started_at > existing.last_applied_observed_at
                AND NOT EXISTS (SELECT FROM reverification_finding t
                    WHERE t.job_id = result.job_id AND t.finding_id = tracked_id) THEN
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
        SELECT a.job_id, a.assessment_id, r.check_result_id, r.check_code, r.verdict, r.expected, r.effective_question,
            a.collection_started_at, a.collection_finished_at, a.coverage -> 'complete' = 'true'::jsonb AS complete,
            a.effective_scope = previous.effective_scope
                AND a.evaluator_version = previous.evaluator_version AND r.check_code = before.check_code
                AND r.effective_question = before.effective_question AND r.target_key = before.target_key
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
        -- A different fork question may already have locked its own finding. Do not
        -- take a second, unnecessary lock on the original subject in reverse order.
        IF comparison.equivalent IS NOT TRUE THEN
            UPDATE reverification_finding SET outcome = 'Inconclusive', applied = false,
                reason = CASE WHEN comparison.effective_question IS NULL AND comparison.verdict = 'Inconclusive'
                    THEN 'InsufficientEvidence' ELSE 'NonEquivalentAssessment' END,
                check_result_id = comparison.check_result_id, evidence_id = NULL
            WHERE job_id = comparison.job_id;
            CONTINUE;
        END IF;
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
            IF comparison.check_code = 'SC-17' AND target.subject_key <> comparison.effective_question THEN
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
