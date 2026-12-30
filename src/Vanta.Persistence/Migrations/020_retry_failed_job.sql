ALTER TABLE work_job ADD COLUMN retry_of_job_id uuid REFERENCES work_job (job_id),
    ADD CONSTRAINT work_job_retry_origin CHECK (retry_of_job_id IS DISTINCT FROM job_id);
CREATE INDEX work_job_retry_origin_lookup ON work_job (retry_of_job_id) WHERE retry_of_job_id IS NOT NULL;

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.retry_failed_job(p_previous uuid, p_account uuid, p_membership uuid, p_version bigint, p_key uuid)
RETURNS TABLE(job_id uuid, kind text)
LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $retry$
DECLARE
    previous work_job%%ROWTYPE;
    installation bigint;
    enqueued uuid;
BEGIN
    IF p_account IS NULL OR p_membership IS NULL OR p_version IS NULL OR p_version <= 0
        OR p_key IS NULL OR p_key = '00000000-0000-0000-0000-000000000000' THEN
        RETURN;
    END IF;
    SELECT j.* INTO previous FROM work_job j WHERE j.job_id = p_previous AND j.status = 'Failed';
    IF NOT FOUND THEN
        RETURN;
    END IF;
    RETURN QUERY SELECT j.job_id, j.kind FROM work_job j
    WHERE j.retry_of_job_id = p_previous AND j.requester_account_id = p_account AND j.request_key = p_key;
    IF FOUND THEN
        RETURN;
    END IF;
    SELECT c.installation_id INTO installation FROM github_connection c
    WHERE c.connection_id = previous.connection_id AND c.status = 'Active'
        AND to_jsonb(c.github_organization_id) = previous.input_snapshot -> 'gitHubOrganizationId'
        AND c.repository_access @> jsonb_build_array(previous.input_snapshot #> '{target,repositoryId}')
    FOR SHARE OF c;
    IF NOT FOUND THEN
        RETURN;
    END IF;

    INSERT INTO work_job AS j (job_id, kind, connection_id, scope_id, policy_version_id, requester_account_id,
        membership_id, operation, authorization_version, request_key, request_fingerprint,
        input_snapshot, resolved_branches, retry_of_job_id)
    VALUES (gen_random_uuid(), previous.kind, previous.connection_id, previous.scope_id, previous.policy_version_id,
        p_account, p_membership, previous.operation, p_version, p_key,
        sha256(convert_to('retry/' || previous.job_id::text, 'UTF8')),
        (previous.input_snapshot - 'scopeRunId') || jsonb_build_object('installationId', installation),
        previous.resolved_branches, previous.job_id)
    ON CONFLICT DO NOTHING
    RETURNING j.job_id INTO enqueued;
    IF enqueued IS NULL THEN
        RETURN QUERY SELECT j.job_id, j.kind FROM work_job j
        WHERE j.retry_of_job_id = p_previous AND j.requester_account_id = p_account AND j.request_key = p_key;
        RETURN;
    END IF;

    IF previous.kind = 'RepairPlan' THEN
        INSERT INTO repair_plan (job_id, baseline_assessment_id, objective_version_id)
        SELECT enqueued, p.baseline_assessment_id, p.objective_version_id FROM repair_plan p WHERE p.job_id = previous.job_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Missing inputs for the failed repair plan';
        END IF;
    ELSIF previous.input_snapshot ? 'reverificationBaselineId' THEN
        INSERT INTO reverification (job_id, baseline_assessment_id, repair_plan_id)
        SELECT enqueued, r.baseline_assessment_id, r.repair_plan_id FROM reverification r WHERE r.job_id = previous.job_id;
        IF NOT FOUND THEN
            RAISE EXCEPTION 'Missing inputs for the failed reverification';
        END IF;
        INSERT INTO reverification_finding (job_id, finding_id, follow_up_version)
        SELECT enqueued, f.finding_id, f.follow_up_version
        FROM reverification_finding old JOIN finding f USING (finding_id) WHERE old.job_id = previous.job_id;
    END IF;
    INSERT INTO tenant_audit_event (connection_id, actor_account_id, action, target_kind, target_key)
    VALUES (previous.connection_id, p_account, 'retry_job', 'work_job', previous.job_id::text || '/' || enqueued::text);
    RETURN QUERY SELECT enqueued, previous.kind;
END;
$retry$;

REVOKE ALL ON FUNCTION %1$I.retry_failed_job(uuid, uuid, uuid, bigint, uuid) FROM PUBLIC;
    $definition$, tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_retry_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_retry_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT SELECT (retry_of_job_id) ON work_job TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION retry_failed_job(uuid, uuid, uuid, bigint, uuid) TO %I', web_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
