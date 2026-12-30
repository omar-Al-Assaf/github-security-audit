-- Prior installations of 005 cannot distinguish an explicitly closed draft from a displaced draft.
-- Their committed receipts remain replayable; do not make ambiguous drafts eligible for new work.
ALTER TABLE assessment_draft ADD COLUMN IF NOT EXISTS migration_recoverable boolean NOT NULL DEFAULT false;
