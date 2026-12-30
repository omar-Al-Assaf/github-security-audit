-- Restored non-terminal jobs cannot prove continuity of their original authorization.
-- Run on each restored tenant database before opening the recovery generation.
BEGIN;
WITH stopped AS (
    UPDATE work_job SET status = 'Cancelled', finished_at = statement_timestamp(),
        reason_code = 'RestoreAuthorizationUnverified', available_at = NULL,
        active_attempt_no = NULL, lease_until = NULL, deadline_at = NULL
    WHERE status IN ('Queued', 'RetryWaiting', 'Running')
    RETURNING job_id, attempt_count, finished_at
)
UPDATE job_attempt a SET status = 'Cancelled', ended_at = stopped.finished_at,
    reason_code = 'RestoreAuthorizationUnverified'
FROM stopped WHERE a.job_id = stopped.job_id AND a.attempt_no = stopped.attempt_count AND a.status = 'Running';
COMMIT;
