CREATE TABLE github_connection (
    connection_id uuid PRIMARY KEY,
    github_organization_id bigint NOT NULL CHECK (github_organization_id > 0),
    installation_id bigint NOT NULL CHECK (installation_id > 0),
    status text NOT NULL CHECK (status IN ('Active', 'Disabled')),
    repository_access jsonb NOT NULL CHECK (jsonb_typeof(repository_access) = 'array')
);

CREATE TABLE policy_version (
    policy_version_id uuid PRIMARY KEY,
    policy_id uuid NOT NULL,
    version_number integer NOT NULL CHECK (version_number > 0),
    requirements jsonb NOT NULL CHECK (jsonb_typeof(requirements) = 'object'),
    approved_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    UNIQUE (policy_id, version_number)
);

CREATE TABLE assessment_scope (
    scope_id uuid PRIMARY KEY,
    connection_id uuid NOT NULL REFERENCES github_connection (connection_id),
    policy_version_id uuid NOT NULL REFERENCES policy_version (policy_version_id),
    name text NOT NULL,
    selection jsonb NOT NULL CHECK (jsonb_typeof(selection) = 'object'),
    revision bigint NOT NULL DEFAULT 1 CHECK (revision > 0)
);

-- Admission columns. Attempt, lease and completion fields belong to the next migration.
CREATE TABLE work_job (
    job_id uuid PRIMARY KEY,
    kind text NOT NULL CHECK (kind = 'Assessment'),
    connection_id uuid NOT NULL REFERENCES github_connection (connection_id),
    scope_id uuid NOT NULL REFERENCES assessment_scope (scope_id),
    policy_version_id uuid NOT NULL REFERENCES policy_version (policy_version_id),
    requester_account_id uuid NOT NULL,
    membership_id uuid NOT NULL,
    operation text NOT NULL CHECK (operation = 'run_assessment'),
    authorization_version bigint NOT NULL CHECK (authorization_version > 0),
    request_key uuid NOT NULL,
    request_fingerprint bytea NOT NULL CHECK (octet_length(request_fingerprint) = 32),
    status text NOT NULL DEFAULT 'Queued' CHECK (status = 'Queued'),
    accepted_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    available_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    attempt_count integer NOT NULL DEFAULT 0 CHECK (attempt_count = 0),
    input_snapshot jsonb NOT NULL CHECK (jsonb_typeof(input_snapshot) = 'object'),
    resolved_branches jsonb,
    UNIQUE (requester_account_id, kind, request_key),
    UNIQUE (job_id, kind)
);
