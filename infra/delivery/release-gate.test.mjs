import assert from 'node:assert/strict';
import { test } from 'node:test';
import { evaluateRelease } from './release-gate.mjs';

const digest = (hex) => `sha256:${hex.repeat(64)}`;
const candidate = { revision: 'a'.repeat(40), baseRevision: 'b'.repeat(40), releaseDigest: digest('c') };
const now = Date.parse('2026-11-30T12:00:00.000Z');
const finding = { component: 'pkg:npm/synthetic@1.0.0', id: 'SYNTHETIC-001', severity: 'HIGH' };

function completeEvidence() {
  const artifact = (hex) => ({
    digest: digest(hex), sbomRef: 'sbom', scanRef: 'scan', scanStatus: 'complete', findings: [],
  });
  const measurement = (changedLines, coveredLines) => ({ changedLines, coveredLines, reportRef: 'coverage' });
  const passed = { status: 'passed', reportRef: 'job' };
  return {
    ...candidate,
    schemaVersion: 1,
    checks: {
      'frontend-build': { ...passed },
      'frontend-types': { ...passed },
      'frontend-lint': { ...passed },
      'frontend-tests': { ...passed },
      'identity-build': { ...passed },
      'grievance-build': { ...passed },
      'backend-analyzers': { ...passed },
      'backend-tests': { ...passed },
      'gate-tests': { ...passed },
    },
    artifacts: { frontend: artifact('d'), identity: artifact('e'), grievance: artifact('f') },
    coverage: { frontend: measurement(6, 5), identity: measurement(0, 0), grievance: measurement(4, 3) },
    exceptions: [],
  };
}

/** Run 3cb8b2bb37814f13b94bd422f10d71c5 / TASK-003 / AC-005: reject missing or failed build and test evidence. */
test('every required check must pass and have evidence', () => {
  const evidence = completeEvidence();
  assert.deepEqual(evaluateRelease(evidence, candidate, now), []);
  for (const check of Object.keys(evidence.checks)) {
    const missing = completeEvidence();
    delete missing.checks[check];
    assert.deepEqual(evaluateRelease(missing, candidate, now), [`Missing or unsuccessful check: ${check}.`]);
  }
  evidence.checks['backend-tests'].status = 'failed';
  evidence.checks['frontend-tests'].reportRef = '';
  assert.equal(evaluateRelease(evidence, candidate, now).length, 2);
});

/** Run 3cb8b2bb37814f13b94bd422f10d71c5 / TASK-003 / AC-005: enforce scoped, unexpired approval for blocking findings. */
test('High and Critical findings require an active Security exception', () => {
  for (const severity of ['HIGH', 'CRITICAL']) {
    const evidence = completeEvidence();
    evidence.artifacts.frontend.findings.push({ ...finding, severity });
    assert.notEqual(evaluateRelease(evidence, candidate, now).length, 0);
    const exception = {
      ...finding,
      target: 'frontend',
      digest: evidence.artifacts.frontend.digest,
      approvedAt: '2026-11-29T00:00:00.000Z',
      expiresAt: '2026-12-01T00:00:00.000Z',
      securityApprovalRef: 'security-approval',
      rationale: 'Synthetic temporary exception.',
    };
    evidence.exceptions.push(exception);
    assert.deepEqual(evaluateRelease(evidence, candidate, now), []);
    assert.notEqual(evaluateRelease(evidence, candidate, Date.parse(exception.expiresAt)).length, 0);
    evidence.exceptions = [{ ...exception, securityApprovalRef: '' }];
    assert.notEqual(evaluateRelease(evidence, candidate, now).length, 0);
    evidence.exceptions = [{ ...exception, digest: evidence.artifacts.identity.digest }];
    assert.notEqual(evaluateRelease(evidence, candidate, now).length, 0);
  }
});

/** Run 3cb8b2bb37814f13b94bd422f10d71c5 / TASK-003 / AC-005: fail closed on incomplete or mismatched evidence. */
test('coverage, completed scans and retained SBOMs are required for the selected release', () => {
  const evidence = completeEvidence();
  assert.notEqual(evaluateRelease(evidence, { ...candidate, releaseDigest: digest('a') }, now).length, 0);
  assert.notEqual(evaluateRelease(evidence, { ...candidate, baseRevision: 'd'.repeat(40) }, now).length, 0);
  evidence.coverage.grievance.coveredLines -= 1;
  delete evidence.coverage.identity;
  evidence.artifacts.identity.sbomRef = '';
  evidence.artifacts.grievance.scanStatus = 'failed';
  assert.equal(evaluateRelease(evidence, candidate, now).length, 4);
});
