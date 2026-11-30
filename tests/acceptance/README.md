# Pilot acceptance evidence

Run against a named immutable release in isolated staging with synthetic fixtures only. Capture release digest, policy revision, environment, UTC window, inputs, expected and observed results, evidence reference, owner and reviewer disposition. Store approved sanitized evidence outside the repository. No example here counts as a passing run.

| Criterion | Required cases and expected results | Evidence owner |
| --- | --- | --- |
| AC-005 — Gate evidence | In a protected staging pipeline, remove a required build/test report, mark a required job failed, submit sub-80% changed coverage, and omit an SBOM or completed scan; each must block promotion. Inject synthetic High and Critical findings with no approval, an approval for a different component/digest, and an expired or revoked approval; each must block. A valid Security exception scoped to the exact finding allows that finding only. Recheck at the expiry boundary and verify no promotion on gate failure. | Engineering and Security |
| AC-006 — Readiness | Review the [enablement record](../../infra/runbooks/pilot-readiness.md#enablement-record). Attach the approved measurement plan and staged load/probe results, observed alert routing and accessibility results. Attach compatible rollback evidence with retained actions/revocations and coordinated recovery evidence with measured RTO/RPO and all link, grant, hold, deletion, audit and privacy checks. Confirm a missing approval or failed rehearsal prevents enablement. | Platform and Product with policy approvers |

AC-005's deterministic evaluator cases live in `infra/delivery/release-gate.test.mjs`. The protected job wiring and evidence provenance must also be exercised in staging. AC-006 requires staged measurement, recovery, rollback and human sign-off; it is not unit-testable.

## Independent release checks

The release record must also reference applicable SSO/HR contract and stale eligibility checks, datastore isolation, access/grant revocation including former-team denial, private evidence and audit checks, identity confidentiality, and aggregate suppression across publications. Add both reporting modes, workflow routing, conflict, timing, closure and accessibility evidence when those workflows exist. A scaffold probe, placeholder policy or aggregate coverage threshold cannot substitute for those scenarios. See [delivery gates](../../infra/delivery/README.md) and the [architecture testing requirements](../../docs/ard.md#14-testing-architecture).
