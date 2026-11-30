BEGIN;
ALTER TABLE case_data.case_record ADD COLUMN triage_confirmed boolean NOT NULL DEFAULT false;
ALTER TABLE case_data.staff_action_retry ADD COLUMN transferred boolean NOT NULL DEFAULT false;
GRANT UPDATE (triage_confirmed) ON case_data.case_record TO hrconnect_grievance_runtime;
COMMIT;
