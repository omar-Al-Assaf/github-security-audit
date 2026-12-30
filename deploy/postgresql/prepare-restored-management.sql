-- Run isolated, with runtime identities stopped and access closed.
-- Keep the recovery generation absent until trusted membership and link reconciliation is complete.
BEGIN;
DELETE FROM management_recovery_generation;
UPDATE session SET revoked_at = statement_timestamp() WHERE revoked_at IS NULL;
UPDATE membership SET status = 'Disabled' WHERE status = 'Active';
UPDATE invitation SET status = 'Cancelled' WHERE status = 'Pending';
UPDATE github_link_attempt SET expires_at = LEAST(expires_at, statement_timestamp()), proof = NULL;
COMMIT;
