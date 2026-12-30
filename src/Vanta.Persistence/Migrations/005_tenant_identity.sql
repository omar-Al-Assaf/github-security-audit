CREATE TABLE tenant_identity (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    organization_id uuid NOT NULL CHECK (organization_id <> '00000000-0000-0000-0000-000000000000')
);
