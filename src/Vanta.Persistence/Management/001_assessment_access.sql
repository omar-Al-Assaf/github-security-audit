CREATE TABLE account (
    account_id uuid PRIMARY KEY,
    github_user_id bigint NOT NULL UNIQUE CHECK (github_user_id > 0)
);

CREATE TABLE organization (
    organization_id uuid PRIMARY KEY,
    name text NOT NULL
);

CREATE TABLE membership (
    membership_id uuid PRIMARY KEY,
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    account_id uuid NOT NULL REFERENCES account (account_id),
    role text NOT NULL CHECK (role IN ('Admin', 'Evaluator', 'Reviewer')),
    status text NOT NULL CHECK (status IN ('Active', 'Disabled')),
    authorization_version bigint NOT NULL DEFAULT 1 CHECK (authorization_version > 0),
    UNIQUE (organization_id, account_id)
);

CREATE TABLE session (
    session_id uuid PRIMARY KEY,
    account_id uuid NOT NULL REFERENCES account (account_id),
    started_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    last_activity_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    revoked_at timestamptz
);

CREATE TABLE github_link_registry (
    github_organization_id bigint PRIMARY KEY CHECK (github_organization_id > 0),
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    connection_id uuid NOT NULL UNIQUE,
    status text NOT NULL CHECK (status IN ('Active', 'Disconnecting'))
);
