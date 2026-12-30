DO $migration$
BEGIN
    ALTER TABLE assessment_draft ADD COLUMN account_id uuid REFERENCES account (account_id),
        ADD COLUMN active boolean NOT NULL DEFAULT true,
        ADD COLUMN migration_recoverable boolean NOT NULL DEFAULT false;
    UPDATE assessment_draft d SET account_id = s.account_id FROM session s WHERE s.session_id = d.session_id;
    -- The latest draft remains the default. The others were displaced by migration, not closed by the user.
    WITH ranked AS (
        SELECT d.request_key, row_number() OVER (
            PARTITION BY d.account_id, d.organization_id
            ORDER BY s.last_activity_at DESC, s.started_at DESC, d.request_key) AS sequence
        FROM assessment_draft d JOIN session s USING (session_id)
    )
    UPDATE assessment_draft d SET active = false, migration_recoverable = true
    FROM ranked r WHERE r.request_key = d.request_key AND r.sequence > 1;
    ALTER TABLE assessment_draft DROP CONSTRAINT assessment_draft_pkey, DROP COLUMN session_id,
        ALTER COLUMN account_id SET NOT NULL, ADD PRIMARY KEY (request_key);
    CREATE UNIQUE INDEX assessment_draft_active ON assessment_draft (account_id, organization_id) WHERE active;
END;
$migration$;
