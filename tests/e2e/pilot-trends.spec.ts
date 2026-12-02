import { expect, test } from '../../frontend/testing/intakeBrowser';
import type { ApprovedView } from '../../frontend/src/oversight/oversightApi';

const views = [
  { periodId: 'fixture-window', sliceId: 'fixture-all', label: 'Synthetic window' },
  { periodId: 'fixture-overlap', sliceId: 'fixture-primary', label: 'Synthetic overlap' },
  { periodId: 'fixture-missing', sliceId: 'fixture-all', label: 'Synthetic unavailable window' },
] satisfies ApprovedView[];
const caseKey = '70d6dc34-48d3-4014-8ee0-f41f6403a694';
const privateNarrative = 'Synthetic private narrative that should never render';

function projection(view: ApprovedView, version: string, hiddenValue: number) {
  return {
    periodId: view.periodId,
    sliceId: view.sliceId,
    version,
    categories: [
      { id: 'largest', label: 'Synthetic Category A', value: 24, suppressed: false },
      { id: 'other', label: 'Synthetic Category B', value: 12, suppressed: false },
      { id: 'hidden', label: 'Synthetic Category C', value: hiddenValue, suppressed: true },
      { id: 'empty', label: 'Synthetic Category D', value: null, suppressed: false },
    ],
    acknowledgment: { id: 'acknowledgment', label: 'Staff acknowledgment', value: 60, suppressed: false },
    resolution: [{ id: 'tier', label: 'Synthetic tier', value: 50, suppressed: false }],
    caseId: caseKey,
    narrative: privateNarrative,
    total: hiddenValue + 36,
    denominator: 13579,
    chartMaximum: hiddenValue,
  };
}

test.beforeEach(async ({ page }) => {
  await page.route(/\/oversight\/trends(?:\?.*)?$/, async (route) => {
    const response = await route.fetch();
    const body = (await response.text()).replace('</head>',
      `<meta name="oversight-approved-views" content='${JSON.stringify(views)}'></head>`);
    await route.fulfill({ response, body });
  });
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-004 AC-006: verifies released-only scaling, approved switches and clearing withdrawn data. */
test('renders only allowed aggregates and never scales by withheld groups', async ({ page }) => {
  const requests: string[] = [];
  let withdrawn = false;
  await page.route('**/api/v1/**', async (route) => {
    const { pathname, search } = new URL(route.request().url());
    if (pathname === '/api/v1/oversight/') return route.fulfill({ status: 204 });
    if (pathname !== '/api/v1/oversight/snapshots') return route.fulfill({ status: 403 });
    requests.push(search);
    expect(route.request().method()).toBe('GET');
    const selected = views.find((view) => (
      search === `?periodId=${view.periodId}&sliceId=${view.sliceId}`
    ));
    expect(selected).toBeDefined();
    if (!selected || withdrawn || selected === views[2]) {
      return route.fulfill({ status: 404, json: { code: 'snapshot_unavailable' } });
    }
    return route.fulfill({
      json: selected === views[0]
        ? projection(selected, 'fixture-v1', 98765) : projection(selected, 'fixture-v2', 45678),
    });
  });

  await page.goto('/oversight/trends?periodId=unapproved&sliceId=custom');
  const main = page.getByRole('main');
  const selector = page.getByRole('combobox', { name: 'Approved period and slice' });
  await expect(main.getByRole('heading', { name: 'Pilot trends' })).toBeVisible();
  await expect(main.getByText(/Related totals or groups may be withheld/)).toBeVisible();
  await expect(main.getByText(/Automatic receipts do not count as staff acknowledgment/)).toBeVisible();
  await expect(selector.getByRole('option')).toHaveText(views.map((view) => view.label));

  const assertSafeChart = async () => {
    await expect(main.getByText('60%')).toBeVisible();
    await expect(main.getByText('50%')).toBeVisible();
    await expect(main.getByText('Suppressed for privacy')).toBeVisible();
    await expect(main.getByText('Unavailable', { exact: true })).toBeVisible();
    const bars = main.locator('dd svg rect[fill="var(--accent)"]');
    await expect(bars).toHaveCount(2);
    await expect(bars.nth(0)).toHaveAttribute('width', '100');
    await expect(bars.nth(1)).toHaveAttribute('width', '50');
    await expect(main.locator('dd').filter({ hasText: 'Suppressed for privacy' }).locator('svg')).toHaveCount(0);
    await expect(main.getByRole('link')).toHaveCount(0);
    const html = await main.innerHTML();
    expect(html).not.toContain(caseKey);
    expect(html).not.toContain(privateNarrative);
    expect(html).not.toMatch(/98,?765|45,?678|98,?801|45,?714|13,?579|fixture-v[12]/);
  };

  await expect(main.getByText('Published trends for Synthetic window.')).toBeVisible();
  await assertSafeChart();
  await selector.focus();
  await selector.selectOption('fixture-overlap:fixture-primary');
  await expect(main.getByText('Published trends for Synthetic overlap.')).toBeVisible();
  await expect(selector).toBeFocused();
  await assertSafeChart();

  withdrawn = true;
  for (const key of ['fixture-window:fixture-all', 'fixture-missing:fixture-all']) {
    await selector.selectOption(key);
    await expect(main.getByText('Published trends are unavailable.')).toBeVisible();
    await expect(main.getByRole('heading', { name: 'Grievance categories' })).toHaveCount(0);
    await expect(main.getByText(/^(60|50)%$/)).toHaveCount(0);
    await expect(main.locator('dd svg')).toHaveCount(0);
  }
  expect([...new Set(requests)]).toEqual([
    '?periodId=fixture-window&sliceId=fixture-all',
    '?periodId=fixture-overlap&sliceId=fixture-primary',
    '?periodId=fixture-missing&sliceId=fixture-all',
  ]);
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-004 AC-006: verifies denied roles cannot load a report in the browser. */
for (const status of [401, 403]) {
  test(`denies report access when workspace discovery returns ${status}`, async ({ page }) => {
    const snapshotRequests: string[] = [];
    await page.route('**/api/v1/**', async (route) => {
      const { pathname } = new URL(route.request().url());
      if (pathname.endsWith('/snapshots')) snapshotRequests.push(pathname);
      await route.fulfill({ status });
    });

    await page.goto('/oversight/trends');
    await expect(page.getByText('This restricted workspace cannot be accessed.')).toBeVisible();
    await expect(page.getByRole('link', { name: 'Reports' })).toHaveCount(0);
    await expect(page.getByRole('combobox', { name: 'Approved period and slice' })).toHaveCount(0);
    expect(snapshotRequests).toEqual([]);
  });
}
