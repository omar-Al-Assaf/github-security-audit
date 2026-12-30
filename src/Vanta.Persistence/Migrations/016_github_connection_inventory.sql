ALTER TABLE github_connection ADD COLUMN owner_login text, ADD COLUMN verified_at timestamptz,
    ADD COLUMN repository_inventory jsonb CHECK (repository_inventory IS NULL OR jsonb_typeof(repository_inventory) = 'array'),
    ADD COLUMN revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.disable_github_connection(p_connection uuid, p_owner bigint)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $disconnect$
BEGIN
    PERFORM FROM github_connection WHERE connection_id = p_connection AND github_organization_id = p_owner FOR UPDATE;
    IF NOT FOUND THEN
        RETURN false;
    END IF;
    UPDATE github_connection SET status = 'Disabled' WHERE connection_id = p_connection AND status = 'Active';
    WITH cancelled AS (
        UPDATE work_job SET status = 'Cancelled', finished_at = clock_timestamp(), available_at = NULL,
            lease_until = NULL, deadline_at = NULL, active_attempt_no = NULL, reason_code = 'ConnectionDisconnected'
        WHERE connection_id = p_connection AND status IN ('Queued', 'Running', 'RetryWaiting')
        RETURNING job_id, attempt_count, finished_at
    )
    UPDATE job_attempt a SET status = 'Cancelled', ended_at = c.finished_at, reason_code = 'ConnectionDisconnected'
    FROM cancelled c WHERE a.job_id = c.job_id AND a.attempt_no = c.attempt_count AND a.status = 'Running';
    RETURN true;
END;
$disconnect$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.cancel_jobs_outside_github_scope(p_connection uuid, p_owner bigint, p_actor uuid)
RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $cancel$
    WITH cancelled AS (
        UPDATE work_job j SET status = 'Cancelled', finished_at = clock_timestamp(), available_at = NULL,
            lease_until = NULL, deadline_at = NULL, active_attempt_no = NULL, reason_code = 'RepositoryAccessRevoked'
        FROM github_connection c WHERE c.connection_id = p_connection AND c.github_organization_id = p_owner
          AND j.connection_id = c.connection_id AND j.status IN ('Queued', 'Running', 'RetryWaiting')
          AND (to_jsonb(c.installation_id) IS DISTINCT FROM j.input_snapshot -> 'installationId'
               OR NOT (c.repository_access @> jsonb_build_array(j.input_snapshot #> '{target,repositoryId}')))
        RETURNING j.job_id, j.attempt_count, j.finished_at
    ), audited AS (
        INSERT INTO tenant_audit_event (connection_id, actor_account_id, action, target_kind, target_key)
        SELECT connection_id, p_actor, 'update_github_inventory', 'github_connection', connection_id::text
        FROM github_connection WHERE connection_id = p_connection AND github_organization_id = p_owner
    )
    UPDATE job_attempt a SET status = 'Cancelled', ended_at = c.finished_at, reason_code = 'RepositoryAccessRevoked'
    FROM cancelled c WHERE a.job_id = c.job_id AND a.attempt_no = c.attempt_count AND a.status = 'Running';
$cancel$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.replace_github_installation(p_connection uuid, p_owner bigint, p_revision bigint, p_installation bigint)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path TO pg_catalog, %1$I, pg_temp AS $replace$
BEGIN
    UPDATE github_connection SET installation_id = p_installation WHERE connection_id = p_connection
      AND github_organization_id = p_owner AND revision = p_revision AND status = 'Active';
    RETURN FOUND;
END;
$replace$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.replace_github_installation(uuid, bigint, bigint, bigint) FROM PUBLIC', tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.cancel_jobs_outside_github_scope(uuid, bigint, uuid) FROM PUBLIC', tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.disable_github_connection(uuid, bigint) FROM PUBLIC', tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_inventory_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_inventory_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT INSERT (connection_id, github_organization_id, installation_id, status,
        repository_access, owner_login, verified_at, repository_inventory) ON github_connection TO %I', web_role);
    EXECUTE format('GRANT UPDATE (repository_access, owner_login, verified_at, repository_inventory, revision) ON github_connection TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION replace_github_installation(uuid, bigint, bigint, bigint) TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION cancel_jobs_outside_github_scope(uuid, bigint, uuid) TO %I', web_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION disable_github_connection(uuid, bigint) TO %I, %I', web_role, worker_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
