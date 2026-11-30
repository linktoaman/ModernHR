import { isCaseId } from '../employee/employeeApi';
import { isCaseMessage } from '../shared/messageApi';
import type { CaseMessage, MessageSubmission } from '../shared/messageApi';

const base = '/api/v1/staff';

export const sections = [
  { id: 'triage', label: 'Triage' },
  { id: 'investigation', label: 'Investigation' },
  { id: 'messages', label: 'Follow-up messages' },
  { id: 'resolution', label: 'Resolution' },
] as const;

export type Section = (typeof sections)[number]['id'];
export type QueueStatus = 'open' | 'closed';
export type QueueKind = 'hr' | 'independent';

export const staffRoutes = {
  queue: '#/staff/queue',
  closed: '#/staff/queue?status=closed',
  case: (caseId: string, section: Section = 'triage') => (
    `#/staff/cases/${encodeURIComponent(caseId)}/${section}`
  ),
};

type Timing = {
  acknowledgmentDueAt: string;
  acknowledgment: string;
  acknowledgedAt: string | null;
  complexity: string | null;
  resolutionDueAt: string | null;
  resolution: string;
  resolvedAt: string | null;
  closedAt: string | null;
};

export type QueueItem = {
  caseId: string;
  categoryId: string;
  queue: string;
  owner: string | null;
  priority: string | null;
  submittedAt: string;
  revision: number;
  timing: Timing | null;
};

type QueuePage = { total: number; items: QueueItem[]; queueKind: QueueKind; nextCursor: string | null };
type ActionReceipt = Pick<QueueItem, 'caseId' | 'queue' | 'revision'> | { transferred: true };
type Option = { id: string; label: string };
type Action =
  | { action: 'acknowledge' | 'reportConflict' }
  | { action: 'confirmTriage'; priority: string }
  | { action: 'changeTriage'; priority: string; queue: string }
  | { action: 'assign'; owner: string | null }
  | { action: 'classify'; complexity: string }
  | { action: 'addNote' | 'addTask'; text: string }
  | { action: 'setTaskCompletion'; taskId: string; completed: boolean }
  | { action: 'close'; internalResolution: string };

type Capability = Action['action'] | 'uploadEvidence' | 'readResolution' | 'sendMessage';
export type StaffAction = Action;
export type StaffActionRequest = Action & { expectedRevision: number; retryToken: string };

export type Note = { id: string; text: string; createdAt: string };
export type Task = Note & { completedAt: string | null };
export type Evidence = { evidenceId: string; mediaType: string; byteCount: number; availableAt: string };

export type StaffCase = QueueItem & {
  closed: boolean;
  conflict: boolean;
  mode: string;
  suggestedRoute: string | null;
  flags: string[];
  answers: Record<string, string>;
  namedReporter: string | null;
  internalResolution: string | null;
  investigation?: { notes: Note[]; tasks: Task[] };
  evidence?: Evidence[];
  capabilities?: Capability[];
  messages?: CaseMessage[];
  triageConfirmed?: boolean;
  options?: {
    queues?: Option[];
    priorities?: Option[];
    ownersByQueue?: Record<string, Option[]>;
    complexities?: Option[];
  };
};

export function canWrite(detail: StaffCase, capability: Exclude<Capability, 'readResolution'>) {
  return !detail.closed && detail.capabilities?.includes(capability) === true;
}

export function formatDate(value: string | null | undefined) {
  return value ? new Date(value).toLocaleString() : 'Not recorded';
}

export class StaffApiError extends Error {
  constructor(readonly status: number, readonly code?: string) {
    super('Staff request failed.');
  }
}

export function isDenied(error: unknown) {
  return error instanceof StaffApiError && [401, 403, 404].includes(error.status);
}

async function request(path: string, signal: AbortSignal, init?: RequestInit) {
  const response = await fetch(`${base}${path}`, {
    ...init, signal, credentials: 'same-origin', cache: 'no-store', redirect: 'error',
  });
  if (!response.ok) {
    const body = await response.json().catch(() => null);
    throw new StaffApiError(response.status, body?.code);
  }
  return response;
}

function readJson(response: Response) {
  if (!response.headers.get('content-type')?.includes('application/json')) {
    throw new StaffApiError(503);
  }
  return response.json();
}

function isQueueKind(value: unknown): value is QueueKind {
  return value === 'hr' || value === 'independent';
}

export async function loadStaffSession(signal: AbortSignal): Promise<QueueKind> {
  const session = await readJson(await request('/session', signal));
  if (!isQueueKind(session?.queueKind)) throw new StaffApiError(503);
  return session.queueKind;
}

export async function loadQueue(status: QueueStatus, signal: AbortSignal, cursor?: string): Promise<QueuePage> {
  const query = new URLSearchParams({ status });
  if (cursor) query.set('cursor', cursor);
  const page = await readJson(await request(`/queues?${query}`, signal));
  if (!Array.isArray(page?.items) || !Number.isSafeInteger(page.total) || page.total < 0
    || !isQueueKind(page.queueKind) || (page.nextCursor !== null
      && (typeof page.nextCursor !== 'string' || !page.nextCursor || page.nextCursor === cursor))) {
    throw new StaffApiError(503);
  }
  return page;
}

function casePath(caseId: string) {
  if (!isCaseId(caseId)) throw new StaffApiError(404);
  return `/cases/${caseId}`;
}

export async function loadCase(caseId: string, signal: AbortSignal): Promise<StaffCase> {
  const response = await request(casePath(caseId), signal);
  const detail: StaffCase = await readJson(response);
  if (detail?.caseId?.toLowerCase() !== caseId.toLowerCase() || typeof detail.closed !== 'boolean'
    || !Number.isSafeInteger(detail.revision) || !detail.answers || !Array.isArray(detail.flags)
    || (detail.messages !== undefined && (!Array.isArray(detail.messages)
      || !detail.messages.every(isCaseMessage)))) {
    throw new StaffApiError(503);
  }
  return detail;
}

export async function sendStaffMessage(
  caseId: string, expectedRevision: number, submission: MessageSubmission, signal: AbortSignal,
): Promise<CaseMessage> {
  const response = await request(`${casePath(caseId)}/actions`, signal, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ action: 'sendMessage', expectedRevision, ...submission }),
  });
  if (response.status !== 200) throw new StaffApiError(503);
  const receipt = await readJson(response);
  if (!isCaseMessage(receipt) || receipt.senderSide !== 'staff') throw new StaffApiError(503);
  return receipt;
}

export async function submitAction(caseId: string, action: StaffActionRequest, signal: AbortSignal): Promise<ActionReceipt | null> {
  const response = await request(`${casePath(caseId)}/actions`, signal, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(action),
  });
  if (response.status === 204) return null;
  const assignment = await readJson(response);
  if (assignment?.transferred === true) return { transferred: true };
  if (assignment?.caseId?.toLowerCase() !== caseId.toLowerCase()
    || typeof assignment.queue !== 'string' || !Number.isSafeInteger(assignment.revision)) {
    throw new StaffApiError(503);
  }
  return assignment;
}

export async function uploadEvidence(caseId: string, file: File, signal: AbortSignal) {
  const body = new FormData();
  body.append('file', file, 'evidence');
  const response = await request(`${casePath(caseId)}/evidence`, signal, {
    method: 'POST', headers: { 'X-HRConnect-Upload': '1' }, body,
  });
  const receipt: { evidenceId: string; status: string } = await readJson(response);
  if (typeof receipt?.evidenceId !== 'string' || !isCaseId(receipt.evidenceId)) {
    throw new StaffApiError(503);
  }
  return receipt;
}

export async function downloadEvidence(caseId: string, evidenceId: string, signal: AbortSignal) {
  if (!isCaseId(evidenceId)) throw new StaffApiError(404);
  const response = await request(`${casePath(caseId)}/evidence/${evidenceId}`, signal);
  if (response.headers.get('content-type') !== 'application/octet-stream') throw new StaffApiError(503);
  return response.blob();
}
