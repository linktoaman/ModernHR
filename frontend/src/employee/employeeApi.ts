import { isCaseMessage, isTimestamp } from '../shared/messageApi';
import type { CaseMessage, MessageSubmission } from '../shared/messageApi';

const employeeApi = '/api/v1/employee';

export const employeeRoutes = {
  signIn: '#/employee/signin',
  intake: '#/employee/intake',
  grievances: '#/employee/cases',
  receipt: (caseId: string) => `#/employee/receipt/${encodeURIComponent(caseId)}`,
  case: (caseId: string) => `#/employee/cases/${encodeURIComponent(caseId)}`,
};

export type ReportingMode = { id: string; disclosure: string; named: boolean };
export type Condition = { questionId: string; equalsAnswer: string };
export type Question = {
  id: string;
  prompt: string;
  required: boolean;
  maximumLength: number;
  choices?: string[] | null;
  when?: Condition | null;
};

export type IntakePolicy = {
  policyVersion: string;
  modes: ReportingMode[];
  categories: { id: string; label: string; questions: Question[] }[];
  notices: string[];
  urgentChannels: string[];
  guidanceRules?: { categoryId: string; kind: 'urgent' | 'conflict'; when: Condition }[];
};

export type Submission = {
  policyVersion: string;
  mode: string;
  categoryId: string;
  answers: Record<string, string>;
  retryToken: string;
};

export type EmployeeCase = {
  caseId: string;
  status: string;
  mode: string;
  submittedAt: string;
};

export type TrackerSummary = EmployeeCase & { categoryId: string };

export type TrackerDetail = TrackerSummary & {
  milestones: { submittedAt: string; acknowledgedAt: string | null; closedAt: string | null };
  messages: CaseMessage[];
  canCompose: boolean;
  closureGuidance?: string;
};

export type AccessFailure = 'sign-in-required' | 'not-eligible' | 'unavailable';

export class EmployeeApiError extends Error {
  constructor(
    readonly status: number,
    readonly code?: string,
    readonly fields?: Record<string, string[]>,
  ) {
    super('Employee request failed.');
  }
}

export function accessFailure(error: unknown): AccessFailure | undefined {
  if (error instanceof EmployeeApiError) {
    if (error.status === 401) return 'sign-in-required';
    if (error.code === 'eligibility_required') return 'not-eligible';
    if (error.status === 403) return 'unavailable';
  }
  return undefined;
}

async function request(
  path: string, status: number, signal: AbortSignal, submission?: Submission | MessageSubmission,
) {
  const response = await fetch(`${employeeApi}${path}`, {
    signal,
    cache: 'no-store',
    credentials: 'same-origin',
    redirect: 'error',
    headers: submission
      ? { Accept: 'application/json', 'Content-Type': 'application/json' }
      : { Accept: 'application/json' },
    method: submission ? 'POST' : 'GET',
    body: submission ? JSON.stringify(submission) : undefined,
  });

  if (response.status !== status) {
    const error = await response.json().catch(() => null);
    throw new EmployeeApiError(response.status, error?.code, error?.fields);
  }
  return response.json();
}

export async function loadPolicy(signal: AbortSignal): Promise<IntakePolicy> {
  const policy = await request('/intake', 200, signal);
  if (!policy?.policyVersion || !Array.isArray(policy.modes) || !Array.isArray(policy.categories)
    || !Array.isArray(policy.notices) || !Array.isArray(policy.urgentChannels)
    || policy.urgentChannels.length === 0) {
    throw new EmployeeApiError(503);
  }
  return policy;
}

function readCase(value: EmployeeCase | null): EmployeeCase {
  if (!value || !isCaseId(value.caseId) || typeof value.mode !== 'string'
    || typeof value.status !== 'string' || typeof value.submittedAt !== 'string'
    || !Number.isFinite(Date.parse(value.submittedAt))) {
    throw new EmployeeApiError(503);
  }
  return value;
}

export function isCaseId(value: unknown): value is string {
  return typeof value === 'string' && /^[\da-f]{8}-(?:[\da-f]{4}-){3}[\da-f]{12}$/i.test(value);
}

export async function submitCase(submission: Submission, signal: AbortSignal) {
  return readCase(await request('/cases', 201, signal, submission));
}

export async function loadCase(caseId: string, signal: AbortSignal) {
  const item = readCase(await request(`/cases/${encodeURIComponent(caseId)}`, 200, signal));
  if (item.caseId.toLowerCase() !== caseId.toLowerCase()) throw new EmployeeApiError(404);
  return item;
}

function readSummary(value: TrackerSummary | null): TrackerSummary {
  readCase(value);
  if (!value || typeof value.categoryId !== 'string') throw new EmployeeApiError(503);
  return value;
}

export async function listGrievances(signal: AbortSignal): Promise<TrackerSummary[]> {
  const items = await request('/cases', 200, signal);
  if (!Array.isArray(items)) throw new EmployeeApiError(503);
  return items.map(readSummary);
}

export async function loadTrackerCase(caseId: string, signal: AbortSignal): Promise<TrackerDetail> {
  if (!isCaseId(caseId)) throw new EmployeeApiError(404);
  const detail: TrackerDetail = await request(`/cases/${caseId}`, 200, signal);
  const { milestones, messages, canCompose, closureGuidance } = detail ?? {};
  if (readSummary(detail).caseId.toLowerCase() !== caseId.toLowerCase()) {
    throw new EmployeeApiError(404);
  }
  if (!isTimestamp(milestones?.submittedAt)
    || (milestones.acknowledgedAt !== null && !isTimestamp(milestones.acknowledgedAt))
    || (milestones.closedAt !== null && !isTimestamp(milestones.closedAt))
    || !Array.isArray(messages) || !messages.every(isCaseMessage)
    || typeof canCompose !== 'boolean'
    || (closureGuidance !== undefined && typeof closureGuidance !== 'string')) {
    throw new EmployeeApiError(503);
  }
  return detail;
}

export async function sendEmployeeMessage(
  caseId: string, submission: MessageSubmission, signal: AbortSignal,
): Promise<CaseMessage> {
  if (!isCaseId(caseId)) throw new EmployeeApiError(404);
  const receipt = await request(`/cases/${caseId}/messages`, 200, signal, submission);
  if (!isCaseMessage(receipt) || receipt.senderSide !== 'reporter') throw new EmployeeApiError(503);
  return receipt;
}

export function companyEndpoint(operation: 'signin' | 'signout') {
  const path = document.querySelector<HTMLMetaElement>(`meta[name="company-${operation}"]`)?.content;
  if (!path || !path.startsWith('/') || path.startsWith('//') || /[\s\\]/.test(path)) return undefined;
  return path;
}

export async function endCompanySession(path: string) {
  const response = await fetch(path, {
    method: 'POST', credentials: 'same-origin', cache: 'no-store', redirect: 'error',
  });
  if (!response.ok) throw new EmployeeApiError(response.status);
}
