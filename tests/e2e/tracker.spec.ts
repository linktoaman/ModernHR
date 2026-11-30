import { browserCases, expect, test } from '../../frontend/testing/intakeBrowser';
import { employeeRoutes } from '../../frontend/src/employee/employeeApi';
import type { TrackerDetail, TrackerSummary } from '../../frontend/src/employee/employeeApi';
import type { CaseMessage, MessageSubmission } from '../../frontend/src/shared/messageApi';
import { staffRoutes } from '../../frontend/src/staff/staffApi';
import type { StaffActionRequest, StaffCase } from '../../frontend/src/staff/staffApi';

type Page = Parameters<Parameters<typeof test>[2]>[0]['page'];
type StaffReply = MessageSubmission & { action: 'sendMessage'; expectedRevision: number };

const namedReporter = 'Synthetic reporter identity';
const privateNote = 'Synthetic internal tracker note';
const privateResolution = 'Synthetic internal tracker resolution';
const closureGuidance = 'Synthetic separate contact guidance.';
const acknowledgedAt = '2026-01-01T10:00:00Z';
const closedAt = '2026-01-01T11:00:00Z';
const unknownId = '70d6dc34-48d3-4014-8ee0-f41f6403a694';
const unavailable = { status: 404, json: { code: 'case_not_found' } };
const modes = [
  { mode: 'named', label: 'Confidential named' },
  { mode: 'anonymous', label: 'Anonymous to case staff' },
] as const;

function trackerFixture() {
  const intake = browserCases();
  const employeeAttempts: MessageSubmission[] = [];
  const staffAttempts: (StaffReply | StaffActionRequest)[] = [];
  const messages = new Map<string, CaseMessage>();
  let revision = 0;
  let closed = false;
  let staffReadsByEmployee = 0;

  function summary(): TrackerSummary | undefined {
    const [receipt] = intake.committed.values();
    return receipt && { ...receipt, categoryId: 'example', status: closed ? 'Closed' : receipt.status };
  }

  function record({ text, retryToken }: MessageSubmission, senderSide: CaseMessage['senderSide']) {
    const key = `${senderSide}:${retryToken}`;
    const stored = messages.get(key);
    if (stored) return stored;
    const message = {
      messageId: globalThis.crypto.randomUUID(), text, sentAt: acknowledgedAt, senderSide,
      senderLabel: senderSide === 'staff' ? 'Case staff' : 'You',
    };
    messages.set(key, message);
    revision += 1;
    return message;
  }

  async function install(page: Page, actor: 'owner' | 'other' | 'staff') {
    let signedIn = true;
    await intake.install(page);
    await page.route('**/', async (route) => {
      if (!route.request().isNavigationRequest()) return route.fallback();
      const response = await route.fetch();
      const body = (await response.text()).replace('</head>', [
        '<meta name="company-signin" content="/synthetic-signin" />',
        '<meta name="company-signout" content="/synthetic-signout" />',
        '</head>',
      ].join(''));
      return route.fulfill({ response, body });
    });
    await page.route('**/synthetic-signout', async (route) => {
      expect(route.request().method()).toBe('POST');
      signedIn = false;
      await route.fulfill({ status: 204 });
    });
    await page.route('**/synthetic-signin', async (route) => {
      signedIn = true;
      await route.fulfill({ status: 302, headers: { location: `/${employeeRoutes.signIn}` } });
    });
    await page.route('**/api/v1/**', async (route) => {
      const { pathname } = new URL(route.request().url());
      const request = route.request();
      const current = summary();
      const employeeApi = '/api/v1/employee';
      const cases = `${employeeApi}/cases`;
      const staffApi = '/api/v1/staff';
      const isOwner = actor === 'owner';
      if (pathname.startsWith(employeeApi)) {
        if (!signedIn) return route.fulfill({ status: 401, json: { code: 'sign_in_required' } });
        if (pathname === `${employeeApi}/intake` || (pathname === cases && request.method() === 'POST' && isOwner)) {
          return route.fallback();
        }
        if (pathname === cases && request.method() === 'GET') {
          return route.fulfill({ json: isOwner && current ? [current] : [] });
        }
        if (!isOwner || !current) return route.fulfill(unavailable);
        if (pathname === `${cases}/${current.caseId}/messages` && request.method() === 'POST') {
          const input: MessageSubmission = request.postDataJSON();
          employeeAttempts.push(input);
          if (closed) return route.fulfill({ status: 409, json: { code: 'case_closed' } });
          const receipt = record(input, 'reporter');
          if (employeeAttempts.length === 1) return route.abort('connectionreset');
          return route.fulfill({ json: receipt });
        }
        if (pathname === `${cases}/${current.caseId}` && request.method() === 'GET') {
          const detail: TrackerDetail = {
            ...current,
            milestones: {
              submittedAt: current.submittedAt,
              acknowledgedAt: revision > 0 ? acknowledgedAt : null,
              closedAt: closed ? closedAt : null,
            },
            messages: [...messages.values()],
            canCompose: !closed,
            ...(closed ? { closureGuidance } : {}),
          };
          return route.fulfill({ json: detail });
        }
      }
      if (pathname.startsWith(staffApi)) {
        if (actor !== 'staff' || !signedIn) {
          if (pathname !== `${staffApi}/session`) staffReadsByEmployee += 1;
          return route.fulfill({ status: 403, json: { code: 'forbidden' } });
        }
        if (pathname === `${staffApi}/session`) return route.fulfill({ json: { queueKind: 'hr' } });
        if (!current) return route.fulfill(unavailable);
        const staffPath = `${staffApi}/cases/${current.caseId}`;
        if (pathname === `${staffPath}/actions` && request.method() === 'POST') {
          const input: StaffReply | StaffActionRequest = request.postDataJSON();
          staffAttempts.push(input);
          expect(input.expectedRevision).toBe(revision);
          if (input.action === 'sendMessage') return route.fulfill({ json: record(input, 'staff') });
          if (input.action === 'close') {
            expect(input.internalResolution).toBe(privateResolution);
            closed = true;
            revision += 1;
            return route.fulfill({ status: 204 });
          }
        }
        if (pathname === staffPath && request.method() === 'GET') {
          const staffReporter = current.mode === 'named' ? namedReporter : null;
          const detail: StaffCase = {
            caseId: current.caseId, categoryId: 'Synthetic category', submittedAt: current.submittedAt,
            revision, closed, conflict: false, mode: current.mode, queue: 'hr', owner: null,
            priority: null, timing: null, suggestedRoute: null, flags: [], answers: {},
            namedReporter: staffReporter, internalResolution: closed ? privateResolution : null,
            investigation: { notes: [{ id: 'note', text: privateNote, createdAt: acknowledgedAt }], tasks: [] },
            capabilities: closed ? ['readResolution'] : ['sendMessage', 'close', 'readResolution'],
            messages: Array.from(messages.values(), (message) => ({
              ...message,
              senderLabel: message.senderSide === 'staff' ? 'Case staff' : staffReporter ?? 'Reporter (anonymous)',
            })),
          };
          return route.fulfill({ json: detail });
        }
      }
      return route.fulfill(unavailable);
    });
  }

  return { intake, install, employeeAttempts, staffAttempts, employeeStaffReads: () => staffReadsByEmployee };
}

for (const { mode, label } of modes) {
  /** ab71633e3b9745a5a5742419a59990ca TASK-003 AC-005: verifies tracker re-entry, privacy, retry, replies, and closure in each browser flow. */
  test(`${mode}: owner re-enters the tracker and exchanges messages until closure`, async ({
    page, browser,
  }) => {
    const fixture = trackerFixture();
    await fixture.install(page, 'owner');
    await page.goto(`/${employeeRoutes.intake}`);
    await page.getByRole('radio', { name: label }).check();
    await page.getByLabel('Category (required)').selectOption('example');
    await page.getByLabel('What happened? (required)').fill('Synthetic grievance for follow-up.');
    await page.getByRole('button', { name: 'Submit grievance' }).click();
    await expect(page.getByRole('heading', { name: 'Grievance received' })).toBeVisible();
    const [receipt] = fixture.intake.committed.values();
    expect(receipt.mode).toBe(mode);

    await page.getByRole('button', { name: 'Sign out' }).click();
    await expect(page.getByRole('heading', { name: 'Company sign-in required' })).toBeVisible();
    await expect(page.getByText(receipt.caseId, { exact: true })).toHaveCount(0);
    await expect(page.getByRole('link', { name: 'My grievances' })).toHaveCount(0);
    await page.getByRole('link', { name: 'Sign in with company account' }).click();
    await expect(page.getByRole('heading', { name: 'Signed in to Workplace Grievances' })).toBeVisible();
    await page.getByRole('link', { name: 'My grievances' }).click();
    const caseLink = page.getByRole('link', { name: new RegExp(receipt.caseId) });
    await expect(caseLink).toBeVisible();
    await expect(page.getByText(label, { exact: true })).toBeVisible();
    await caseLink.click();
    await expect(page.getByText('No messages yet.')).toBeVisible();

    const baseURL = new URL(page.url()).origin;
    const other = await browser.newPage({ baseURL });
    const staff = await browser.newPage({ baseURL });
    try {
      await fixture.install(other, 'other');
      await fixture.install(staff, 'staff');
      await other.goto(`/${employeeRoutes.grievances}`);
      await expect(other.getByText('You haven’t submitted any grievances yet.')).toBeVisible();
      await expect(other.getByText(receipt.caseId, { exact: true })).toHaveCount(0);
      for (const caseId of [receipt.caseId, unknownId]) {
        await other.goto(`/${employeeRoutes.case(caseId)}`);
        await expect(other.getByRole('heading', { name: 'Case unavailable' })).toBeVisible();
        await expect(other.getByRole('alert')).toHaveText('This case cannot be accessed.');
        await expect(other.getByText(caseId, { exact: true })).toHaveCount(0);
        await expect(other.getByRole('button', { name: 'Send message' })).toHaveCount(0);
      }

      const reporterText = 'Synthetic reporter follow-up.';
      const composer = page.getByRole('textbox', { name: 'Message' });
      const send = page.getByRole('button', { name: 'Send message' });
      await composer.fill(reporterText);
      await send.click();
      await expect(page.getByRole('alert')).toHaveText(/Sending could not be confirmed/);
      await expect(composer).toHaveValue(reporterText);
      await expect(page.getByText(reporterText, { exact: true })).toHaveCount(0);
      await send.click();
      await expect(page.getByText(reporterText, { exact: true })).toHaveCount(1);
      await expect(composer).toHaveValue('');
      expect(fixture.employeeAttempts).toEqual(Array.from({ length: 2 }, () => ({
        text: reporterText, retryToken: fixture.employeeAttempts[0].retryToken,
      })));
      expect(fixture.employeeAttempts[0].retryToken).toEqual(expect.any(String));

      await staff.goto(`/${staffRoutes.case(receipt.caseId, 'messages')}`);
      await expect(staff.getByText(reporterText, { exact: true })).toBeVisible();
      const reporterLabel = mode === 'named' ? namedReporter : 'Reporter (anonymous)';
      await expect(staff.getByRole('listitem').filter({ hasText: reporterText })).toContainText(reporterLabel);
      if (mode === 'anonymous') await expect(staff.getByText(namedReporter, { exact: true })).toHaveCount(0);
      const staffText = 'Synthetic case team reply.';
      await staff.getByRole('textbox', { name: 'Message' }).fill(staffText);
      await staff.getByRole('button', { name: 'Send message' }).click();
      await expect(staff.getByText('Message sent.', { exact: true })).toBeVisible();
      expect(fixture.staffAttempts[0]).toEqual({
        action: 'sendMessage', expectedRevision: 1, retryToken: expect.any(String), text: staffText,
      });
      await page.getByRole('button', { name: 'Refresh messages' }).click();
      await expect(page.getByRole('listitem').filter({ hasText: staffText })).toContainText('Case staff');
      await expect(page.locator(`aside time[datetime="${acknowledgedAt}"]`)).toBeVisible();
      await expect(page.getByRole('link', { name: 'Case operations' })).toHaveCount(0);
      await expect(page.locator('a[href^="#/staff/"]')).toHaveCount(0);
      expect(fixture.employeeStaffReads()).toBe(0);

      const late = 'Synthetic unsent draft at closure.';
      await composer.fill(late);
      await staff.getByRole('link', { name: 'Resolution' }).click();
      await staff.getByLabel('Internal resolution').fill(privateResolution);
      await staff.getByRole('button', { name: 'Review closure' }).click();
      await staff.getByRole('dialog', { name: 'Confirm case closure' })
        .getByRole('button', { name: 'Close case' }).click();
      await expect(staff.getByText('Case closed.', { exact: true })).toBeVisible();
      await expect(staff.getByText(privateResolution, { exact: true })).toBeVisible();
      await staff.getByRole('link', { name: 'Follow-up messages' }).click();
      await expect(staff.getByText('This case is closed and read-only.')).toBeVisible();
      await expect(staff.getByRole('button', { name: 'Send message' })).toHaveCount(0);

      await send.click();
      await expect(page.getByRole('alert')).toHaveText('The case is closed. Your message was not sent.');
      await expect(page.getByText('This case is closed', { exact: true })).toBeVisible();
      await expect(page.getByText(closureGuidance)).toBeVisible();
      await expect(page.getByText(/outside this workspace may reveal your identity/)).toBeVisible();
      await expect(composer).toHaveCount(0);
      for (const text of [privateNote, privateResolution, namedReporter, late]) {
        await expect(page.getByText(text, { exact: true })).toHaveCount(0);
      }
      await expect(page.getByText(reporterText, { exact: true })).toHaveCount(1);
      await expect(page.getByText(staffText, { exact: true })).toHaveCount(1);
      await page.getByRole('link', { name: 'Back to my grievances' }).click();
      await expect(page.getByRole('row').filter({ hasText: receipt.caseId })).toContainText('Closed');

      await page.goto(`/${staffRoutes.case(receipt.caseId, 'resolution')}`);
      await expect(page.getByText('Case unavailable', { exact: true })).toBeVisible();
      await expect(page.getByText(privateResolution, { exact: true })).toHaveCount(0);
      await expect(page.getByRole('navigation', { name: 'Case sections' })).toHaveCount(0);
      expect(fixture.employeeStaffReads()).toBeGreaterThan(0);
    } finally {
      await Promise.all([staff.close(), other.close()]);
    }
  });
}
