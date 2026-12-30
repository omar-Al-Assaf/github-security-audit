ALTER TABLE job_attempt
    DROP CONSTRAINT job_attempt_status_check,
    ADD COLUMN ended_at timestamptz,
    ADD COLUMN reason_code text,
    ADD CHECK ((status = 'Running' AND ended_at IS NULL AND reason_code IS NULL)
        OR (status = 'Completed' AND ended_at IS NOT NULL AND reason_code IS NULL)
        OR (status = 'Failed' AND ended_at IS NOT NULL AND reason_code IS NOT NULL));

ALTER TABLE work_job
    DROP CONSTRAINT work_job_lease_shape,
    ADD COLUMN finished_at timestamptz,
    ADD COLUMN reason_code text,
    ADD CONSTRAINT work_job_lease_shape CHECK (
        (status = 'Queued' AND attempt_count = 0 AND available_at IS NOT NULL AND finished_at IS NULL
            AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'Running' AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL AND finished_at IS NULL
            AND active_attempt_no IS NOT NULL AND active_attempt_no = attempt_count
            AND lease_until IS NOT NULL AND deadline_at IS NOT NULL AND lease_until <= deadline_at)
        OR (status IN ('Completed', 'Partial') AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL
            AND finished_at IS NOT NULL AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'RetryWaiting' AND attempt_count BETWEEN 1 AND 2 AND available_at IS NOT NULL
            AND finished_at IS NULL AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
        OR (status = 'Failed' AND attempt_count BETWEEN 1 AND 3 AND available_at IS NULL
            AND finished_at IS NOT NULL AND active_attempt_no IS NULL AND lease_until IS NULL AND deadline_at IS NULL)
    );

CREATE TABLE assessment (
    assessment_id uuid PRIMARY KEY,
    job_id uuid NOT NULL UNIQUE,
    job_kind text NOT NULL CHECK (job_kind = 'Assessment'),
    policy_version_id uuid NOT NULL REFERENCES policy_version (policy_version_id),
    collection_started_at timestamptz NOT NULL,
    collection_finished_at timestamptz NOT NULL CHECK (collection_finished_at >= collection_started_at),
    published_at timestamptz NOT NULL,
    effective_scope jsonb NOT NULL,
    evaluator_version text NOT NULL,
    coverage jsonb NOT NULL,
    FOREIGN KEY (job_id, job_kind) REFERENCES work_job (job_id, kind)
);

CREATE TABLE check_result (
    check_result_id uuid PRIMARY KEY,
    assessment_id uuid NOT NULL REFERENCES assessment (assessment_id),
    check_code text NOT NULL CHECK (check_code = 'SC-02'),
    question_key text NOT NULL,
    target_key text NOT NULL,
    verdict text NOT NULL CHECK (verdict IN ('Satisfied', 'Violated', 'Inconclusive')),
    reason_code text NOT NULL,
    explanation text NOT NULL,
    expected jsonb NOT NULL,
    observed jsonb,
    UNIQUE (assessment_id, question_key, target_key),
    UNIQUE (assessment_id, check_result_id)
);

CREATE TABLE evidence (
    evidence_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    assessment_id uuid NOT NULL REFERENCES assessment (assessment_id),
    source_kind text NOT NULL,
    source_reference text NOT NULL,
    collected_at timestamptz NOT NULL,
    selected_fields jsonb,
    limitation_reason text,
    UNIQUE (assessment_id, evidence_id)
);

CREATE TABLE check_result_evidence (
    check_result_id uuid NOT NULL,
    evidence_id uuid NOT NULL,
    assessment_id uuid NOT NULL,
    PRIMARY KEY (check_result_id, evidence_id),
    FOREIGN KEY (assessment_id, check_result_id) REFERENCES check_result (assessment_id, check_result_id),
    FOREIGN KEY (assessment_id, evidence_id) REFERENCES evidence (assessment_id, evidence_id)
);
