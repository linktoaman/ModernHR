import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const requiredChecks = [
  'frontend-build', 'frontend-types', 'frontend-lint', 'frontend-tests',
  'identity-build', 'grievance-build', 'backend-analyzers', 'backend-tests', 'gate-tests',
];
const targets = ['frontend', 'identity', 'grievance'];
const severities = ['LOW', 'MEDIUM', 'HIGH', 'CRITICAL'];

const isRecord = (value) => value !== null && typeof value === 'object' && !Array.isArray(value);
const hasText = (value) => typeof value === 'string' && value.trim().length > 0;
const isDigest = (value) => typeof value === 'string' && /^sha256:[a-f0-9]{64}$/u.test(value);
const isRevision = (value) => typeof value === 'string' && /^[a-f0-9]{40}$/u.test(value);
const isCount = (value) => Number.isSafeInteger(value) && value >= 0;

function timestamp(value) {
  if (typeof value !== 'string' || !/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{3}Z$/u.test(value)) {
    return NaN;
  }
  const millis = Date.parse(value);
  return Number.isFinite(millis) && new Date(millis).toISOString() === value ? millis : NaN;
}

const findingKey = (target, digest, { component, id }) =>
  JSON.stringify([target, digest, component, id]);

export function evaluateRelease(evidence, candidate, now = Date.now()) {
  if (!Number.isFinite(now) || !isRecord(evidence) || evidence.schemaVersion !== 1
      || !isRecord(candidate) || !isRevision(candidate.revision) || !isRevision(candidate.baseRevision)
      || !isDigest(candidate.releaseDigest) || evidence.revision !== candidate.revision
      || evidence.baseRevision !== candidate.baseRevision
      || evidence.releaseDigest !== candidate.releaseDigest) {
    return ['Evidence does not match the selected release and coverage baseline.'];
  }

  const failures = [];
  const checks = isRecord(evidence.checks) ? evidence.checks : {};
  for (const check of requiredChecks) {
    if (!isRecord(checks[check]) || checks[check].status !== 'passed'
        || !hasText(checks[check].reportRef)) {
      failures.push(`Missing or unsuccessful check: ${check}.`);
    }
  }

  const artifacts = isRecord(evidence.artifacts) ? evidence.artifacts : {};
  const coverage = isRecord(evidence.coverage) ? evidence.coverage : {};
  const blockingFindings = new Set();
  let changedLines = 0n;
  let coveredLines = 0n;
  for (const target of targets) {
    const measurement = coverage[target];
    if (!isRecord(measurement) || !hasText(measurement.reportRef)
        || !isCount(measurement.changedLines) || !isCount(measurement.coveredLines)
        || measurement.coveredLines > measurement.changedLines) {
      failures.push(`Missing or invalid changed-line coverage: ${target}.`);
    } else {
      changedLines += BigInt(measurement.changedLines);
      coveredLines += BigInt(measurement.coveredLines);
    }

    const artifact = artifacts[target];
    if (!isRecord(artifact) || !isDigest(artifact.digest) || !hasText(artifact.sbomRef)
        || !hasText(artifact.scanRef) || artifact.scanStatus !== 'complete'
        || !Array.isArray(artifact.findings)) {
      failures.push(`Missing release artifact, retained SBOM, or completed scan: ${target}.`);
      continue;
    }

    for (const finding of artifact.findings) {
      if (!isRecord(finding) || !hasText(finding.id) || !hasText(finding.component)
          || !severities.includes(finding.severity)) {
        failures.push(`Invalid or unclassified scan finding: ${target}.`);
      } else if (finding.severity === 'HIGH' || finding.severity === 'CRITICAL') {
        blockingFindings.add(findingKey(target, artifact.digest, finding));
      }
    }
  }
  if (coveredLines * 5n < changedLines * 4n) {
    failures.push('Changed application line coverage is below 80%.');
  }

  const approvedFindings = new Set();
  if (!Array.isArray(evidence.exceptions)) {
    failures.push('Missing Security exception list (use an empty list if none).');
  } else {
    for (const [index, exception] of evidence.exceptions.entries()) {
      if (!isRecord(exception)) {
        failures.push(`Invalid Security exception at index ${index}.`);
        continue;
      }
      const { target, digest, approvedAt, expiresAt, securityApprovalRef, rationale } = exception;
      const key = findingKey(target, digest, exception);
      if (!blockingFindings.has(key) || approvedFindings.has(key)
          || !hasText(securityApprovalRef) || !hasText(rationale)
          || !(timestamp(approvedAt) <= now && now < timestamp(expiresAt))) {
        failures.push(`Invalid, unapproved, duplicate, or expired Security exception at index ${index}.`);
      } else {
        approvedFindings.add(key);
      }
    }
  }
  if ([...blockingFindings].some((key) => !approvedFindings.has(key))) {
    failures.push('High or Critical findings lack a current, scoped Security approval.');
  }
  return failures;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [manifestPath, revision, baseRevision, releaseDigest] = process.argv.slice(2);
  try {
    const evidence = JSON.parse(readFileSync(manifestPath, 'utf8'));
    const failures = evaluateRelease(evidence, { revision, baseRevision, releaseDigest });
    if (failures.length > 0) {
      console.error(failures.join('\n'));
      process.exitCode = 1;
    } else {
      console.log('Release quality and security evidence accepted; pilot enablement is separate.');
    }
  } catch {
    console.error('Release evidence could not be read or parsed.');
    process.exitCode = 1;
  }
}
