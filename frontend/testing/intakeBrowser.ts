import type { Page } from '@playwright/test';
import type { EmployeeCase, IntakePolicy, Submission } from '../src/employee/employeeApi';

export { expect, test } from '@playwright/test';

const checks = [{ questionId: 'urgent', equalsAnswer: 'yes' },
  { questionId: 'conflict', equalsAnswer: 'yes' }] as const;

const policy: IntakePolicy = {
  policyVersion: 'synthetic-v1',
  modes: [
    { id: 'named', disclosure: 'Synthetic named notice.', named: true },
    { id: 'anonymous', disclosure: 'Synthetic anonymous notice.', named: false },
  ],
  categories: [{
    id: 'example', label: 'Synthetic category', questions: [
      { id: 'narrative', prompt: 'What happened?', required: true, maximumLength: 250 },
      { id: 'urgent', prompt: 'Immediate concern', required: false, maximumLength: 3,
        choices: ['yes', 'no'] },
      { id: 'details', prompt: 'Follow-up details', required: false, maximumLength: 250,
        when: checks[0] },
      { id: 'conflict', prompt: 'Case team involved?', required: false, maximumLength: 3,
        choices: ['yes', 'no'] },
    ],
  }],
  notices: ['Synthetic privacy notice.'],
  urgentChannels: ['Synthetic urgent direction (not a real channel).'],
  guidanceRules: [
    { categoryId: 'example', kind: 'urgent', when: checks[0] },
    { categoryId: 'example', kind: 'conflict', when: checks[1] },
  ],
};

export function browserCases() {
  const attempts: Submission[] = [];
  const committed = new Map<string, EmployeeCase>();

  async function install(page: Page, {
    owner = true, interruptFirst = false,
  }: { owner?: boolean; interruptFirst?: boolean } = {}) {
    await page.route('**/employee/**', async (route) => {
      const { pathname } = new URL(route.request().url());
      if (pathname === '/api/v1/employee/intake') {
        await route.fulfill({ status: 200, json: policy });
      } else if (pathname === '/api/v1/employee/cases' && route.request().method() === 'POST') {
        const input: Submission = route.request().postDataJSON();
        attempts.push(input);
        const receipt = committed.get(input.retryToken) ?? {
          caseId: globalThis.crypto.randomUUID(), mode: input.mode,
          status: 'Submitted', submittedAt: '2026-01-01T09:00:00Z',
        };
        committed.set(input.retryToken, receipt);
        if (interruptFirst && attempts.length === 1) {
          await route.abort('connectionreset');
        } else {
          await route.fulfill({ status: 201, json: receipt });
        }
      } else if (pathname.startsWith('/api/v1/employee/cases/')) {
        const stored = Array.from(committed.values())
          .find(({ caseId }) => pathname.endsWith(`/${caseId}`));
        if (owner && stored) {
          await route.fulfill({ status: 200, json: stored });
        } else {
          await route.fulfill({ status: 404, json: { code: 'case_not_found' } });
        }
      } else if (route.request().isNavigationRequest()) {
        const response = await route.fetch();
        const body = (await response.text()).replace('</head>',
          '<meta name="company-signout" content="/synthetic-signout" /></head>');
        await route.fulfill({ response, body });
      } else {
        await route.continue();
      }
    });
  }

  return { attempts, committed, install };
}
