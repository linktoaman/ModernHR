# Pilot readiness runbook

**Current disposition: disabled.** This is an unapproved checklist, not recorded approval. Scope is new grievances in one approved jurisdiction; no migration or expansion by default. In staging use synthetic fixtures and separate credentials, network access, and data stores. On any failed or unavailable check, hold enablement, notify the release owner, link the incident, and repeat affected checks after remediation.

## Telemetry and alerts

Emit structured technical outcomes using an allowlist: UTC timestamp, service and environment, build version, named probe or route template, fixed outcome/error class, duration, and aggregate counts or gauges. Correlation IDs are short-lived, random and local to a service; never reuse them between Identity and Grievance. Do not collect case narratives, messages, evidence (including filenames or references), identity links, user/case IDs, bodies, headers, credentials, raw URLs, query strings or unfiltered exception text. Keep restricted audit sinks and readers separate from telemetry and from each other. Test rejection/redaction in app, ingress, tracing, exports and alert payloads with synthetic markers before launch.

The responders below are proposed functional owners, not approved on-call assignments. For each signal, record the approved SLI, threshold, evaluation window, paging destination, primary/backup owners and acknowledgment/escalation timing. Rehearse paging and recovery notifications; missing approval or unreachable responders block launch (ARC-OQ-008).

| Signal | First response and disposition | Proposed primary |
| --- | --- | --- |
| Availability | Compare external synthetic results with private liveness and dependency signals; isolate ingress, workload or dependency failure; hold promotion and coordinate incident response. | Platform on-call |
| Latency and errors | Compare p95 and failure ratio by named route class and version; inspect dependency health and saturation; pause rollout or start compatible rollback. Never inspect restricted payloads in general tooling. | Grievance on-call |
| Saturation | Inspect CPU/memory, connection pools, backlog age and worker capacity. Throttle or isolate noncritical background work using approved controls; do not relax access checks. | Platform on-call |
| Eligibility freshness | Check age of last validated refresh and failure category; retain the last validated snapshot, deny stale employee access, and validate a replacement before reopening. | Identity on-call with HR Systems |
| Evidence failures | Check dependency and authorization-path health without object identifiers. Fail closed on unavailable authorization or checked retrieval; verify authorized retrieval and copied-link denial before resuming. | Grievance on-call |
| Snapshot failure | Inspect generation/publication outcomes and backlog; block unsafe publication, preserve only still-approved output, and recheck suppression and withdrawal before resuming. | Reporting on-call with Privacy |
| Backup or restore-point failure | Check last usable restore point, encryption, retention and coordinated recovery coverage. Escalate threatened RPO or out-of-region storage to the incident lead and Security; rehearse a restore after remediation. | Platform recovery lead |

## Staged measurement

1. Before the run, have Product, Platform Engineering and Security approve the ARC-OQ-008 measurement plan: load rates, concurrency, traffic proportions, duration, sample size/windows, route inclusion, error budgets, SLI denominator and dependency/outage treatment. Include the approved accessibility target, assistive-technology matrix and evidence owner. Use the staged immutable release and policy revisions being reviewed.
2. From the private network, check both `/health/live` endpoints (204, process liveness only), then run synthetic browser and authenticated service probes at the appropriate boundary. Verify user-visible outcomes and fail-closed behavior for identity/eligibility or storage outages, stale snapshots and missing grants. Confirm internal probes and workload endpoints are absent at public ingress. Exercise alert delivery and recovery. The existing scaffold probes are not end-to-end workflow evidence.
3. Run a staged warm-up and steady-state load at the approved mix: intake, tracking, case queue, messaging and oversight. Keep scheduled eligibility refresh, reporting/snapshot publication and other approved background jobs active and record their overlap. Capture counts, rates, concurrency, windows, aggregate and per-route p95, error counts/rates, expected denials and resource saturation. Exclude company sign-in and evidence transfers from routine API p95 only; measure those separately. Compare routine API p95 with the 500 ms ceiling and errors with the approved budget; retain raw sanitized metrics, configuration, timestamps, and reviewer disposition.
4. Stage failure detection and record the planned monthly production availability measurement against the 99.9% target. Do not report staged availability as a production monthly result. Rehearse controlled-clock case-timeliness checks under approved rules; receipts do not count as staff acknowledgments.

## Compatible artifact rollback

1. Halt rollout and document the affected digests, incident, policy versions and last known compatible signed release. Check backward readability of the live schema, newer records/events, data contracts, and behavior against current policy and revocations. Stop if incompatible; hold access and use the approved forward fix or coordinated recovery procedure. Never blindly restore a database to roll back code.
2. Rehearse with valid case actions and revocations committed after the candidate deploy. Roll back only compatible application artifacts, in approved service order, retaining current records, audit history, revocations and policy. Account for in-flight work and reconcile any retries without duplicate actions.
3. Verify liveness, scoped access, revoked staff denial, state and audit integrity, privacy isolation and current work progress. Record source/target digests, compatibility results, timings, reconciliation and release owner approval. Reopen only after checks pass.

## Coordinated recovery

1. Declare the exercise, start the outage clock, close pilot access and quiesce writes/background jobs. Select a consistent recovery boundary in approved locations using identity/case PostgreSQL recovery points, private evidence object versions and both restricted audit streams. Record the backup and replay checkpoints with key availability; restore into isolated, encrypted infrastructure with separately scoped credentials. Do not join the datastores or export identity linkage to telemetry.
2. Reconcile and replay approved post-checkpoint actions from trusted logs where available. Verify protected links with authorized reconcilers, current case grants and revoked-user denial, authorized evidence retrieval plus copied-link denial, audit continuity, and identity/privacy separation. Reapply required holds, dispositions, deletion records and revocations before any reads reopen; verify no deleted item was resurrected and nothing on hold was lost. Keep access closed if consistency or privacy cannot be demonstrated.
3. Record UTC outage start, last consistent usable recovered point and time verified service is ready to reopen. Compute RTO as elapsed outage-to-verified-readiness (target ≤4 hours), and RPO as outage-to-last consistent recovered point (target ≤1 hour of data loss); record data gaps and reconcile in-flight actions. Have Platform, Security, Privacy and records owners review the results before reopening. Protect the drill evidence and dispose of restored test copies according to approved retention and hold rules.

## Enablement record

Maintain one restricted record per candidate: release index digest, environment, jurisdiction, effective policy/configuration revisions, evidence owner and immutable reference, observed result, reviewer/role, disposition and UTC approval timestamp for each row. Blank, pending, stale, failed or mismatched records block enablement. Rerun affected rehearsals and approvals if the candidate, policy, topology or evidence changes.

| Required evidence / decision | Evidence owner and reviewers | Status / evidence reference |
| --- | --- | --- |
| ARC-OQ-001: ARD version, owner, contributors, last-updated date and named, dated approvals | Solution Architecture | Pending / — |
| ARC-OQ-002: approved platform/region, isolated services, backup/recovery locations, CI, audit, telemetry, keys and SBOM storage | Platform Engineering; Engineering, Security, Privacy | Pending / — |
| ARC-OQ-008: approved measurement and load plan; staged p95, errors, outage and alert evidence; approved alert thresholds, owners and accessibility results | Product and Platform; Security and accessibility reviewer | Pending / — |
| Approved rollback compatibility and rehearsal results | Engineering and Platform; Security | Pending / — |
| Coordinated restore, RTO/RPO results and full reconciliation/reopen verification | Platform; Security, Privacy and Records Management | Pending / — |
| ARC-OQ-009: staffing and coverage, budget, duration, expansion decision owner/criteria and signed residual-risk acceptance | Product; HR, Legal, Privacy, Security | Pending / — |
| Remaining applicable ARC-OQ decisions, approved policy/access configuration, authorization/privacy evidence and passing release gates for this digest | Policy and engineering owners; Security, Privacy | Pending / — |
| Final policy and operational sign-off for this release and change window | Named HR, Legal, Privacy, Security and operational approvers | Pending / — |

Release owner: check every row, approved policy/configuration and all sign-offs against the exact digest. Only the authorized environment approver may enable the scoped pilot; record the decision, time and monitoring handoff. Leave `pilotEnabled` false if any requirement remains open.
