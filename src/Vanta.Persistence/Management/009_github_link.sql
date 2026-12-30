ALTER TABLE github_link_registry DROP CONSTRAINT github_link_registry_status_check,
    ADD CHECK (status IN ('Reserved', 'Active', 'Disconnecting')),
    ADD COLUMN reservation_expires_at timestamptz,
    ADD CHECK ((status = 'Reserved') = (reservation_expires_at IS NOT NULL));

CREATE TABLE github_link_attempt (
    attempt_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    account_id uuid NOT NULL REFERENCES account (account_id),
    expires_at timestamptz NOT NULL DEFAULT statement_timestamp() + interval '10 minutes',
    proof jsonb CHECK (proof IS NULL OR jsonb_typeof(proof) = 'array')
);

DO $migration$
DECLARE management_schema name := pg_catalog.current_schema();
BEGIN
    EXECUTE pg_catalog.format($definition$
CREATE FUNCTION %1$I.settle_github_link(p_org uuid, p_connection uuid, p_owner bigint, p_status text, p_saved boolean)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER
SET search_path TO pg_catalog, %1$I, pg_temp AS $settle$
BEGIN
    IF p_status = 'Reserved' AND p_saved THEN
        WITH activated AS (
            UPDATE github_link_registry SET status = 'Active', reservation_expires_at = NULL
            WHERE organization_id = p_org AND connection_id = p_connection AND github_organization_id = p_owner
              AND status = 'Reserved' AND reservation_expires_at <= clock_timestamp() RETURNING connection_id
        )
        INSERT INTO management_audit_event (organization_id, actor_account_id, action, target_kind, target_key)
        SELECT p_org, a.account_id, 'connect_github', 'github_connection', p_connection::text
        FROM activated r JOIN github_link_attempt a ON a.attempt_id = r.connection_id;
    ELSIF (p_status = 'Reserved' AND NOT p_saved) OR (p_status = 'Disconnecting' AND p_saved) THEN
        DELETE FROM github_link_registry
        WHERE organization_id = p_org AND connection_id = p_connection AND github_organization_id = p_owner
          AND status = p_status AND (status = 'Disconnecting' OR reservation_expires_at <= clock_timestamp());
    ELSE
        RETURN false;
    END IF;
    RETURN FOUND;
END;
$settle$;
    $definition$, management_schema);
    EXECUTE pg_catalog.format('REVOKE ALL ON FUNCTION %I.settle_github_link(uuid, uuid, bigint, text, boolean) FROM PUBLIC', management_schema);
END;
$migration$;
