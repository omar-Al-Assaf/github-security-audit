-- Migration 003 added the status constraint; job_attempt_check still enforces deadline_at > started_at.
ALTER TABLE job_attempt DROP CONSTRAINT job_attempt_check1,
    ADD CONSTRAINT job_attempt_state_shape CHECK (
        (status = 'Running' AND ended_at IS NULL AND reason_code IS NULL)
        OR (status = 'Completed' AND ended_at IS NOT NULL AND reason_code IS NULL)
        OR (status IN ('Failed', 'Cancelled') AND ended_at IS NOT NULL AND reason_code IS NOT NULL)
    );

ALTER TABLE work_job DROP CONSTRAINT work_job_lease_shape,
    ADD CONSTRAINT work_job_lease_shape CHECK (
        (status = 'Queued' AND attempt_count = 0 AND available_at IS NOT NULL AND finished_at IS NULL
            AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'Running' AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL AND finished_at IS NULL
            AND active_attempt_no IS NOT NULL AND active_attempt_no = attempt_count
            AND lease_until IS NOT NULL AND deadline_at IS NOT NULL AND lease_until <= deadline_at)
        OR (status IN ('Completed', 'Partial', 'Failed') AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL
            AND finished_at IS NOT NULL AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'RetryWaiting' AND attempt_count BETWEEN 1 AND 2 AND available_at IS NOT NULL
            AND finished_at IS NULL AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'Cancelled' AND attempt_count BETWEEN 0 AND 3 AND available_at IS NULL AND finished_at IS NOT NULL
            AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL AND reason_code IS NOT NULL)
    );
