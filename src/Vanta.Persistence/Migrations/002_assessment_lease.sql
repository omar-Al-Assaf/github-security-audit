CREATE TABLE job_attempt (
    job_id uuid NOT NULL REFERENCES work_job (job_id),
    attempt_no integer NOT NULL CHECK (attempt_no BETWEEN 1 AND 3),
    started_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    deadline_at timestamptz NOT NULL CHECK (deadline_at > started_at),
    status text NOT NULL DEFAULT 'Running' CHECK (status = 'Running'),
    PRIMARY KEY (job_id, attempt_no)
);

ALTER TABLE work_job
    DROP CONSTRAINT work_job_status_check,
    DROP CONSTRAINT work_job_attempt_count_check,
    ALTER COLUMN available_at DROP NOT NULL,
    ADD COLUMN active_attempt_no integer,
    ADD COLUMN lease_until timestamptz,
    ADD COLUMN deadline_at timestamptz,
    ADD CONSTRAINT work_job_lease_shape CHECK (
        (status = 'Queued' AND attempt_count = 0 AND available_at IS NOT NULL
            AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR
        (status = 'Running' AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL
            AND active_attempt_no IS NOT NULL AND active_attempt_no = attempt_count
            AND lease_until IS NOT NULL AND deadline_at IS NOT NULL AND lease_until <= deadline_at)
    ),
    ADD CONSTRAINT work_job_active_attempt_fk
        FOREIGN KEY (job_id, active_attempt_no) REFERENCES job_attempt (job_id, attempt_no);

CREATE UNIQUE INDEX work_job_one_running ON work_job ((true)) WHERE status = 'Running';
