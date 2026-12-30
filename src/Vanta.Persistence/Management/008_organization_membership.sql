ALTER TABLE organization ADD COLUMN created_by uuid REFERENCES account (account_id),
    ADD COLUMN create_request_key uuid, ADD UNIQUE (created_by, create_request_key);

CREATE TABLE management_audit_event (
    audit_event_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    actor_account_id uuid NOT NULL REFERENCES account (account_id),
    action text NOT NULL,
    target_kind text NOT NULL,
    target_key text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT statement_timestamp()
);

CREATE TABLE invitation (
    invitation_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    issuer_account_id uuid NOT NULL REFERENCES account (account_id),
    github_user_id bigint NOT NULL CHECK (github_user_id > 0),
    github_login text NOT NULL,
    role text NOT NULL CHECK (role IN ('Admin', 'Evaluator', 'Reviewer')),
    created_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    expires_at timestamptz NOT NULL DEFAULT statement_timestamp() + interval '7 days',
    status text NOT NULL DEFAULT 'Pending' CHECK (status IN ('Pending', 'Accepted', 'Cancelled', 'Expired'))
);
CREATE UNIQUE INDEX invitation_pending ON invitation (organization_id, github_user_id) WHERE status = 'Pending';

ALTER TABLE organization_directory ADD COLUMN retry_at timestamptz NOT NULL DEFAULT statement_timestamp();
CREATE INDEX organization_provisioning_pending ON organization_directory (retry_at, organization_id)
    WHERE status IN ('Pending', 'Provisioning', 'Failed');
