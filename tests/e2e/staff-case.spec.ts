import { expect, test } from '../../frontend/testing/intakeBrowser';
import { staffRoutes } from '../../frontend/src/staff/staffApi';
import type { StaffActionRequest, StaffCase } from '../../frontend/src/staff/staffApi';

type Page = Parameters<Parameters<typeof test>[2]>[0]['page'];

const transferId = 'c9336f05-6970-4b2f-b76a-60473fbfef35';
const intakeId = 'c9336f05-6970-4b2f-b76a-60473fbfef36';
const unknownId = 'c9336f05-6970-4b2f-b76a-60473fbfef37';
const evidenceId = 'c9336f05-6970-4b2f-b76a-60473fbfef38';
const staffApi = '/api/v1/staff';
const narrative = 'Synthetic restricted case narrative.';
const named = 'Synthetic named reporter';
const resolution = 'Synthetic restricted resolution.';
const submittedAt = '2026-01-01T09:00:00Z';

function browserFixture() {
  const actions: StaffActionRequest[] = [];
  const evidenceReads: { actor: string; status: number }[] = [];
  let queue = 'hr';
  let revision = 2;
  let closed = false;
  let savedResolution: string | null = null;

  function report(caseId: string): StaffCase {
    const isIntake = caseId === intakeId;
    const current = isIntake ? 'independent' : queue;
    return {
      caseId, categoryId: 'Synthetic grievance', queue: current, owner: null, priority: null,
      submittedAt, revision, timing: null, closed: !isIntake && closed,
      conflict: current === 'independent', mode: isIntake ? 'anonymous' : 'named',
      suggestedRoute: null, flags: [], answers: { narrative }, namedReporter: isIntake ? null : named,
      internalResolution: isIntake ? null : savedResolution,
      investigation: { notes: [], tasks: [] },
      evidence: isIntake ? [] : [{ evidenceId, mediaType: 'application/pdf', byteCount: 9, availableAt: submittedAt }],
      capabilities: isIntake ? [] : closed ? ['readResolution'] : current === 'hr'
        ? ['reportConflict'] : ['close', 'readResolution', 'addNote', 'uploadEvidence'],
    };
  }

  async function install(page: Page, actor: 'hr' | 'independent') {
    await page.route(`**${staffApi}/**`, async (route) => {
      const { pathname, searchParams } = new URL(route.request().url());
      const path = pathname.slice(staffApi.length);
      if (path === '/session') {
        await route.fulfill({ json: { queueKind: actor } });
        return;
      }
      if (path === '/queues') {
        const rows = [intakeId, transferId].map(report).filter((item) => (
          item.queue === actor && item.closed === (searchParams.get('status') === 'closed')
        )).map(({ caseId, categoryId, owner, priority, timing }) => ({
          caseId, categoryId, owner, priority, timing,
        }));
        await route.fulfill({ json: { items: rows, total: rows.length, nextCursor: null, queueKind: actor } });
        return;
      }
      const [, , caseId, section, requestedEvidence] = path.split('/');
      const detail = [intakeId, transferId].includes(caseId) ? report(caseId) : undefined;
      const mayRead = detail?.queue === actor;
      if (section === 'evidence' && requestedEvidence) {
        const status = mayRead && caseId === transferId && requestedEvidence === evidenceId ? 200 : 404;
        evidenceReads.push({ actor, status });
        if (status === 200) {
          await route.fulfill({ status, contentType: 'application/octet-stream', body: 'synthetic' });
        } else {
          await route.fulfill({ status, json: { code: 'case_not_found' } });
        }
        return;
      }
      if (!mayRead) {
        await route.fulfill({ status: 404, json: { code: 'case_not_found' } });
        return;
      }
      if (section === 'actions' && route.request().method() === 'POST') {
        const command: StaffActionRequest = route.request().postDataJSON();
        actions.push(command);
        if (command.expectedRevision !== revision || closed) {
          await route.fulfill({ status: 409, json: { code: 'case_revision_conflict' } });
        } else if (command.action === 'reportConflict' && actor === 'hr') {
          queue = 'independent';
          revision += 1;
          await route.fulfill({ json: { transferred: true } });
        } else if (command.action === 'close' && actor === 'independent') {
          closed = true;
          revision += 1;
          savedResolution = command.internalResolution;
          await route.fulfill({ json: { caseId, queue, revision } });
        } else {
          await route.fulfill({ status: 400, json: { code: 'invalid_action' } });
        }
        return;
      }
      await route.fulfill({ json: detail });
    });
  }

  return { actions, evidenceReads, install };
}

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-005 AC-009: verifies UI isolation, transfer confirmation, and saved route denial against a synthetic API. */
test('isolates intake conflicts and clears former staff access after transfer', async ({ page, browser }) => {
  const fixture = browserFixture();
  await fixture.install(page, 'hr');
  await page.goto(staffRoutes.queue);
  await expect(page.getByText('1 open case', { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: intakeId })).toHaveCount(0);
  const unavailable = page.getByText('This case cannot be accessed.', { exact: true });
  for (const id of [intakeId, unknownId]) {
    await page.goto(staffRoutes.case(id));
    await expect(unavailable).toBeVisible();
    await expect(page.getByText(narrative)).toHaveCount(0);
  }

  const savedInvestigation = staffRoutes.case(transferId, 'investigation');
  await page.goto(savedInvestigation);
  const download = page.waitForEvent('download');
  await page.getByRole('button', { name: `Download evidence ${evidenceId}` }).click();
  expect((await download).suggestedFilename()).toBe('evidence');
  await page.getByRole('link', { name: 'Triage' }).click();
  await expect(page.getByText(narrative)).toBeVisible();
  await page.getByRole('button', { name: 'Report conflict and transfer' }).click();
  const confirmation = page.getByRole('dialog', { name: 'Confirm case transfer' });
  await expect(confirmation).toBeVisible();
  await confirmation.getByRole('button', { name: 'Cancel' }).click();
  expect(fixture.actions).toHaveLength(0);
  await page.getByRole('button', { name: 'Report conflict and transfer' }).click();
  await confirmation.getByRole('button', { name: 'Transfer case' }).click();
  await expect(page.getByText('Case transferred.', { exact: true })).toBeVisible();
  await expect(page.getByText('0 open cases', { exact: true })).toBeVisible();
  await expect(page.getByText(narrative)).toHaveCount(0);
  expect(fixture.actions).toEqual([{ action: 'reportConflict', expectedRevision: 2, retryToken: expect.any(String) }]);

  for (const saved of [savedInvestigation, staffRoutes.case(transferId, 'messages')]) {
    await page.goto(saved);
    await expect(unavailable).toBeVisible();
    await expect(page.getByText(named)).toHaveCount(0);
    await expect(page.getByText(narrative)).toHaveCount(0);
    await expect(page.getByRole('button', { name: /Download evidence/ })).toHaveCount(0);
  }
  const savedEvidence = `${staffApi}/cases/${transferId}/evidence/${evidenceId}`;
  expect(await page.evaluate(async (url) => (await fetch(url)).status, savedEvidence)).toBe(404);
  expect(fixture.evidenceReads).toEqual([{ actor: 'hr', status: 200 }, { actor: 'hr', status: 404 }]);

  const independent = await browser.newPage({ baseURL: new URL(page.url()).origin });
  try {
    await fixture.install(independent, 'independent');
    await independent.goto(staffRoutes.queue);
    await expect(independent.getByRole('heading', { name: 'Independent case queue' })).toBeVisible();
    await expect(independent.getByText('2 open cases', { exact: true })).toBeVisible();
    await independent.getByRole('link', { name: intakeId }).click();
    await expect(independent.getByText(narrative)).toBeVisible();
    await expect(independent.getByText(named)).toHaveCount(0);
    await independent.goto(savedInvestigation);
    await expect(independent.getByText(named)).toBeVisible();
    await expect(independent.getByRole('button', { name: `Download evidence ${evidenceId}` })).toBeVisible();
  } finally {
    await independent.close();
  }
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-005 AC-009: verifies the browser reflects closure across queues, investigations and the messaging placeholder. */
test('confirmed closure moves the case and makes saved workspace sections read-only', async ({ page }) => {
  const fixture = browserFixture();
  await fixture.install(page, 'hr');
  await page.goto(staffRoutes.case(transferId));
  await page.getByRole('button', { name: 'Report conflict and transfer' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Transfer case' }).click();
  await expect(page.getByText('Case transferred.', { exact: true })).toBeVisible();
  await page.unroute(`**${staffApi}/**`);
  await fixture.install(page, 'independent');
  await page.goto(staffRoutes.case(transferId, 'resolution'));
  await page.getByLabel('Internal resolution').fill(resolution);
  await page.getByRole('button', { name: 'Review closure' }).click();
  await page.getByRole('dialog', { name: 'Confirm case closure' }).getByRole('button', { name: 'Close case' }).click();
  await expect(page.getByText('Case closed.', { exact: true })).toBeVisible();
  await expect(page.getByText(resolution)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Review closure' })).toHaveCount(0);
  expect(fixture.actions[1]).toEqual({
    action: 'close', internalResolution: resolution, expectedRevision: 3, retryToken: expect.any(String),
  });
  await page.getByRole('link', { name: 'Follow-up messages' }).click();
  await expect(page.getByText('This case is closed and read-only.')).toBeVisible();
  await expect(page.getByRole('button', { name: /send/i })).toHaveCount(0);
  await page.getByRole('link', { name: 'Investigation' }).click();
  await expect(page.getByRole('heading', { name: 'Investigation notes' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Add note' })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Attach evidence' })).toHaveCount(0);
  await page.getByRole('link', { name: 'Back to case queue' }).click();
  await expect(page.getByRole('link', { name: transferId })).toBeVisible();
  await page.getByRole('link', { name: 'Open', exact: true }).click();
  await expect(page.getByText('1 open case', { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: transferId })).toHaveCount(0);
});
