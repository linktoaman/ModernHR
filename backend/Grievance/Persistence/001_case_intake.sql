BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

CREATE TABLE case_data.case_record (
    case_id uuid PRIMARY KEY,
    retry_key bytea NOT NULL UNIQUE CHECK (octet_length(retry_key) = 32),
    fingerprint bytea NOT NULL CHECK (octet_length(fingerprint) = 32),
    submitted_at timestamptz NOT NULL,
    policy_version text NOT NULL,
    policy_stamp text NOT NULL,
    mode text NOT NULL,
    named boolean NOT NULL,
    category_id text NOT NULL,
    answers jsonb NOT NULL,
    flags text[] NOT NULL,
    conflict boolean NOT NULL,
    suggested_route text,
    planned_queue text NOT NULL,
    planned_grant text NOT NULL,
    employee_status text NOT NULL,
    employee_guidance text NOT NULL,
    current_queue text,
    current_grant text,
    owner_reference uuid,
    reporter_reference uuid UNIQUE,
    named_label text,
    committed_at timestamptz,
    CHECK ((committed_at IS NULL AND reporter_reference IS NULL AND named_label IS NULL
        AND current_queue IS NULL AND current_grant IS NULL AND owner_reference IS NULL)
        OR (committed_at IS NOT NULL AND reporter_reference IS NOT NULL
            AND current_queue IS NOT NULL AND current_grant IS NOT NULL AND named = (named_label IS NOT NULL)))
);

GRANT SELECT ON case_data.case_record TO hrconnect_grievance_runtime;
GRANT INSERT (case_id, retry_key, fingerprint, submitted_at, policy_version, policy_stamp, mode, named, category_id,
    answers, flags, conflict, suggested_route, planned_queue, planned_grant, employee_status, employee_guidance)
    ON case_data.case_record TO hrconnect_grievance_runtime;
GRANT UPDATE (reporter_reference, named_label, current_queue, current_grant, committed_at)
    ON case_data.case_record TO hrconnect_grievance_runtime;
COMMIT;
