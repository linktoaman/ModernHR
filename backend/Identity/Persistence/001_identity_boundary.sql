BEGIN;
SET LOCAL ROLE hrconnect_identity_owner;

CREATE TABLE identity_data.eligibility_snapshot (
    singleton boolean PRIMARY KEY CHECK (singleton),
    revision bigint NOT NULL CHECK (revision > 0),
    as_of timestamptz NOT NULL
);

CREATE TABLE identity_data.employee_eligibility (
    employee_id varchar(256) COLLATE "C" PRIMARY KEY,
    eligible boolean NOT NULL
);

CREATE TABLE identity_data.case_ownership (
    case_id uuid PRIMARY KEY,
    employee_id varchar(256) COLLATE "C" NOT NULL,
    reporter_reference uuid NOT NULL UNIQUE,
    named_submission boolean NOT NULL
);

CREATE INDEX case_ownership_employee_case ON identity_data.case_ownership (employee_id, case_id);

GRANT SELECT, INSERT, UPDATE ON identity_data.eligibility_snapshot TO hrconnect_identity_runtime;
GRANT SELECT, INSERT, DELETE ON identity_data.employee_eligibility TO hrconnect_identity_runtime;
GRANT SELECT, INSERT ON identity_data.case_ownership TO hrconnect_identity_runtime;
COMMIT;
