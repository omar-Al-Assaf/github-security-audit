CREATE TABLE organization_directory (
    organization_id uuid PRIMARY KEY REFERENCES organization (organization_id),
    database_name text NOT NULL UNIQUE CHECK (length(btrim(database_name)) > 0),
    status text NOT NULL CHECK (status IN ('Pending', 'Provisioning', 'Ready', 'Failed')),
    endpoint text,
    web_credential_ref text,
    worker_credential_ref text,
    failure_reason text,
    CHECK (status <> 'Ready' OR (endpoint IS NOT NULL AND web_credential_ref IS NOT NULL AND worker_credential_ref IS NOT NULL)),
    CHECK (status <> 'Failed' OR failure_reason IS NOT NULL)
);
