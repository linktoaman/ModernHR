# Intake verification and pilot approval record

## Automated evidence for AC-007

- From the repository root, run `dotnet run --project backend/Intake.IntegrationTests` with .NET 10. This launches both production HTTP hosts on ephemeral loopback ports. HR, IAM and persistence adapters are synthetic; the test wires the real Grievance Identity client to the real Identity routes. The suite checks reservations, scoped references, projections, routing decisions, and logs emitted by the Grievance host. It does not verify production credentials, SQL, staff permissions, or telemetry sinks.
- From `frontend`, run `npm ci`, `npx playwright install chromium`, and `npx playwright test`. Chromium exercises the real intake and receipt UI against synthetic API responses, including a lost response after a simulated commit. Browser fixtures are not approved policy or proof of backend authorization.

## Approvals and staging evidence

**Status: pending. No approved text, channels, or sign-offs are recorded in the repository. Keep the pilot disabled.** Record the approved references and dated dispositions in the restricted release evidence store. Link them to the release digest, jurisdiction, policy version, UTC test window, observed outcome, and reviewer; do not add personal information or secrets to this repository.

| Decision | Evidence to record before sign-off | Reviewers | Status |
| --- | --- | --- | --- |
| PRD OQ-001; ARC-OQ-004 | Approved jurisdiction and eligible population; exact named/anonymous disclosures and notices, urgent channel directions, separate non-pilot HR contact, update channels and non-emergency receipt wording. Verify displayed copy and guidance order. | HR, Legal, Privacy | Pending |
| PRD OQ-003; ARC-OQ-004 | Approved categories, urgent and conflict rules, coverage/escalation, and independent and unassigned queue grants. Demonstrate that ordinary HR cannot access a conflicted case, including after retry or recovery. | HR, Independent Case Team, Legal, Privacy | Pending |
| ARC-OQ-003; ARC-OQ-006 | Approved SSO and workload delegation, claims and revocation, HR payload/schema/completeness and freshness, endpoint versions, retries and linkage reconciliation. Rehearse partial refreshes, re-entry, opaque denial, interrupted submission and migration/rollback using approved adapters. | HR Systems, Enterprise IAM, Engineering, Security | Pending |
| PRD OQ-005; ARC-OQ-005 | Approved access matrix, evidence delivery, retention/deletion/holds and backups, restricted audit fields/readers, and separate Identity credentials and restore procedures. Verify staff roles cannot query Identity or see any system-injected anonymous name, account ID, assertion or cross-case identifier in real records, messages, artifacts, responses, and staff-accessible telemetry. Preserve reporter-authored text and distinguish it from injected metadata. If a surface is not implemented, record it as unverified and recheck before approving that surface. | Legal, Privacy, Security, Records Management | Pending |

Complete the [pilot enablement record](../../infra/runbooks/pilot-readiness.md#enablement-record) with HR, Legal, Privacy and Security sign-offs; automated fixture results do not replace those approvals.
