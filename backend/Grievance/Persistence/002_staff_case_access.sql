BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

ALTER TABLE case_data.case_record
    ADD COLUMN staff_revision bigint NOT NULL DEFAULT 0 CHECK (staff_revision >= 0),
    ADD COLUMN staff_priority text,
    ADD COLUMN closed_at timestamptz,
    ADD COLUMN former_grant text,
    ADD COLUMN explicit_staff uuid[] NOT NULL DEFAULT '{}',
    ADD COLUMN former_staff uuid[] NOT NULL DEFAULT '{}',
    ADD CHECK (former_grant IS NULL OR (conflict AND former_grant <> current_grant));

CREATE INDEX staff_queue_current ON case_data.case_record (current_grant, submitted_at DESC, case_id)
    WHERE committed_at IS NOT NULL;

CREATE TABLE case_data.staff_action_retry (
    case_id uuid NOT NULL REFERENCES case_data.case_record ON DELETE CASCADE,
    actor_reference uuid NOT NULL,
    retry_token uuid NOT NULL,
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    PRIMARY KEY (case_id, actor_reference, retry_token)
);

CREATE SCHEMA case_audit;
CREATE TABLE case_audit.staff_event (
    actor_reference uuid,
    resource_reference uuid,
    action text NOT NULL,
    result text NOT NULL,
    occurred_at timestamptz NOT NULL DEFAULT clock_timestamp()
);

GRANT UPDATE (staff_revision, staff_priority, owner_reference, conflict, former_grant, explicit_staff, former_staff)
    ON case_data.case_record TO hrconnect_grievance_runtime;
GRANT SELECT, INSERT ON case_data.staff_action_retry TO hrconnect_grievance_runtime;
REVOKE ALL ON SCHEMA case_audit FROM PUBLIC;
GRANT USAGE ON SCHEMA case_audit TO hrconnect_grievance_runtime;
GRANT INSERT (actor_reference, resource_reference, action, result) ON case_audit.staff_event TO hrconnect_grievance_runtime;
COMMIT;
