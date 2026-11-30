# Architecture Requirements Document (ARD)

## Document Metadata

- **Product/Application:** Workplace Grievance Management Platform
- **Document ID:** ARD-WGM
- **Version:** TBD (ARC-OQ-001)
- **Status:** Draft
- **Architecture Owner:** TBD (ARC-OQ-001)
- **Contributors:** TBD (ARC-OQ-001)
- **Last Updated:** TBD (ARC-OQ-001)
- **Reference PRD:** `PRD.md`

---

## 1. Architecture Summary

Deploy a React and TypeScript web client, a modular ASP.NET Core grievance application, and a separately deployed ASP.NET Core identity service on the enterprise’s approved cloud. The identity service integrates with corporate single sign-on and pulls pilot eligibility from the HR system. It owns the account-to-case linkage; the grievance application receives only opaque, case-scoped reporter references for anonymous reports.

The grievance application offers distinct employee, case-staff, and oversight APIs. It uses managed PostgreSQL for structured records and private object storage for evidence. The application enforces conflict isolation before a case becomes visible to staff, rechecks case access on every request, and serves only published, privacy-checked aggregates to oversight users. The pilot handles new grievances in one approved jurisdiction; existing cases stay in approved legacy workflows.

## 2. Architecture Drivers

- **PRD-FR-001, PRD-FR-002, PRD-NFR-002** — Guide employees through rules-based intake, explain identity limits before submission, and support signed-in return without exposing anonymous reporter identity to case staff.
- **PRD-FR-003, PRD-NFR-001** — Route known conflicts to the independent internal team before disclosure. Revoke former-team access after a later transfer across records, messages, search, evidence, and previously valid links.
- **PRD-FR-004, PRD-FR-005, PRD-FR-006, PRD-FR-007** — Keep deadlines, investigation evidence, and internal findings separate from the employee tracker and its open-case follow-up thread.
- **PRD-FR-008** — Show recurring issues and timeliness only through permitted aggregates, with controls against inferring suppressed counts.
- **PRD-NFR-003, CON-001, CON-003, CON-004, CON-005** — Apply local privacy and handling requirements, direct emergencies to existing urgent channels, and configure approved service targets before opening the single-jurisdiction pilot.

## 3. Architecture Principles

1. Enforce the identity and case-access boundaries at the service and data layers, not just in the user interface.
2. Use rules to guide intake and flag risk; keep triage and case decisions with authorized humans. Deny access when required eligibility or authorization cannot be established.
3. Reuse established repository and platform patterns where appropriate.
4. Keep presentation, orchestration, domain, integration, and persistence concerns separated.

## 4. System Context

### 4.1 Actors

- **Employee reporter** — Signs in, submits a confidential named or anonymous-to-case-staff report, tracks their own cases, and exchanges messages while a case is open.
- **HR case staff** — Triage, acknowledge, assign, investigate, and close cases within authorized queues or case grants.
- **Independent internal case staff** — Handle conflicted cases without exposing them to the conflicted team.
- **Designated HR oversight staff** — Review published aggregate snapshots; oversight access alone grants no case access.
- **Enterprise operators and approved reviewers** — Operate the service and review release, audit, and privacy evidence. Operational privileges are distinct from case-handling privileges.

### 4.2 External Systems

| ID | System | Purpose | Interface | Owner |
|---|---|---|---|---|
| EXT-001 | Corporate identity provider and IAM | Company sign-in and staff-role assertions | Corporate SSO; protocol, claims, and role lifecycle TBD (ARC-OQ-003) | Enterprise IAM; named owner TBD (ARC-OQ-003) |
| EXT-002 | HR system | Authoritative pilot eligibility | Scheduled authenticated pull from the HR API | HR Systems; named owner and API contract TBD (ARC-OQ-003) |
| EXT-003 | Approved urgent channels and separate HR contact | Receive emergency referrals and post-closure inquiries | Approved guidance and contact details; no system-to-system exchange assumed (assumption; ARC-OQ-004) | HR and Legal; contacts TBD (ARC-OQ-004) |
| EXT-004 | Enterprise cloud, delivery, and observability services | Managed hosting, storage, secrets, delivery, and telemetry | Approved cloud and enterprise service interfaces; provider, region, and tools TBD (ARC-OQ-002) | Platform Engineering; service owners TBD (ARC-OQ-002) |
| EXT-005 | Existing grievance workflows | Continue handling existing cases outside the pilot | No migration or integration in the pilot | HR; legacy workflow owner TBD (ARC-OQ-004) |

## 5. Technology Stack

| Layer | Technology | Version/Constraint | Rationale |
|---|---|---|---|
| Frontend | React and TypeScript | Supported versions TBD (ARC-OQ-002) | Shared web stack for employee, case-staff, and oversight experiences without relying on client-side access control |
| Backend | ASP.NET Core | Supported version TBD (ARC-OQ-002); identity service deploys separately from the modular grievance application | Provides an enforceable identity boundary without requiring a separate deployment per grievance workflow |
| Data | Managed PostgreSQL and private object storage | PostgreSQL version and storage services TBD (ARC-OQ-002); separate identity datastore and access controls | Supports transactional case state and separates structured records from evidence bytes |
| Hosting | Enterprise-approved cloud and managed services | Provider, region, and permitted backup locations TBD (ARC-OQ-002); must meet jurisdiction-approved requirements | Reuses enterprise operations and governance without assuming a provider or region |

## 6. Logical Architecture

### 6.1 Components

#### COMP-001 — Web Client

- **Responsibility:** Present distinct employee, case-staff, and oversight workspaces.
- **Inputs:** User actions, role-appropriate API responses, and approved guidance.
- **Outputs:** Intake, tracking, investigation, and oversight requests.
- **Dependencies:** COMP-002, COMP-003, COMP-004, COMP-006.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-002 — Identity and Eligibility Service

- **Responsibility:** Handle corporate sign-in, scheduled HR eligibility sync, and employee-to-case linkage in a separately deployed service.
- **Inputs:** Corporate SSO and IAM assertions; HR employee identifiers and eligibility status; employee ownership requests.
- **Outputs:** Eligibility and ownership decisions scoped to the operation; opaque case-scoped references for anonymous reports; named reporter identity only where required for a named report.
- **Dependencies:** EXT-001, EXT-002, isolated identity datastore in DATA-001.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-003 — Employee Intake and Tracker

- **Responsibility:** Apply adaptive intake rules and urgent guidance, create cases and receipts, show employee-visible status, and support open-case messaging.
- **Inputs:** Eligible employee requests, approved rule configuration, and case-scoped ownership decisions.
- **Outputs:** Validated submissions, receipts, employee-safe case views, and messages.
- **Dependencies:** COMP-002, COMP-004, COMP-007.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-004 — Restricted Case Operations

- **Responsibility:** Enforce queue and case access; handle routing, conflict transfers, priority, ownership, acknowledgment, deadlines, investigation, messaging, resolution, and closure.
- **Inputs:** Validated intake, approved workflow and clock policies, staff roles and grants, and case actions.
- **Outputs:** Authorized case views, workflow and measurement events, audit events, and employee-visible status projections.
- **Dependencies:** COMP-005, COMP-007, IAM assertions via COMP-002.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-005 — Evidence Handling

- **Responsibility:** Manage private evidence storage and metadata; recheck current authorization for retrieval and apply approved evidence controls.
- **Inputs:** Authorized evidence operations and the current case access decision.
- **Outputs:** Evidence status, authorized file delivery, and restricted audit events.
- **Dependencies:** COMP-004 for case authorization, COMP-007 for case metadata and audit, DATA-003 for file bytes.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-006 — Aggregate Publication and Oversight

- **Responsibility:** Compute snapshots from approved case dimensions and events, check suppression before publishing, and serve only published results through the oversight API.
- **Inputs:** Approved case categories, timing and complexity data, reporting periods, filters, and suppression policy.
- **Outputs:** Privacy-checked snapshots without case identifiers, narratives, or drill-down.
- **Dependencies:** COMP-007 and designated oversight roles from IAM.
- **Repository Area:** TBD (ARC-OQ-002).

#### COMP-007 — Persistence and Restricted Audit

- **Responsibility:** Persist case state, policy references, evidence metadata, measurement events, and restricted audit records; support retention and recovery controls.
- **Inputs:** Authorized domain operations, auditable actions, and approved retention or hold decisions.
- **Outputs:** Committed state, minimized audit records, and approved data for aggregate publication.
- **Dependencies:** Managed PostgreSQL and approved restricted audit and backup facilities on EXT-004; no access to the identity linkage datastore.
- **Repository Area:** TBD (ARC-OQ-002).

### 6.2 Data Flow

1. COMP-002 authenticates users with corporate SSO. A scheduled pull stages and validates the minimal HR eligibility snapshot before activating it. A failed or partial pull does not replace the last valid snapshot. Employee access is denied when eligibility cannot be established or the last valid snapshot exceeds the approved freshness limit, including on return visits.
2. COMP-003 validates intake on the server, excludes answers to inapplicable questions, and supplies the approved urgent-channel guidance when rules match. It obtains a case-scoped reporter reference from COMP-002. Only named reports carry identity into the restricted case record; neither HR eligibility data nor a reusable company identifier enters an anonymous case.
3. COMP-004 commits the case and initial queue assignment before staff can see the case. Known conflicts go directly to the independent queue; ordinary suggestions await human confirmation. The employee receipt is issued only after the case is committed and available in the tracker. Retries do not create duplicate visible cases, and incomplete linkage or submissions are reconciled without exposing an untracked case (proposed; ARC-OQ-006).
4. Staff update the case only with an active IAM role and current queue or case grant. A late conflict transfer replaces former-team access when the transfer commits; subsequent search, case, message, and evidence requests use the new permissions. Earlier views or retained copies cannot be recalled.
5. COMP-003 returns only approved employee statuses and the follow-up thread to the authenticated owner. Closure records the restricted resolution and stops new messages. The tracker shows closed status and separate HR contact guidance, not internal findings or reopening controls.
6. COMP-006 derives category and timing measures from committed workflow events. It validates the permitted publication set for disclosure through totals, filters, and successive releases before publishing; the oversight endpoint reads only that published set.

## 7. Architecture Decisions

### ARD-DEC-001 — Enterprise Cloud and Selected Stack

- **Status:** Accepted
- **Related Requirements:** PRD-NFR-003

**Decision**

Use React, TypeScript, ASP.NET Core, managed PostgreSQL, and private object storage on the existing approved enterprise cloud.

**Rationale**

The selected stack supports a managed deployment while leaving provider and region selection to enterprise platform and jurisdiction approval.

**Consequences**

- Platform Engineering must confirm support, region eligibility, and backup location before production provisioning.

**Alternatives Considered**

- Mandating Azure, AWS, or enterprise private hosting was not selected because the agreed baseline is the existing approved platform. Spring Boot and NestJS were considered but not selected for the backend.

### ARD-DEC-002 — Separate Identity Service and Scheduled HR Sync

- **Status:** Accepted
- **Related Requirements:** PRD-FR-001, PRD-FR-002, PRD-FR-006, PRD-NFR-002, PRD-NFR-003

**Decision**

Deploy identity separately with its own datastore and access controls. Use corporate SSO and a scheduled authenticated pull of employee identifier and eligibility status from the HR API. Deny employee access when eligibility exceeds the approved freshness limit. Keep account linkage inside the identity boundary and pass only case-scoped opaque reporter references into anonymous case workflows.

**Rationale**

Signed-in return and follow-up require ownership verification, not identity disclosure to case staff. A scheduled sync avoids a live HR API dependency on each employee request.

**Consequences**

- Eligibility changes propagate on the sync schedule. A prolonged HR API outage can suspend employee access even while other parts of the platform remain healthy.
- Release acceptance must verify that case staff cannot reconstruct anonymous identity from application surfaces, accessible telemetry, or supported case workflows.

**Alternatives Considered**

- Keeping identity in the application deployment offers weaker separation. Live HR checks and event-based synchronization were not selected for the pilot.

### ARD-DEC-003 — Modular Grievance Application

- **Status:** Accepted
- **Related Requirements:** PRD-FR-001, PRD-FR-003, PRD-FR-004, PRD-FR-005, PRD-FR-006, PRD-FR-007, PRD-FR-008, PRD-NFR-001

**Decision**

Deploy intake, tracking, case operations, evidence handling, and aggregate reporting in one modular ASP.NET Core application with distinct employee, case-staff, and oversight APIs. Keep operator, employee, case-staff, and oversight permissions distinct.

**Rationale**

One case application keeps access changes and workflow state consistent without adding cross-service coordination to every case action.

**Consequences**

- Modules share a release and scaling unit. API separation is not a process boundary, so access policies, isolated data projections, and authorization tests are necessary.

**Alternatives Considered**

- A separately deployed reporting service or per-feature microservices were not selected for the pilot; both would add deployments and interfaces.

### ARD-DEC-004 — Role and Case Grants with Restricted Audit

- **Status:** Accepted
- **Related Requirements:** PRD-FR-003, PRD-FR-005, PRD-NFR-001, PRD-NFR-002

**Decision**

Require an IAM-managed role plus an application-managed queue or case grant on every case-staff request. Record access and changes in a restricted audit trail. Route known conflicts before staff exposure and remove former-team grants at transfer.

**Rationale**

An enterprise role establishes staff function, not the right to view every grievance.

**Consequences**

- Cached access decisions, search results, and evidence links cannot outlive a conflict transfer. The design cannot reverse prior disclosures.

**Alternatives Considered**

- Application-only roles were not selected; the enterprise IAM system remains responsible for staff-role administration.

### ARD-DEC-005 — Restricted Data Lifecycle and No Migration

- **Status:** Accepted
- **Related Requirements:** PRD-FR-005, PRD-NFR-002, PRD-NFR-003

**Decision**

Classify grievance records, evidence, anonymous identity links, and audit records as Restricted. Use jurisdiction-approved retention schedules by record type with coordinated deletion and approved legal holds. Keep existing cases in approved legacy workflows.

**Rationale**

Separating the stores does not reduce the sensitivity of any one of them. Starting with new cases avoids bringing incomplete historical records into pilot measurement or access policy.

**Consequences**

- Deletion, holds, and recovery must reconcile across case, identity, audit, and evidence stores without making identity accessible to case staff. Pilot reporting is not a historical baseline.

**Alternatives Considered**

- Active-case migration and lower classification for minimized audit records were considered but not selected.

### ARD-DEC-006 — Privacy-Checked Aggregate Snapshots

- **Status:** Accepted
- **Related Requirements:** PRD-FR-004, PRD-FR-008, PRD-NFR-001

**Decision**

Publish snapshots for approved periods and filter combinations only after checking small groups, related totals, and disclosures across published views. The oversight API reads only published aggregates.

**Rationale**

Checking the whole publication set before release makes inference risk easier to evaluate than allowing ad hoc queries over case data.

**Consequences**

- Oversight results are not live. Disallowed or unsafe slices are unavailable, and a failed privacy check blocks the affected publication.

**Alternatives Considered**

- On-demand aggregation and a single static report were not selected; snapshots support approved filtering without ad hoc case queries.

### ARD-DEC-007 — Delivery and Quality Gates

- **Status:** Accepted
- **Related Requirements:** PRD-NFR-001, PRD-NFR-002, PRD-NFR-003

**Decision**

Use enterprise-managed CI/CD, infrastructure as code, centralized observability, isolated development/test/staging/production environments, immutable artifact promotion, and a staging rollback rehearsal. Require the build, test, coverage, security, and SBOM gates in Sections 10 and 14.

**Rationale**

Repeatable deployments and evidence-producing gates support release review for a platform handling Restricted data.

**Consequences**

- Promotion is blocked on failed required checks. A Security exception must be documented and time-limited; it does not waive the release sign-offs.

**Alternatives Considered**

- Shared test and staging, overall-only coverage, and a security gate with no exception mechanism were considered but not selected.

## 8. API and Integration Architecture

Application route families below are proposed contracts, not deployed endpoints. Exact routes, payload schemas, and compatibility rules are TBD in ARC-OQ-006. Use versioned application contracts and test compatibility before promotion.

### ARD-API-001 — Corporate Sign-In and Internal Ownership Boundary

- **Type:** Corporate SSO protocol TBD; proposed internal REST contract.
- **Operation/Topic:** Corporate sign-in and callback; internal eligibility and case-ownership checks.
- **Provider:** EXT-001 for SSO; COMP-002 for internal checks.
- **Consumers:** COMP-002 for SSO; employee and case-staff application modules for scoped checks.
- **Authentication:** Corporate SSO for users; approved workload authentication for internal service calls.
- **Versioning:** Corporate contract TBD (ARC-OQ-003); internal API versioning TBD (ARC-OQ-006).

**Request/Input Contract**

Validated SSO assertions enter COMP-002. Internal calls request an eligibility or case-scoped ownership decision; they do not expose an account resolver to case staff.

**Response/Output Contract**

Scoped allow/deny result and the minimum reference needed for the operation. Anonymous case operations return no directory identity, reusable employee identifier, or HR attributes.

**Error Handling**

Reject invalid sessions and deny access if eligibility or ownership cannot be confirmed. Return a safe status without exposing the identity linkage or case existence to unauthorized users.

### ARD-API-002 — Scheduled HR Eligibility Pull

- **Type:** REST.
- **Operation/Topic:** Authenticated scheduled read of the minimal eligibility snapshot; HR route TBD (ARC-OQ-003).
- **Provider:** EXT-002.
- **Consumers:** COMP-002 only.
- **Authentication:** Approved workload credential scoped to the eligibility read; mechanism TBD (ARC-OQ-003).
- **Versioning:** HR-owned API contract and schema version TBD (ARC-OQ-003).

**Request/Input Contract**

Read only the population and fields needed to determine approved pilot eligibility. Pagination and completeness contract are TBD (ARC-OQ-003).

**Response/Output Contract**

Employee identifier and eligibility status. The identity service tracks the last successful complete import and activates only a validated snapshot.

**Error Handling**

Retry transient failures under the approved schedule; an incomplete or invalid response does not replace the last valid snapshot. Reprocessing the same snapshot does not duplicate records. Alert on sync failure or stale data and fail closed after the approved freshness limit.

### ARD-API-003 — Employee Intake, Tracking, and Messages

- **Type:** REST.
- **Operation/Topic:** Proposed `GET /api/v1/employee/intake`, `POST /api/v1/employee/cases`, `GET /api/v1/employee/cases`, `GET /api/v1/employee/cases/{caseId}`, and `POST /api/v1/employee/cases/{caseId}/messages`.
- **Provider:** COMP-003.
- **Consumers:** COMP-001 employee workspace.
- **Authentication:** Corporate session; current eligibility and ownership checked server-side as applicable.
- **Versioning:** Proposed versioned employee API; details TBD (ARC-OQ-006).

**Request/Input Contract**

Accept reporting mode, applicable intake answers, or message content. Derive ownership and named identity from the identity boundary; do not trust caller-supplied ownership or queue assignments.

**Response/Output Contract**

Return applicable form configuration and urgent guidance, submission receipt, employee-visible status, and permitted message history. Closed cases show separate HR contact guidance without internal findings.

**Error Handling**

Report field errors without creating a case. Treat unauthorized case references like unknown references. Reject messages after closure and never show a failed message as sent. Use idempotent submission and message retries; key and reconciliation contracts are TBD (ARC-OQ-006).

### ARD-API-004 — Restricted Case Operations and Evidence

- **Type:** REST.
- **Operation/Topic:** Proposed `GET /api/v1/staff/queues`, `GET /api/v1/staff/cases/{caseId}`, `POST /api/v1/staff/cases/{caseId}/actions`, and case-scoped evidence upload and retrieval under `/api/v1/staff/cases/{caseId}/evidence`.
- **Provider:** COMP-004 and COMP-005.
- **Consumers:** COMP-001 case-staff and independent-team workspaces.
- **Authentication:** Corporate session, current IAM role, and current queue or case grant.
- **Versioning:** Proposed versioned staff API; details TBD (ARC-OQ-006).

**Request/Input Contract**

Accept typed triage, assignment, transfer, acknowledgment, classification, investigation, message, resolution, and closure actions, plus evidence file and metadata as allowed. Check current workflow state and authorization before committing a change.

**Response/Output Contract**

Return only authorized case details, action results, and evidence status. Deliver available evidence through a path that checks current case authorization; a copied URL does not grant access.

**Error Handling**

Do not disclose unauthorized case existence. Reject stale or incompatible actions, including a message that loses a race with closure. Failed uploads never appear as saved; partial objects are reconciled under approved evidence controls. Define safe retry behavior for mutating actions before implementation (ARC-OQ-006).

### ARD-API-005 — Published Oversight Snapshots

- **Type:** REST.
- **Operation/Topic:** Proposed `GET /api/v1/oversight/snapshots` with approved period and slice identifiers.
- **Provider:** COMP-006.
- **Consumers:** COMP-001 oversight workspace.
- **Authentication:** Corporate session and designated oversight role; no case access implied.
- **Versioning:** Proposed versioned oversight API and snapshot policy metadata; details TBD (ARC-OQ-006).

**Request/Input Contract**

Accept only approved periods and filter combinations. Do not accept arbitrary query expressions, free-text filters, or case identifiers.

**Response/Output Contract**

Return published aggregate category and timeliness measures, period, and publication metadata. Suppression applies to counts, totals, percentages, and related slices where needed; responses contain no case identifiers or narratives.

**Error Handling**

Reject unauthorized roles and unsupported filter combinations. Do not fall back to live case data if a snapshot is missing, unavailable, or withheld. Do not reveal suppressed counts through errors or metadata.

## 9. Data Architecture

### DATA-001 — Eligibility and Identity Linkage

- **Purpose:** Verify pilot eligibility and let reporters return to their own cases without exposing anonymous identity to case staff.
- **System of Record:** EXT-001 for company identity; EXT-002 for eligibility; dedicated identity-service PostgreSQL datastore for imported eligibility and account-to-case linkage.
- **Classification:** Restricted.
- **Retention:** Jurisdiction-approved schedules, deletion, and hold rules TBD (ARC-OQ-005).
- **Key Relationships:** Internal account reference maps to case-scoped references; the mapping is not queryable by grievance application modules or case staff.

### DATA-002 — Grievance Case and Workflow Records

- **Purpose:** Store intake answers, reporting mode, queue and case grants, ownership, internal notes/tasks, messages, staff acknowledgment, complexity, timing, resolution, and closure.
- **System of Record:** Grievance application PostgreSQL datastore.
- **Classification:** Restricted.
- **Retention:** By record type under the approved jurisdictional schedule; details TBD (ARC-OQ-005).
- **Key Relationships:** Case-scoped reporter reference, evidence metadata, workflow policy version, and audit events. Reporter identity is present only for named reports; employee projections omit internal investigation and resolution data.

### DATA-003 — Evidence Objects

- **Purpose:** Store restricted investigation attachments and associated state.
- **System of Record:** Private object storage for file bytes; grievance PostgreSQL datastore for metadata and case association.
- **Classification:** Restricted.
- **Retention:** Approved evidence retention, deletion, and legal holds; details TBD (ARC-OQ-005).
- **Key Relationships:** Each object is associated with an authorized case through metadata, not by possession of a storage URL.

### DATA-004 — Restricted Audit Records

- **Purpose:** Record case access and changes, including assignments, conflict transfers, evidence actions, and authorization-relevant lifecycle events.
- **System of Record:** Restricted enterprise-approved audit store; specific service TBD (ARC-OQ-002).
- **Classification:** Restricted.
- **Retention:** Separate approved audit schedule and holds; details TBD (ARC-OQ-005).
- **Key Relationships:** Minimized actor, action, time, result, and scoped resource references. Identity-boundary events stay separately permissioned and cannot be used for case-staff identity lookup.

### DATA-005 — Published Aggregate Snapshots

- **Purpose:** Provide approved recurring-category and pilot-timeliness views without exposing case records.
- **System of Record:** Published snapshot dataset managed by COMP-006; case workflow events are authoritative for inputs.
- **Classification:** Restricted pending Privacy confirmation (assumption; ARC-OQ-007).
- **Retention:** Publication history and approved withdrawal, expiry, and deletion rules TBD (ARC-OQ-007).
- **Key Relationships:** Approved period, slice, and reporting policy identifiers only; no case-level foreign keys in published results.

### Data Migration

- **Required:** No.
- **Approach:** Existing cases remain in approved legacy workflows. Launch accepts new submissions only; existing records are not imported into the pilot or its performance baseline.

## 10. Security Architecture

### ARD-SEC-001 — Case Access and Conflict Isolation

- **Related Requirements:** PRD-FR-003, PRD-FR-005, PRD-FR-008, PRD-NFR-001

The implementation must:

- Check role and resource authorization for every case operation, including search, attachments, messages, and direct requests. Enforce reporter ownership separately from staff permissions.
- Apply the independent queue grant before a known conflicted case is visible. On later transfer, revoke former-team grants and deny subsequent access through previously valid links.
- Verify that denied paths disclose neither case content nor case existence.

The implementation must not:

- Treat a client-side role, oversight access, or possession of an evidence URL as authorization.
- Grant the ordinary HR team access to a case known to be conflicted at intake.

### ARD-SEC-002 — Anonymous Reporter Identity Separation

- **Related Requirements:** PRD-FR-002, PRD-FR-006, PRD-NFR-002

The implementation must:

- Isolate identity linkage, credentials, and identity telemetry from case staff. Use a different opaque reporter reference for each anonymous case rather than a reusable employee identifier.
- Explain before submission that company sign-in produces identity-provider records and that details the reporter chooses to share may identify them.
- Verify case-facing views, APIs, message headers, artifacts, and accessible logs against anonymous test reports.

The implementation must not:

- Provide an identity lookup for case handling, including for independent staff.
- Place system-supplied anonymous reporter identity, SSO identifiers, HR attributes, or a join key to identity-provider records in case-facing data or telemetry.

### ARD-SEC-003 — Local Data Handling and Restricted Records

- **Related Requirements:** PRD-FR-005, PRD-NFR-003

The implementation must:

- Enforce the approved pilot population and apply approved local notices, evidence controls, record-type retention, deletion, and legal holds. Verify permitted processing, backup, and recovery locations before launch.
- Coordinate disposition and restore reconciliation across stores under an approved workflow. Maintain the identity boundary when applying holds, deletions, and recovery.
- Obtain Legal and Privacy verification of configured data-handling controls and Security sign-off before opening access.

The implementation must not:

- Use production Restricted data in lower environments outside an approved, isolated recovery exercise, or purge data subject to an approved legal hold.

### ARD-SEC-004 — Aggregate Disclosure Controls

- **Related Requirements:** PRD-FR-008, PRD-NFR-001

The implementation must:

- Restrict publication to approved snapshots and validate small groups, related totals, and inference across allowed filters and releases before publishing.
- Enforce oversight authorization independently of case access; separate the publication job’s minimized inputs from the oversight API’s published-only reads.

The implementation must not:

- Expose raw case rows, case-level drill-down, narratives, or unsafe slices to oversight users.

### ARD-SEC-005 — Release Security Gates

- **Related Requirements:** PRD-NFR-001, PRD-NFR-002, PRD-NFR-003

The implementation must:

- Run applicable release security scans, including dependency/CVE scanning, and retain a software bill of materials for every release.
- Block High and Critical findings unless Security approves a documented, time-limited exception.

The implementation must not:

- Promote a release with an unapproved or expired exception for a blocking finding.

### Security Controls

- **Authentication:** Corporate SSO for users; enterprise-approved workload identities for internal services and the HR API. Protocol, claim lifecycle, and credential mechanisms TBD (ARC-OQ-003).
- **Authorization:** IAM staff roles plus current application case or queue grants; employee eligibility and ownership checks; designated oversight role with published-only data access.
- **Secrets Management:** Proposed use of the enterprise-managed secret store and workload identity where supported; scope credentials to the workload, rotate under enterprise policy, and keep secrets out of source, build artifacts, and logs. Platform mechanism TBD (ARC-OQ-002).
- **Encryption:** Encrypt Restricted data at rest, including backups, and in transit between clients, services, and managed stores. Enterprise key ownership and rotation controls TBD (ARC-OQ-002).
- **Audit Logging:** Record access and changes with minimized fields, separate restricted access, and protection against unauthorized modification. Required event taxonomy, readers, and retention TBD (ARC-OQ-005).
- **Dependency/CVE Scanning:** Block High and Critical findings absent a documented, time-limited Security exception. Verify blocking and exception expiration in CI/CD.
- **SBOM:** Generate and retain a software bill of materials for every release, associated with the immutable promoted artifacts; format and storage TBD (ARC-OQ-002).

## 11. Reliability, Performance, and Scalability

### ARD-OPS-001 — Availability

- **Target:** At least 99.9% monthly pilot service availability. SLI computation, dependency treatment, and probe boundaries are TBD (ARC-OQ-008).
- **Validation Method:** Measure the agreed user-facing probes and request outcomes in production monthly. Verify in staging that health failures and dependency outages are detected and reported, including when stale eligibility blocks employee workflows.

### ARD-OPS-002 — Routine API Responsiveness

- **Target:** p95 latency of 500 ms or less for routine API requests at the agreed pilot load, excluding company sign-in and evidence transfers. Endpoint mix and load profile are TBD (ARC-OQ-008).
- **Validation Method:** Run staging load tests with representative intake, tracking, case queue, messaging, and oversight traffic; include scheduled background work in the workload. Record p95 and error rates against the agreed measurement method.

### ARD-OPS-003 — Recovery

- **Target:** Recovery time objective of 4 hours and recovery point objective of 1 hour or less of data loss.
- **Validation Method:** Rehearse restoring the identity and case databases, evidence, and audit data to a consistent service state. Measure elapsed restoration time and age of recovered usable data; verify that linkage, holds and dispositions, case grants, authorized evidence retrieval, and privacy isolation still work before reopening access.

### ARD-OPS-004 — Case Timeliness Instrumentation

- **Target:** One approved staff acknowledgment target and resolution targets by approved complexity tier. Numerical values, clock rules, and KPI acceptance criteria are TBD (ARC-OQ-004; PRD OQ-002).
- **Validation Method:** Exercise boundary timestamps, unclassified and overdue cases, reassignment, and reclassification using a controlled clock. Verify that receipts do not count as acknowledgments and that approved reporting includes overdue cases still open.

## 12. Observability

- **Logging:** Use centralized structured operational logs with separate restricted audit routing. Log technical outcomes rather than raw request or response bodies.
- **Metrics:** Track availability, latency, errors, workload saturation, eligibility freshness, evidence failures, and snapshot publication outcomes. Keep pilot case-timeliness metrics in the approved reporting boundary.
- **Tracing:** Use scoped technical correlation IDs. Do not propagate account identifiers or shared identity-to-case correlation into case-facing telemetry.
- **Alerting:** Route availability, latency, freshness, backup, and publication failures to approved owners through operational runbooks. Thresholds and on-call coverage are TBD (ARC-OQ-008).
- **Sensitive Data Restrictions:** Exclude case narratives, message text, evidence content, credentials, and anonymous identity links from general telemetry. Restrict identity-side and case-side audit access separately; verify scrubbing and access boundaries before launch.

## 13. Deployment Architecture

- **Environments:** Isolated development, test, staging, and production with separate data, credentials, and permissions. Use synthetic or approved non-production fixtures for routine validation.
- **Deployment Model:** React and TypeScript web application, one modular ASP.NET Core grievance deployment, and one separately deployed ASP.NET Core identity service on managed infrastructure. Separate datastore permissions; object storage is private. Topology and managed services are TBD (ARC-OQ-002).
- **CI/CD:** Enterprise-managed pipelines build, test, scan, generate SBOMs, and promote the same immutable artifacts through environments. Production promotion requires pipeline evidence and required release sign-offs.
- **Configuration Management:** Version and review rules, status mappings, urgent guidance, clocks, eligibility freshness, and privacy policy. Keep secrets separate from configuration. Record effective policy versions so timing and reporting decisions can be checked.
- **Rollback:** Rehearse rollback in staging. Roll back to a compatible version without restoring revoked access or discarding valid case actions. Confirm datastore compatibility and use a coordinated recovery plan if simple artifact rollback is unsafe (ARC-OQ-006, ARC-OQ-008).
- **Infrastructure as Code:** Version and review provisioning for network boundaries, workloads, permissions, storage, secrets integration, backup, and telemetry; enterprise tooling TBD (ARC-OQ-002).

## 14. Testing Architecture

Required test levels:

- **Unit tests:** Rules branching, stale eligibility, queue and case grant decisions, timing calculations, state transitions, and suppression logic.
- **Integration tests:** HR snapshot validation and staleness; identity separation; transactional transfers and former-team denial; failed upload and messaging behavior; retention, legal holds, and recovery reconciliation.
- **Contract tests:** SSO assertions and HR snapshot schema; employee, staff, and oversight response projections; identity boundary permissions and safe error contracts.
- **End-to-end tests:** Both reporting modes, sign-out and return, emergency redirection, conflict at intake and after assignment, acknowledgment and overdue handling, evidence, follow-up, closure, and aggregate reporting.
- **Security tests:** Approved access matrix across routes, search, messages, prior links, and evidence; anonymous identity leakage review including accessible telemetry; privacy checks across totals, filters, and releases. Verify release-gate behavior and inspect evidence from each release candidate.
- **Performance tests:** Validate ARD-OPS-001 through ARD-OPS-003 with staging measurement, load testing, and recovery rehearsal; verify ARD-OPS-004 using controlled workflow scenarios.

Minimum quality expectations:

- **Coverage Threshold:** At least 80% line coverage on changed application code, enforced in CI from automated coverage and change reports. Privacy and conflict isolation tests remain required independently of the percentage.
- **Blocking Security Severity:** High and Critical unless Security approves a documented, time-limited exception. Retain an SBOM for every release.
- **Required Build/Lint Checks:** Frontend and backend builds, frontend lint and TypeScript type checks, backend analyzers, and passing automated tests.
- **Release Acceptance:** Accessibility standard and test matrix TBD (ARC-OQ-008). Do not enable pilot access until agreed accessibility, authorization, privacy, recovery, and operational readiness checks are evidenced.

## 15. Architecture Constraints

- **ARC-CON-001 — Jurisdiction and readiness.** Pilot in one approved jurisdiction and only for eligible employees. Apply approved local notices, handling, retention, deletion, evidence, holds, and permitted processing locations. Enable access only when HR, Legal, Privacy, and Security sign off and the pilot team is ready (CON-001, CON-005, PRD-NFR-003).
- **ARC-CON-002 — Identity limits.** Anonymous means hidden from case staff, not from company sign-in infrastructure. No accountless mode or identity lookup for case handling (CON-002, PRD-NFR-002).
- **ARC-CON-003 — Human decision and emergency boundary.** Intake uses configurable rules, not AI or automated case decisions. The platform is not an emergency response channel; it directs employees to existing urgent channels (CON-003, PRD-FR-001, PRD-FR-003).
- **ARC-CON-004 — Pilot clocks.** Agree one acknowledgment target and complexity-based resolution targets before launch. Existing records are not a reliable baseline; instrument and measure the pilot (CON-004, PRD-FR-004).
- **ARC-CON-005 — Pilot scope.** No legacy migration, external investigation providers, employee-facing outcome summaries, in-platform reopening or appeals, or business-leader access to pilot reporting. Existing cases remain in legacy workflows (ARD-DEC-005, PRD-FR-007, PRD-FR-008).
- **ARC-CON-006 — Approved platform and release gates.** Use the approved enterprise cloud and meet the agreed delivery, security, and quality gates. Budget and staffing remain TBD (CON-005, ARD-DEC-001, ARD-DEC-007, ARC-OQ-009).

## 16. Risks and Trade-offs

| ID | Risk/Trade-off | Impact | Mitigation |
|---|---|---|---|
| ARC-RISK-001 | SSO records, shared telemetry, or reporter-provided details can undermine expectations of anonymity | Loss of employee trust or identity exposure | Explain limits at intake and post-closure contact; segregate linkage and audit access; inspect case-facing surfaces and logs before launch |
| ARC-RISK-002 | Conflict discovered after a staff member has viewed the case | Access can be revoked, but prior disclosure cannot be undone | Validate conflict signals and independent coverage; audit access; transfer grants at commit; test old links and search views |
| ARC-RISK-003 | Suppressed counts can be inferred across totals, periods, or snapshots | Re-identification in small populations | Test the publication set jointly, restrict slices, suppress related values, and hold unsafe publications |
| ARC-RISK-004 | HR API outage or stale eligibility | Eligible employees may temporarily be blocked; revocations may lag the sync schedule | Define freshness and sync expectations, alert before or at staleness, retain only the last validated snapshot, and deny stale access |
| ARC-RISK-005 | Partial writes or restore inconsistency across identity, case, and object stores | Orphaned evidence or case links; incorrect access after recovery | Use idempotent operations and reconciliation; rehearse coordinated restoration and validate grants, holds, and deletion before reopening |
| ARC-RISK-006 | Shared case application runtime | A costly report job or release defect can affect multiple workflows | Isolate published reads from aggregation work, test load with background jobs active, and rehearse rollback |
| ARC-RISK-007 | Unclear clock policy or incomplete investigator classification | Misleading pilot results or missing deadline flags | Version approved clocks, flag unclassified cases, and test overdue cases and KPI calculations before launch |
| ARC-RISK-008 | Employees mistake submission for an emergency response | Urgent assistance may be delayed | Show approved existing urgent channels during intake and verify that the guidance does not imply emergency monitoring |

## 17. Open Architecture Questions

| ID | Question | Owner | Status | Decision/Due Date |
|---|---|---|---|---|
| ARC-OQ-001 | Confirm ARD version, architecture owner, contributors, last-updated date, and approver names and dates. | Solution Architecture | Open | TBD — before ARD approval |
| ARC-OQ-002 | Confirm cloud provider, region, approved backup/recovery locations, managed services, versions, repository layout, encryption and secrets mechanisms, audit and telemetry services, SBOM storage/format, and delivery/IaC tools. | Platform Engineering, Engineering Lead, Security, and Privacy | Open | TBD — before production design and provisioning |
| ARC-OQ-003 | Confirm ownership and integration contracts: SSO protocol and claims, IAM role lifecycle and revocation, HR API authentication/schema/completeness, identifier contract, sync cadence, freshness limit, and revocation expectations. | Enterprise IAM, HR Systems, and Security | Open | TBD — before identity integration testing |
| ARC-OQ-004 | Select the pilot jurisdiction and population; confirm urgent channels and separate HR contact, legacy workflow owner, notices and status labels, update channels, intake and conflict rules, independent coverage, approved service targets, clock and KPI rules, and escalation procedures. No in-platform integration with urgent or post-closure channels is assumed. | HR, Legal, Privacy, and Independent Case Team | Open | TBD — before workflow acceptance and pilot access |
| ARC-OQ-005 | Approve the access matrix, evidence restrictions and checks, retention/deletion and hold schedules by record type, audit fields and readers, and identity separation verification. Include backup expiry and restore treatment. | Legal, Privacy, Security, and Records Management | Open | TBD — before release sign-off |
| ARC-OQ-006 | Finalize endpoint schemas, versioning, retry and concurrency semantics, case-to-identity linkage reconciliation, upload and retrieval contracts, and schema migration/rollback compatibility. | Engineering Lead and Security | Open | TBD — before component implementation and contract tests |
| ARC-OQ-007 | Approve reporting dimensions, periods, cadence, small-group threshold, related-total and cross-publication suppression, snapshot classification, and expiry/withdrawal rules. Snapshot classification is Restricted pending approval (assumption). | Privacy and HR Oversight | Open | TBD — before reporting acceptance testing |
| ARC-OQ-008 | Confirm pilot load, API measurement scope, availability SLI and dependency treatment, recovery topology and test acceptance, alert thresholds and on-call ownership, and accessibility target and validation plan. | Product, Platform Engineering, and Security | Open | TBD — before release acceptance testing |
| ARC-OQ-009 | Confirm staffing, budget, pilot duration, expansion decision owner and criteria, residual risk likelihood, and risk acceptance authority. | Product, HR, Legal, Privacy, and Security | Open | TBD — before pilot launch |

## 18. Feature Mapping

| Feature | Relevant Components | Decision IDs | Interface IDs | Security IDs |
|---|---|---|---|---|
| FEAT-001 — Guided Intake and Reporting Identity | COMP-001, COMP-002, COMP-003, COMP-004, COMP-007 | ARD-DEC-002, ARD-DEC-003, ARD-DEC-004, ARD-DEC-005 | ARD-API-001, ARD-API-002, ARD-API-003 | ARD-SEC-001, ARD-SEC-002, ARD-SEC-003 |
| FEAT-002 — Restricted Case Operations | COMP-001, COMP-002, COMP-004, COMP-005, COMP-007 | ARD-DEC-003, ARD-DEC-004, ARD-DEC-005 | ARD-API-001, ARD-API-004 | ARD-SEC-001, ARD-SEC-002, ARD-SEC-003 |
| FEAT-003 — Employee Case Tracker | COMP-001, COMP-002, COMP-003, COMP-004, COMP-007 | ARD-DEC-002, ARD-DEC-003, ARD-DEC-004, ARD-DEC-005 | ARD-API-001, ARD-API-003, ARD-API-004 | ARD-SEC-001, ARD-SEC-002, ARD-SEC-003 |
| FEAT-004 — Aggregate HR Oversight | COMP-001, COMP-002, COMP-006, COMP-007 | ARD-DEC-003, ARD-DEC-005, ARD-DEC-006 | ARD-API-001, ARD-API-005 | ARD-SEC-001, ARD-SEC-003, ARD-SEC-004 |

ARD-DEC-001, ARD-DEC-007, and ARD-SEC-005 apply across all features.

## 19. Approval

| Role | Name | Decision | Date |
|---|---|---|---|
| Solution Architect | TBD (ARC-OQ-001) | Pending | TBD (ARC-OQ-001) |
| Security Reviewer | TBD (ARC-OQ-001) | Pending | TBD (ARC-OQ-001) |
| Engineering Lead | TBD (ARC-OQ-001) | Pending | TBD (ARC-OQ-001) |

Architecture approval does not replace the separate HR, Legal, Privacy, and Security sign-offs required for pilot launch.