BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

ALTER TABLE case_data.case_record
    ADD COLUMN workflow_policy_version text,
    ADD COLUMN measurement_eligible boolean,
    ADD COLUMN acknowledgment_due_at timestamptz,
    ADD COLUMN acknowledged_at timestamptz,
    ADD COLUMN complexity text,
    ADD COLUMN resolution_due_at timestamptz,
    ADD COLUMN resolved_at timestamptz,
    ADD COLUMN internal_resolution text,
    ADD CHECK ((workflow_policy_version IS NULL) = (measurement_eligible IS NULL)
        AND (workflow_policy_version IS NULL) = (acknowledgment_due_at IS NULL)),
    ADD CHECK ((complexity IS NULL) = (resolution_due_at IS NULL)),
    ADD CHECK ((resolved_at IS NULL) = (closed_at IS NULL)
        AND (internal_resolution IS NULL) = (closed_at IS NULL) AND resolved_at <= closed_at);

CREATE TABLE case_data.workflow_event (
    event_id uuid PRIMARY KEY,
    case_id uuid NOT NULL REFERENCES case_data.case_record ON DELETE CASCADE,
    case_revision bigint NOT NULL CHECK (case_revision >= 0),
    kind text NOT NULL CHECK (kind IN ('Submitted', 'Acknowledged', 'Classified', 'Reassigned', 'Resolved', 'Closed')),
    occurred_at timestamptz NOT NULL,
    workflow_policy_version text NOT NULL,
    measurement_eligible boolean NOT NULL,
    acknowledgment_due_at timestamptz NOT NULL,
    complexity text,
    resolution_due_at timestamptz,
    UNIQUE (case_id, case_revision, kind)
);

CREATE UNIQUE INDEX workflow_single_milestone ON case_data.workflow_event (case_id, kind)
    WHERE kind IN ('Submitted', 'Acknowledged', 'Resolved', 'Closed');

GRANT INSERT (workflow_policy_version, measurement_eligible, acknowledgment_due_at)
    ON case_data.case_record TO hrconnect_grievance_runtime;
GRANT UPDATE (acknowledged_at, complexity, resolution_due_at, resolved_at, closed_at, internal_resolution,
    employee_status, employee_guidance)
    ON case_data.case_record TO hrconnect_grievance_runtime;
GRANT INSERT ON case_data.workflow_event TO hrconnect_grievance_runtime;

CREATE SCHEMA case_publication_input;
REVOKE ALL ON SCHEMA case_publication_input FROM PUBLIC;
GRANT USAGE ON SCHEMA case_publication_input TO hrconnect_grievance_publication;

CREATE VIEW case_publication_input.timing_fact AS
SELECT case_id, category_id, submitted_at, workflow_policy_version, measurement_eligible, acknowledgment_due_at,
    acknowledged_at, complexity, resolution_due_at, resolved_at, closed_at
FROM case_data.case_record WHERE committed_at IS NOT NULL AND measurement_eligible IS TRUE;

CREATE VIEW case_publication_input.timing_event AS
SELECT event_id, case_id, case_revision, kind, occurred_at, workflow_policy_version, measurement_eligible,
    acknowledgment_due_at, complexity, resolution_due_at
FROM case_data.workflow_event WHERE measurement_eligible IS TRUE;

GRANT SELECT ON case_publication_input.timing_fact, case_publication_input.timing_event TO hrconnect_grievance_publication;
COMMIT;
