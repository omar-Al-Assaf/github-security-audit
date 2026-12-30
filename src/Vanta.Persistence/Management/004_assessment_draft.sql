CREATE TABLE assessment_draft (
    session_id uuid NOT NULL REFERENCES session (session_id) ON DELETE CASCADE,
    organization_id uuid NOT NULL REFERENCES organization (organization_id),
    request_key uuid NOT NULL DEFAULT gen_random_uuid(),
    scope_id uuid NOT NULL,
    scope_revision bigint NOT NULL CHECK (scope_revision > 0),
    PRIMARY KEY (session_id, organization_id)
);
