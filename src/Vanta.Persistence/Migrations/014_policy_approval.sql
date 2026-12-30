ALTER TABLE policy_version
    ADD COLUMN name text,
    ADD COLUMN approved_by uuid,
    ADD CONSTRAINT policy_version_approval_metadata CHECK (
        (name IS NULL AND approved_by IS NULL) OR
        (name IS NOT NULL AND btrim(name) <> ''
            AND approved_by IS NOT NULL AND approved_by <> '00000000-0000-0000-0000-000000000000')
    );

CREATE TABLE tenant_audit_event (
    audit_event_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    connection_id uuid REFERENCES github_connection (connection_id),
    actor_account_id uuid,
    action text NOT NULL,
    target_kind text NOT NULL,
    target_key text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT statement_timestamp()
);

DO $migration$
DECLARE tenant_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.approve_policy_version(p_approval_id uuid, p_previous uuid, p_name text,
    p_approver uuid, p_requirements jsonb)
RETURNS uuid LANGUAGE sql SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $approval$
    WITH candidate AS (
        SELECT gen_random_uuid() AS policy_id, 1 AS version_number WHERE p_previous IS NULL
        UNION ALL
        SELECT opened.policy_id, opened.version_number + 1
        FROM policy_version opened
        WHERE opened.policy_version_id = p_previous AND opened.version_number < 2147483647
          AND NOT EXISTS (SELECT 1 FROM policy_version newer
              WHERE newer.policy_id = opened.policy_id AND newer.version_number > opened.version_number)
    ), approved AS (
        INSERT INTO policy_version (policy_version_id, policy_id, version_number, requirements, name, approved_by)
        SELECT p_approval_id, policy_id, version_number, p_requirements, btrim(p_name), p_approver
        FROM candidate
        WHERE btrim(p_name) <> '' AND p_approval_id <> '00000000-0000-0000-0000-000000000000'
          AND p_approver <> '00000000-0000-0000-0000-000000000000'
          AND jsonb_typeof(p_requirements) = 'object' AND p_requirements <> '{}'::jsonb
        ON CONFLICT DO NOTHING
        RETURNING policy_version_id, approved_by, approved_at
    ), audited AS (
        INSERT INTO tenant_audit_event (actor_account_id, action, target_kind, target_key, occurred_at)
        SELECT approved_by, 'approve_policy', 'policy_version', policy_version_id::text, approved_at FROM approved
        RETURNING target_key
    )
    SELECT policy_version_id FROM approved JOIN audited ON target_key = policy_version_id::text;
$approval$;
    $definition$, tenant_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.approve_policy_version(uuid, uuid, text, uuid, jsonb) FROM PUBLIC', tenant_schema);
END;
$migration$;

ALTER PROCEDURE grant_sc02_runtime(name, name) RENAME TO grant_policy_baseline_runtime;
CREATE PROCEDURE grant_sc02_runtime(web_role name, worker_role name)
LANGUAGE plpgsql AS $grant$
BEGIN
    CALL grant_policy_baseline_runtime(web_role, worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION approve_policy_version(uuid, uuid, text, uuid, jsonb) TO %I', web_role);
END;
$grant$;
REVOKE ALL ON PROCEDURE grant_sc02_runtime(name, name) FROM PUBLIC;
