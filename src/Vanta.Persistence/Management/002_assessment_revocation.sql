ALTER TABLE membership ADD UNIQUE (organization_id, membership_id);
ALTER TABLE membership ADD COLUMN assessment_history_since_version bigint NOT NULL DEFAULT 1;
UPDATE membership SET assessment_history_since_version = authorization_version;
ALTER TABLE membership ADD CHECK (assessment_history_since_version BETWEEN 1 AND authorization_version);

CREATE TABLE revocation_request (
    revocation_id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    organization_id uuid NOT NULL,
    membership_id uuid NOT NULL,
    operation text NOT NULL CHECK (operation = 'run_assessment'),
    revocation_version bigint NOT NULL CHECK (revocation_version > 0),
    requested_at timestamptz NOT NULL DEFAULT statement_timestamp(),
    applied_at timestamptz,
    FOREIGN KEY (organization_id, membership_id) REFERENCES membership (organization_id, membership_id),
    UNIQUE (membership_id, operation, revocation_version)
);

CREATE INDEX revocation_request_pending ON revocation_request (organization_id, requested_at, revocation_id)
    WHERE applied_at IS NULL;

CREATE FUNCTION record_assessment_revocation() RETURNS trigger
LANGUAGE plpgsql SET search_path FROM CURRENT AS $$
BEGIN
    NEW.authorization_version := OLD.authorization_version + 1;
    IF OLD.status = 'Active' AND OLD.role IN ('Admin', 'Evaluator')
        AND (NEW.status <> 'Active' OR NEW.role NOT IN ('Admin', 'Evaluator')) THEN
        INSERT INTO revocation_request (organization_id, membership_id, operation, revocation_version)
        VALUES (OLD.organization_id, OLD.membership_id, 'run_assessment', NEW.authorization_version);
    END IF;
    RETURN NEW;
END;
$$;

CREATE TRIGGER membership_assessment_revocation
BEFORE UPDATE OF role, status ON membership
FOR EACH ROW WHEN (OLD.role IS DISTINCT FROM NEW.role OR OLD.status IS DISTINCT FROM NEW.status)
EXECUTE FUNCTION record_assessment_revocation();
