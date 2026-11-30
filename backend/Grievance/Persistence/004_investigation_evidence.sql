BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

CREATE TABLE case_data.investigation_note (
    case_id uuid NOT NULL REFERENCES case_data.case_record,
    item_id uuid NOT NULL,
    content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 16000),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    PRIMARY KEY (case_id, item_id)
);

CREATE TABLE case_data.investigation_task (
    case_id uuid NOT NULL REFERENCES case_data.case_record,
    item_id uuid NOT NULL,
    content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 1024),
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    completed_at timestamptz,
    PRIMARY KEY (case_id, item_id)
);

CREATE TABLE case_data.evidence (
    case_id uuid NOT NULL REFERENCES case_data.case_record,
    evidence_id uuid NOT NULL,
    state text NOT NULL DEFAULT 'pending',
    policy_revision text NOT NULL,
    created_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    pending_until timestamptz NOT NULL,
    available_at timestamptz,
    retain_until timestamptz,
    on_hold boolean NOT NULL DEFAULT false,
    media_type text,
    byte_count integer,
    PRIMARY KEY (case_id, evidence_id),
    CHECK ((state = 'pending' AND available_at IS NULL AND retain_until IS NULL
            AND media_type IS NULL AND byte_count IS NULL)
        OR (state = 'available' AND available_at IS NOT NULL AND retain_until IS NOT NULL
            AND media_type IS NOT NULL AND byte_count IS NOT NULL AND byte_count > 0))
);

CREATE INDEX evidence_abandoned ON case_data.evidence (pending_until) WHERE state = 'pending' AND NOT on_hold;
CREATE INDEX evidence_disposition ON case_data.evidence (retain_until) WHERE state = 'available' AND NOT on_hold;

GRANT SELECT, INSERT ON case_data.investigation_note, case_data.investigation_task TO hrconnect_grievance_runtime;
GRANT UPDATE (completed_at) ON case_data.investigation_task TO hrconnect_grievance_runtime;
GRANT SELECT, DELETE ON case_data.evidence TO hrconnect_grievance_runtime;
GRANT INSERT (case_id, evidence_id, policy_revision, pending_until) ON case_data.evidence TO hrconnect_grievance_runtime;
GRANT UPDATE (state, media_type, byte_count, available_at, retain_until) ON case_data.evidence TO hrconnect_grievance_runtime;
COMMIT;
