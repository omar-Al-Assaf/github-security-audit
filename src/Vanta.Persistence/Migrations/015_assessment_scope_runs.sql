ALTER TABLE work_job ADD COLUMN scope_run_id uuid REFERENCES work_job (job_id);
CREATE INDEX work_job_scope_run ON work_job (scope_run_id) WHERE scope_run_id IS NOT NULL;
CREATE INDEX work_job_scope_recent ON work_job (scope_id, accepted_at DESC, job_id DESC) WHERE scope_run_id = job_id;

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.save_assessment_scope(p_scope uuid, p_revision bigint, p_connection uuid, p_owner bigint,
    p_policy uuid, p_name text, p_selection jsonb, p_actor uuid)
RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $save$
DECLARE saved_revision bigint;
BEGIN
    IF p_revision IS NULL OR p_revision < 0 OR p_actor IS NULL OR btrim(p_name) IS NULL OR btrim(p_name) = ''
        OR p_selection ->> 'branchMode' IS DISTINCT FROM 'Default'
        OR jsonb_typeof(p_selection -> 'repositoryIds') IS DISTINCT FROM 'array' THEN
        RETURN NULL;
    END IF;
    IF jsonb_array_length(p_selection -> 'repositoryIds') NOT BETWEEN 1 AND 500 THEN
        RETURN NULL;
    END IF;

    PERFORM FROM github_connection c
    WHERE c.connection_id = p_connection AND c.github_organization_id = p_owner AND c.status = 'Active'
        AND c.repository_access @> (p_selection -> 'repositoryIds')
    FOR UPDATE;
    IF NOT FOUND THEN
        RETURN NULL;
    END IF;
    PERFORM FROM policy_version WHERE policy_version_id = p_policy FOR SHARE;
    IF NOT FOUND THEN
        RETURN NULL;
    END IF;

    IF p_revision = 0 THEN
        INSERT INTO assessment_scope (scope_id, connection_id, policy_version_id, name, selection)
        VALUES (p_scope, p_connection, p_policy, btrim(p_name), p_selection)
        ON CONFLICT (scope_id) DO NOTHING
        RETURNING revision INTO saved_revision;
    ELSE
        UPDATE assessment_scope SET connection_id = p_connection, policy_version_id = p_policy,
            name = btrim(p_name), selection = p_selection, revision = revision + 1
        WHERE scope_id = p_scope AND revision = p_revision AND revision < 9223372036854775807
        RETURNING revision INTO saved_revision;
    END IF;
    IF saved_revision IS NOT NULL THEN
        INSERT INTO tenant_audit_event (connection_id, actor_account_id, action, target_kind, target_key)
        VALUES (p_connection, p_actor, 'save_assessment_scope', 'assessment_scope', p_scope::text);
    END IF;
    RETURN saved_revision;
END;
$save$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.save_assessment_scope(uuid, bigint, uuid, bigint, uuid, text, jsonb, uuid) FROM PUBLIC', tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_scope_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_scope_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION save_assessment_scope(uuid, bigint, uuid, bigint, uuid, text, jsonb, uuid) TO %I', web_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
