import { browserCases, expect, test } from '../../frontend/testing/intakeBrowser';
import { employeeRoutes } from '../../frontend/src/employee/employeeApi';

const modes = [
  { id: 'named', label: 'Confidential named' },
  { id: 'anonymous', label: 'Anonymous to case staff' },
] as const;

for (const { id, label } of modes) {
  /** b787f3d5b5b6414a862a7ce9e83f9693 TASK-004 AC-007: both modes submit and reload, while a second browser session sees the missing receipt state. */
  test(`${id} receipt reloads for its owner and is unavailable to another session`, async ({
    page, browser,
  }) => {
    const cases = browserCases();
    await cases.install(page);
    await page.goto('/employee/intake');
    await page.getByRole('radio', { name: label }).check();
    await page.getByLabel('Category (required)').selectOption('example');
    const notes = 'Authored synthetic text — café, "handoff", and shifts.';
    await page.getByLabel('What happened? (required)').fill(notes);
    await page.getByRole('button', { name: 'Submit grievance' }).click();
    await expect(page.getByRole('heading', { name: 'Grievance received' })).toBeVisible();
    expect(cases.attempts).toEqual([{
      policyVersion: 'synthetic-v1', mode: id, categoryId: 'example',
      answers: { narrative: notes }, retryToken: expect.any(String),
    }]);
    const [receipt] = cases.committed.values();
    const receiptPath = `/employee/receipt/${receipt.caseId}`;
    await page.goto(receiptPath);
    await expect(page.getByText(receipt.caseId, { exact: true })).toBeVisible();
    await expect(page.getByText(label, { exact: true })).toBeVisible();

    const outsider = await browser.newPage({ baseURL: new URL(page.url()).origin });
    try {
      await cases.install(outsider, { owner: false });
      for (const path of [receiptPath, '/employee/receipt/2941bb98-550a-4c07-affa-d759c0f0080a']) {
        await outsider.goto(path);
        await expect(outsider.getByText('Receipt unavailable', { exact: true })).toBeVisible();
        await expect(outsider.getByRole('heading', { name: 'Grievance received' })).toHaveCount(0);
        await expect(outsider.getByText(receipt.caseId, { exact: true })).toHaveCount(0);
      }
    } finally {
      await outsider.close();
    }
  });
}

/** b787f3d5b5b6414a862a7ce9e83f9693 TASK-004 AC-007: branch cleanup and emergency/conflict guidance precede a recoverable lost response. */
test('removes obsolete answers, shows urgent and conflict guidance, and retries the same request', async ({
  page,
}) => {
  const cases = browserCases();
  await cases.install(page, { interruptFirst: true });
  await page.goto('/employee/intake');
  const named = page.getByRole('radio', { name: 'Confidential named' });
  const anonymous = page.getByRole('radio', { name: 'Anonymous to case staff' });
  await named.check();
  await expect(named).toBeChecked();
  await expect(page.getByText('Synthetic named notice.')).toBeVisible();
  await anonymous.check();
  await expect(anonymous).toBeChecked();
  await expect(page.getByText('Synthetic anonymous notice.')).toBeVisible();
  await page.getByLabel('Category (required)').selectOption('example');
  const submit = page.getByRole('button', { name: 'Submit grievance' });
  const narrative = page.getByLabel('What happened? (required)');
  await submit.click();
  await expect(narrative).toBeFocused();
  await expect(narrative).toHaveAttribute('aria-invalid', 'true');
  expect(cases.attempts).toHaveLength(0);
  await narrative.fill('Synthetic urgent report.');

  const urgent = page.getByLabel('Immediate concern');
  const details = page.getByLabel('Follow-up details');
  const guidance = page.getByText(/Submitting a grievance is not an emergency response/);
  await urgent.selectOption('yes');
  await details.fill('Obsolete synthetic detail.');
  await urgent.selectOption('no');
  await expect(details).toHaveCount(0);
  await expect(guidance).toHaveCount(0);
  await urgent.selectOption('yes');
  await expect(details).toHaveValue('');
  await page.getByLabel('Case team involved?').selectOption('yes');
  await expect(guidance).toBeVisible();
  await expect(page.getByText('Synthetic urgent direction (not a real channel).')).toBeVisible();
  await expect(page.getByText('Independent handling', { exact: true })).toBeVisible();
  await expect(page.getByText(/not the usual case team/)).toBeVisible();
  await expect(submit).toBeVisible();
  expect(await guidance.evaluate((node) => Boolean(node.compareDocumentPosition(
    document.querySelector('button[type="submit"]')!,
  ) & Node.DOCUMENT_POSITION_FOLLOWING))).toBe(true);
  expect(cases.attempts).toHaveLength(0);

  await submit.click();
  const retry = page.getByRole('button', { name: 'Retry submission' });
  await expect(retry).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Grievance received' })).toHaveCount(0);
  await expect(narrative).toHaveValue('Synthetic urgent report.');
  expect(cases.attempts[0].answers).toEqual({
    narrative: 'Synthetic urgent report.', urgent: 'yes', conflict: 'yes',
  });
  await retry.click();
  await expect(page.getByRole('heading', { name: 'Grievance received' })).toBeVisible();
  expect(cases.attempts).toEqual([cases.attempts[0], cases.attempts[0]]);
  expect(cases.committed.size).toBe(1);
  const [receipt] = cases.committed.values();
  expect(new URL(page.url()).hash).toBe(employeeRoutes.receipt(receipt.caseId));
});
