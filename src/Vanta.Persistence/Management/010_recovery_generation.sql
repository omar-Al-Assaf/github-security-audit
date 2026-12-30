-- Runtime roles need SELECT only. The operator records the generation after recovery acceptance.
CREATE TABLE management_recovery_generation (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    generation uuid NOT NULL CHECK (generation <> '00000000-0000-0000-0000-000000000000')
);
