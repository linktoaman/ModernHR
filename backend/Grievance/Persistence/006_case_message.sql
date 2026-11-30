BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

CREATE TABLE case_data.case_message (
    case_id uuid NOT NULL REFERENCES case_data.case_record ON DELETE CASCADE,
    message_id uuid NOT NULL,
    case_revision bigint NOT NULL CHECK (case_revision > 0),
    retry_key bytea NOT NULL CHECK (octet_length(retry_key) = 32),
    content text NOT NULL CHECK (char_length(content) BETWEEN 1 AND 4000 AND content !~ '^[[:space:]]*$'),
    sent_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    staff_sender boolean NOT NULL,
    PRIMARY KEY (case_id, message_id),
    UNIQUE (case_id, case_revision),
    UNIQUE (case_id, retry_key)
);

GRANT SELECT ON case_data.case_message TO hrconnect_grievance_runtime;
GRANT INSERT (case_id, message_id, case_revision, retry_key, content, staff_sender)
    ON case_data.case_message TO hrconnect_grievance_runtime;
COMMIT;
