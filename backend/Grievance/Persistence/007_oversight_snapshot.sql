BEGIN;
SET LOCAL ROLE hrconnect_grievance_owner;

CREATE SCHEMA oversight_snapshot;
REVOKE ALL ON SCHEMA oversight_snapshot FROM PUBLIC;
GRANT USAGE ON SCHEMA oversight_snapshot TO hrconnect_grievance_snapshot_writer, hrconnect_grievance_oversight_read;

CREATE TABLE oversight_snapshot.snapshot_release (
    version text PRIMARY KEY,
    projections jsonb NOT NULL CHECK (jsonb_typeof(projections) = 'array' AND jsonb_array_length(projections) > 0),
    published_at timestamptz NOT NULL DEFAULT clock_timestamp(),
    expires_at timestamptz NOT NULL CHECK (expires_at > published_at),
    withdrawn_at timestamptz
);

CREATE VIEW oversight_snapshot.available_snapshot WITH (security_barrier = true) AS
SELECT entry.version, projection ->> 'periodId' AS period_id, projection ->> 'sliceId' AS slice_id, projection
FROM oversight_snapshot.snapshot_release AS entry
CROSS JOIN LATERAL jsonb_array_elements(entry.projections) AS view_item(projection)
WHERE entry.withdrawn_at IS NULL AND entry.expires_at > statement_timestamp();

GRANT SELECT ON oversight_snapshot.snapshot_release TO hrconnect_grievance_snapshot_writer;
GRANT INSERT (version, projections, expires_at), UPDATE (withdrawn_at)
    ON oversight_snapshot.snapshot_release TO hrconnect_grievance_snapshot_writer;
GRANT SELECT ON oversight_snapshot.available_snapshot TO hrconnect_grievance_oversight_read;
COMMIT;
