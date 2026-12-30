CREATE TABLE finding (
    finding_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    github_repository_id bigint NOT NULL CHECK (github_repository_id > 0),
    check_code text NOT NULL,
    scope_kind text NOT NULL DEFAULT 'Branch' CHECK (scope_kind = 'Branch'),
    scope_key text NOT NULL CHECK (scope_key LIKE 'refs/heads/_%'),
    subject_key text NOT NULL CHECK (subject_key <> ''),
    status text NOT NULL DEFAULT 'Open'
        CHECK (status IN ('Open', 'InProgress', 'AwaitingVerification', 'AdministrativelyClosed', 'VerifiedResolved')),
    follow_up_version bigint NOT NULL DEFAULT 1 CHECK (follow_up_version > 0),
    assigned_account_id uuid,
    last_applied_result_id uuid NOT NULL REFERENCES check_result (check_result_id),
    last_applied_observed_at timestamptz NOT NULL,
    UNIQUE (github_repository_id, check_code, scope_kind, scope_key, subject_key)
);

CREATE TABLE finding_occurrence (
    finding_id uuid NOT NULL REFERENCES finding (finding_id),
    assessment_id uuid NOT NULL,
    check_result_id uuid NOT NULL,
    primary_evidence_id uuid NOT NULL,
    PRIMARY KEY (finding_id, assessment_id),
    FOREIGN KEY (assessment_id, check_result_id) REFERENCES check_result (assessment_id, check_result_id),
    FOREIGN KEY (check_result_id, primary_evidence_id) REFERENCES check_result_evidence (check_result_id, evidence_id)
);
CREATE INDEX finding_occurrence_assessment ON finding_occurrence (assessment_id, finding_id);

CREATE TABLE finding_event (
    event_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    finding_id uuid NOT NULL REFERENCES finding (finding_id),
    actor_account_id uuid,
    event_kind text NOT NULL,
    status text,
    assigned_account_id uuid,
    reason text,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    assessment_id uuid REFERENCES assessment (assessment_id),
    reverification_job_id uuid REFERENCES work_job (job_id)
);
CREATE INDEX finding_event_history ON finding_event (finding_id, occurred_at DESC, event_id);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.finding_ruleset_subject(p_fields jsonb, p_actor jsonb) RETURNS text
LANGUAGE sql IMMUTABLE SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT jsonb_build_array(p_fields ->> 'sourceType', lower(p_fields ->> 'source'), p_fields -> 'rulesetId',
        p_actor ->> 'actorType', CASE WHEN p_actor ->> 'actorType' IN ('OrganizationAdmin', 'DeployKey', 'EnterpriseOwner')
            THEN 'null'::jsonb ELSE p_actor -> 'actorId' END)::text
$body$;

CREATE FUNCTION %1$I.finding_result_evidence(p_result uuid)
RETURNS TABLE(evidence_id uuid, source_kind text, fields jsonb, coverage_limitation text, collected_at timestamptz)
LANGUAGE sql STABLE SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
    SELECT e.evidence_id, e.source_kind,
        CASE WHEN e.selected_fields ? 'vantaRead' THEN e.selected_fields -> 'values' ELSE e.selected_fields END,
        e.selected_fields #>> '{vantaRead,coverageLimitation}', e.collected_at
    FROM check_result_evidence l JOIN evidence e ON e.evidence_id = l.evidence_id
    WHERE l.check_result_id = p_result
$body$;

CREATE FUNCTION %1$I.record_finding_occurrences() RETURNS trigger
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
                SELECT 'branch' AS subject, e.evidence_id
                FROM finding_result_evidence(result.check_result_id) e
                WHERE result.check_code IN ('SC-01', 'SC-02', 'SC-03')
                    AND e.source_kind IN ('ClassicProtection', 'Rulesets')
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
            INSERT INTO finding (github_repository_id, check_code, scope_key, subject_key,
                last_applied_result_id, last_applied_observed_at)
            VALUES (result.repository_id, result.check_code, result.target_key, proof.subject,
                result.check_result_id, result.collection_finished_at)
            ON CONFLICT (github_repository_id, check_code, scope_kind, scope_key, subject_key) DO NOTHING
            RETURNING finding_id INTO tracked_id;

            IF tracked_id IS NOT NULL THEN
                INSERT INTO finding_event (finding_id, event_kind, status, assessment_id)
                VALUES (tracked_id, 'Opened', 'Open', result.assessment_id);
            ELSE
                SELECT * INTO STRICT existing FROM finding
                WHERE github_repository_id = result.repository_id AND check_code = result.check_code
                    AND scope_kind = 'Branch' AND scope_key = result.target_key AND subject_key = proof.subject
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

CREATE FUNCTION %1$I.update_finding_follow_up(p_finding uuid, p_version bigint, p_actor uuid, p_action text,
    p_status text, p_assignee uuid, p_reason text) RETURNS boolean
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $body$
BEGIN
    IF p_actor IS NULL OR p_action IS NULL OR p_action NOT IN ('Status', 'Assign', 'Comment')
        OR (p_action = 'Status' AND (p_status IS NULL
            OR p_status NOT IN ('Open', 'InProgress', 'AwaitingVerification', 'AdministrativelyClosed')
            OR (p_status = 'AdministrativelyClosed' AND nullif(btrim(p_reason), '') IS NULL)))
        OR (p_action = 'Assign' AND p_assignee IS NULL)
        OR (p_action = 'Comment' AND nullif(btrim(p_reason), '') IS NULL) THEN
        RETURN false;
    END IF;
    UPDATE finding SET follow_up_version = follow_up_version + 1,
        status = CASE WHEN p_action = 'Status' THEN p_status ELSE status END,
        assigned_account_id = CASE WHEN p_action = 'Assign' THEN p_assignee ELSE assigned_account_id END
    WHERE finding_id = p_finding AND follow_up_version = p_version;
    IF NOT FOUND THEN
        RETURN false;
    END IF;
    INSERT INTO finding_event (finding_id, actor_account_id, event_kind, status, assigned_account_id, reason)
    VALUES (p_finding, p_actor, p_action, CASE WHEN p_action = 'Status' THEN p_status END,
        CASE WHEN p_action = 'Assign' THEN p_assignee END, nullif(btrim(p_reason), ''));
    RETURN true;
END;
$body$;
REVOKE ALL ON FUNCTION %1$I.update_finding_follow_up(uuid, bigint, uuid, text, text, uuid, text) FROM PUBLIC;
$definition$, tenant_schema);
END;
$migration$;

CREATE TRIGGER check_result_evidence_10_findings
AFTER INSERT ON check_result_evidence
REFERENCING NEW TABLE AS published_links
FOR EACH STATEMENT EXECUTE FUNCTION record_finding_occurrences();
