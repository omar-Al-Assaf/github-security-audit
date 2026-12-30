CREATE PROCEDURE grant_management_runtime(web_role name, worker_role name, provisioner_role name)
LANGUAGE plpgsql SET search_path FROM CURRENT AS $grant$
BEGIN
    IF web_role IS NULL OR worker_role IS NULL OR provisioner_role IS NULL
        OR web_role = worker_role OR web_role = provisioner_role OR worker_role = provisioner_role THEN
        RAISE EXCEPTION 'Three distinct management runtime roles are required';
    END IF;

    EXECUTE format('GRANT USAGE ON SCHEMA %I TO %I, %I, %I', current_schema(), web_role, worker_role, provisioner_role);
    EXECUTE format('GRANT SELECT ON management_recovery_generation TO %I, %I, %I',
        web_role, worker_role, provisioner_role);

    EXECUTE format('GRANT SELECT, INSERT ON account, organization, membership, session, organization_directory,
        assessment_draft, invitation, management_audit_event, github_link_attempt, github_link_registry TO %I', web_role);
    EXECUTE format('GRANT UPDATE (github_user_id) ON account TO %I', web_role);
    -- PostgreSQL requires an UPDATE grant for Web's SELECT FOR UPDATE on organization.
    EXECUTE format('GRANT UPDATE (name) ON organization TO %I', web_role);
    EXECUTE format('GRANT UPDATE (role, status) ON membership TO %I', web_role);
    EXECUTE format('GRANT UPDATE (last_activity_at, revoked_at) ON session TO %I', web_role);
    EXECUTE format('GRANT UPDATE (active) ON assessment_draft TO %I', web_role);
    EXECUTE format('GRANT UPDATE (status) ON invitation TO %I', web_role);
    EXECUTE format('GRANT UPDATE (proof) ON github_link_attempt TO %I', web_role);
    EXECUTE format('GRANT UPDATE (status, reservation_expires_at) ON github_link_registry TO %I', web_role);
    EXECUTE format('GRANT INSERT (organization_id, membership_id, operation, revocation_version)
        ON revocation_request TO %I', web_role);

    EXECUTE format('GRANT SELECT (organization_id, database_name, status, endpoint, worker_credential_ref)
        ON organization_directory TO %I', worker_role);
    EXECUTE format('GRANT SELECT ON membership, revocation_request, github_link_registry, github_api_cooldown TO %I', worker_role);
    EXECUTE format('GRANT UPDATE (applied_at) ON revocation_request TO %I', worker_role);
    EXECUTE format('GRANT INSERT, UPDATE (retry_not_before) ON github_api_cooldown TO %I', worker_role);
    EXECUTE format('GRANT EXECUTE ON FUNCTION settle_github_link(uuid, uuid, bigint, text, boolean) TO %I, %I',
        web_role, worker_role);

    EXECUTE format('GRANT SELECT (organization_id, database_name, status, retry_at) ON organization_directory TO %I', provisioner_role);
    EXECUTE format('GRANT UPDATE (status, endpoint, web_credential_ref, worker_credential_ref, failure_reason, retry_at)
        ON organization_directory TO %I', provisioner_role);
END;
$grant$;

REVOKE ALL ON PROCEDURE grant_management_runtime(name, name, name) FROM PUBLIC;
