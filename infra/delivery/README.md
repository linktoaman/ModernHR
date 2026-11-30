# Pilot delivery gates

Use the enterprise-managed pipeline selected under ARC-OQ-002. This repository provides the executable evidence gate and its job contract, not a provider-specific pipeline or deployment permission. Platform Engineering owns the trusted job adapters and branch/environment protections; Engineering owns check integrity and Security owns scan policy and exceptions. Keep production pilot access disabled while any of those controls are unconfigured.

## Protected job configuration

Require all jobs on the candidate commit in protected merge checks. Run the release checks on a clean, pinned runner; build once, publish to a restricted immutable registry, and promote by digest without rebuilding. Run the evidence gate before staging promotion and again immediately before production promotion with current scan and exception records. A passing gate never enables the pilot by itself; require the [readiness sign-offs](../runbooks/pilot-readiness.md#enablement-record) on the protected environment as well.

| Check key | Required runner action and evidence |
| --- | --- |
| `frontend-build` | In `frontend/`, run `npm ci` and `npm run build`; retain build result and package `dist/`. |
| `frontend-types` | Run `npx --no-install tsc --noEmit` in `frontend/`; retain the result. |
| `frontend-lint` | Run `npx --no-install eslint .` in `frontend/`; retain the result. |
| `frontend-tests` | Run the configured Jest suite with `--coverage --coverageReporters=lcov` in `frontend/`; retain the test result and per-line LCOV report. |
| `identity-build`, `grievance-build` | Build and publish each service's own `.csproj` in Release with the pinned .NET SDK; retain separate job results and package the published outputs independently. |
| `backend-analyzers` | For both deployments, run `dotnet build <project> -c Release -p:EnableNETAnalyzers=true -p:RunAnalyzersDuringBuild=true -warnaserror`; retain both diagnostic results. |
| `backend-tests` | Run `dotnet run --project backend/Grievance.Tests/Grievance.Tests.csproj -c Release` (the existing executable suite, not a `dotnet test` discovery target) and all additional backend suites as they land. Use the approved .NET line-coverage collector over the tests and any child service processes under test; retain non-empty execution results and source-level hit maps. |
| `gate-tests` | Run `node --test infra/delivery/release-gate.test.mjs` from the repository root. |

Run the applicable integration, contract, end-to-end and access/privacy checks as protected prerequisites for production promotion. They are not replaced by the unit-test gate; see the [acceptance evidence matrix](../../tests/acceptance/README.md).

### Changed application line coverage

Use a protected merge base for merge checks and the last promoted revision (or an explicitly approved bootstrap baseline) for releases. Retain the base and candidate revisions, source diff and raw reports. For `frontend/src`, `backend/Identity` and `backend/Grievance`, intersect post-image added/modified executable application lines with source-mapped hit data. Resolve renames and normalize paths; count each line once, and count a coverable line with no hit as uncovered. Exclude deleted lines, tests, generated/vendor files and non-executable lines by reviewed rules; never infer that an unreported source file has no executable lines. Fail evidence collection if the diff, required instrumentation, line mapping or report is missing or incomplete. A target may report zero changed lines only with diff evidence proving no coverable lines changed. The gate divides total covered changed lines by total changed executable application lines and requires at least 80% without rounding. Document non-instrumentable changes and their review separately.

### Scans, exceptions and release retention

Scan the resolved npm and NuGet dependency graphs (including transitives) and shipped runtime/base images or equivalent deployable payloads for each artifact, using current advisory data and the approved release scanner. Include findings from other applicable release security scans under their stable identifiers. A scanner outage, incomplete graph, stale advisory feed, unknown severity or unverified result is not a clean scan. Keep the full scan and its coverage, version, advisory timestamp and findings; normalize severity to `LOW`, `MEDIUM`, `HIGH` or `CRITICAL`. Generate an approved-format SBOM for each shipped artifact; retain it with the scan and job results under immutable references in approved storage. Verify that these records resolve and are bound to the artifact digest before invoking the gate.

Only an authenticated Security approval may exempt a High or Critical finding. Record the artifact and versioned component, finding ID, approving Security identity, rationale, mitigation and remediation owner, approval time and finite expiration in the protected exception system. Resolve the reference against that system and reject missing, revoked, unapproved or expired approvals, including expiry at the instant of promotion. Do not propagate exceptions to different artifact digests. Retain gate results and approval records with the signed release index according to the enterprise retention decision.

## Evidence adapter contract

The trusted pipeline job verifies report provenance, immutable references, scanner completeness, release index and approver authority before serializing the manifest. Generate it in a protected job, not from candidate-supplied attestations; use a trusted gate revision and a reliable UTC runner clock. The validator checks the normalized evidence; it does not fetch reports, run scanners, verify signatures or approve exceptions itself. Reject unavailable evidence rather than substituting passing statuses or empty findings.

From the repository root, invoke `node infra/delivery/release-gate.mjs "$EVIDENCE_PATH" "$CANDIDATE_SHA" "$COVERAGE_BASE_SHA" "$RELEASE_DIGEST"`. Pass the expected values independently from protected pipeline metadata. A nonzero exit blocks promotion; no job may bypass it on error. Manifest JSON fields:

| Field | Value |
| --- | --- |
| `schemaVersion`, `revision`, `baseRevision`, `releaseDigest` | `1`, candidate SHA, baseline SHA (40 lowercase hex), and `sha256:` plus 64 lowercase hex for the immutable release index listing all three artifact digests. |
| `checks` | All check keys above, each with `status: "passed"` and a non-empty immutable `reportRef`. Only mark successful, executed jobs as passed. |
| `coverage` | `frontend`, `identity`, `grievance` entries with integer `changedLines`, `coveredLines` and `reportRef` to the diff/coverage reconciliation. |
| `artifacts` | The same three keys, each with `digest`, `sbomRef`, `scanRef`, `scanStatus: "complete"` and `findings` array. Each finding has versioned `component`, stable `id` and normalized `severity`. An empty array means a completed scan found none. |
| `exceptions` | Array (empty if none) of `target`, `digest`, `component`, `id`, `securityApprovalRef`, `rationale`, `approvedAt`, `expiresAt`. Use UTC `YYYY-MM-DDTHH:mm:ss.sssZ`; approval is inclusive and expiration exclusive. |

The protected promotion job must deploy only the verified release index's exact payloads and confirm the environment still has `pilotEnabled: false` until release authorization. Store evidence outside the source workspace; never commit pipeline results or harness reports.
