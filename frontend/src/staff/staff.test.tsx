import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import { staffRoutes } from './staffApi';
import type { StaffCase } from './staffApi';

const caseId = '00000000-0000-4000-8000-000000000001';
const newerId = '00000000-0000-4000-8000-000000000002';
const olderId = '00000000-0000-4000-8000-000000000003';
const fetchRequest = jest.fn<Promise<Response>, [RequestInfo | URL, RequestInit?]>();
const session = { roles: ['case-staff'] as const, signOut: async () => {} };
const detail: StaffCase = {
  caseId, queue: 'intake', owner: null, priority: 'standard', revision: 2, closed: false,
  submittedAt: '2026-01-04T00:00:00Z', categoryId: 'Synthetic category', conflict: false,
  mode: 'named', suggestedRoute: null, answers: { concern: 'Synthetic concern' }, flags: [],
  namedReporter: 'Synthetic reporter', timing: null, internalResolution: null,
  investigation: { notes: [], tasks: [] }, evidence: [],
};
const emptyQueue = { total: 0, items: [], queueKind: 'hr', nextCursor: null };
const timing = {
  acknowledgmentDueAt: '2026-01-05T00:00:00Z', acknowledgedAt: null, acknowledgment: 'Pending',
  complexity: null, resolutionDueAt: null, resolution: 'MissingComplexity', resolvedAt: null, closedAt: null,
};

function response(status: number, body?: unknown): Response {
  return {
    status,
    ok: status >= 200 && status < 300,
    headers: new Headers({ 'Content-Type': 'application/json' }),
    json: async () => body,
  } as Response;
}

const originalFetch = globalThis.fetch;
const dialog = HTMLDialogElement.prototype;
const originalShowModal = Object.getOwnPropertyDescriptor(dialog, 'showModal');
const originalClose = Object.getOwnPropertyDescriptor(dialog, 'close');

beforeEach(() => {
  window.history.replaceState(null, '', '/');
  fetchRequest.mockReset();
  globalThis.fetch = fetchRequest;
  Object.defineProperties(dialog, {
    showModal: { configurable: true, value(this: HTMLDialogElement) { this.open = true; } },
    close: { configurable: true, value(this: HTMLDialogElement) { this.open = false; } },
  });
});

afterEach(() => {
  globalThis.fetch = originalFetch;
  if (originalShowModal) Object.defineProperty(dialog, 'showModal', originalShowModal);
  else Reflect.deleteProperty(dialog, 'showModal');
  if (originalClose) Object.defineProperty(dialog, 'close', originalClose);
  else Reflect.deleteProperty(dialog, 'close');
});

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-004: The staff thread uses the typed action and the staff projection. */
test('sends a staff follow-up only with a commit receipt and reads the closed thread', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', `/staff/cases/${caseId}/messages`);
  const incoming = {
    messageId: 'message-one', text: 'Synthetic reporter message', senderSide: 'reporter',
    senderLabel: 'Reporter (anonymous)', sentAt: '2026-01-04T01:00:00Z',
  };
  const outgoing = {
    messageId: 'message-two', text: 'Synthetic reply', senderSide: 'staff',
    senderLabel: 'Case staff', sentAt: '2026-01-04T02:00:00Z',
  };
  const open = { ...detail, mode: 'anonymous', namedReporter: null, capabilities: ['sendMessage'], messages: [incoming] };
  const sent = { ...open, messages: [incoming, outgoing], revision: 3 };
  fetchRequest.mockResolvedValueOnce(response(200, open))
    .mockResolvedValueOnce(response(200, { revision: 3 }))
    .mockResolvedValueOnce(response(200, outgoing))
    .mockResolvedValueOnce(response(200, sent))
    .mockResolvedValueOnce(response(200, { ...sent, closed: true, capabilities: [] }));
  render(<App session={session} />);

  expect(await screen.findByText('Reporter (anonymous)')).toBeTruthy();
  await user.type(screen.getByRole('textbox', { name: 'Message' }), outgoing.text);
  const send = screen.getByRole('button', { name: 'Send message' });
  await user.click(send);
  expect(await screen.findByText(/Sending could not be confirmed/)).toBeTruthy();
  expect(screen.queryByText('Message sent.')).toBeNull();
  await user.click(send);
  expect(await screen.findByText('Message sent.')).toBeTruthy();
  expect(fetchRequest.mock.calls[1][0]).toBe(`/api/v1/staff/cases/${caseId}/actions`);
  expect(fetchRequest.mock.calls[1][1]?.body).toBe(fetchRequest.mock.calls[2][1]?.body);
  expect(JSON.parse(String(fetchRequest.mock.calls[2][1]?.body))).toEqual({
    action: 'sendMessage', expectedRevision: 2, text: outgoing.text, retryToken: expect.any(String),
  });

  const refresh = screen.getByRole('button', { name: 'Refresh messages' });
  await waitFor(() => expect(refresh).toHaveProperty('disabled', false));
  await user.click(refresh);
  expect(await screen.findByText('This case is closed and read-only.')).toBeTruthy();
  expect(screen.getByText(outgoing.text)).toBeTruthy();
  expect(screen.queryByRole('textbox', { name: 'Message' })).toBeNull();
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Scoped results sort by urgency and age, and tabs refetch. */
test('orders authorized cases across pages and switches to the closed scope', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', '/staff/queue');
  fetchRequest.mockResolvedValueOnce(response(200, { ...emptyQueue, total: 3, nextCursor: 'page+2', items: [
    { ...detail, caseId: olderId, priority: 'urgent', submittedAt: '2026-01-02T00:00:00Z' },
    { ...detail, caseId: newerId, priority: 'urgent', submittedAt: '2026-01-03T00:00:00Z' },
  ] })).mockResolvedValueOnce(response(200, { ...emptyQueue, total: 3, items: [detail] }))
    .mockResolvedValueOnce(response(200, emptyQueue));
  render(<App session={session} />);

  const table = await screen.findByRole('table');
  expect(within(table).getAllByRole('link').map((link) => link.textContent)).toEqual([olderId, newerId]);
  expect(fetchRequest).toHaveBeenCalledTimes(1);
  expect(screen.getByText('3 open cases')).toBeTruthy();
  await user.click(screen.getByRole('button', { name: 'Next page' }));
  expect(await screen.findByRole('link', { name: caseId })).toBeTruthy();
  expect(fetchRequest.mock.calls[1][0]).toContain('cursor=page%2B2');
  await user.click(screen.getByRole('link', { name: 'Closed' }));
  expect(await screen.findByText('No closed cases in your authorized queue.')).toBeTruthy();
  expect(fetchRequest.mock.calls[2][0]).toContain('status=closed');
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Mutation renders the reloaded record and closed cases cannot be edited. */
test('shows the stored resolution and removes write controls after closure', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', `/staff/cases/${caseId}/resolution`);
  const open = { ...detail, capabilities: ['close', 'readResolution'] };
  fetchRequest.mockResolvedValueOnce(response(200, open))
    .mockResolvedValueOnce(response(200, { caseId, queue: 'intake', revision: 3 }))
    .mockResolvedValueOnce(response(200, {
      ...open, closed: true, revision: 3, internalResolution: 'Persisted resolution',
    }));
  render(<App session={session} />);

  await user.type(await screen.findByRole('textbox', { name: 'Internal resolution' }), 'Draft resolution');
  await user.click(screen.getByRole('button', { name: 'Review closure' }));
  const confirmation = await screen.findByRole('dialog', { name: 'Confirm case closure' });
  await user.click(within(confirmation).getByRole('button', { name: 'Close case' }));
  expect(await screen.findByText('Persisted resolution')).toBeTruthy();
  expect(screen.getByText('This case is closed and read-only.')).toBeTruthy();
  expect(screen.queryByRole('textbox', { name: 'Internal resolution' })).toBeNull();
  expect(JSON.parse(String(fetchRequest.mock.calls[1][1]?.body))).toEqual({
    action: 'close', internalResolution: 'Draft resolution', expectedRevision: 2,
    retryToken: expect.any(String),
  });
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-008: Cancel does not write; committed transfer clears the case and returns to the queue. */
test('cancels transfer without a request and returns to the queue on success', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', staffRoutes.case(caseId));
  fetchRequest.mockResolvedValueOnce(response(200, { ...detail, capabilities: ['reportConflict'] }))
    .mockRejectedValueOnce(new TypeError('Connection lost'))
    .mockResolvedValueOnce(response(200, { transferred: true }))
    .mockResolvedValueOnce(response(200, emptyQueue))
    .mockResolvedValueOnce(response(404));
  render(<App session={session} />);

  const transfer = await screen.findByRole('button', { name: 'Report conflict and transfer' });
  await user.click(transfer);
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Cancel' }));
  expect(fetchRequest).toHaveBeenCalledTimes(1);
  expect(screen.getByText('Synthetic concern')).toBeTruthy();
  await user.click(transfer);
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Transfer case' }));
  expect((await screen.findByRole('alert')).textContent).toContain('could not be confirmed');
  await user.click(transfer);
  await user.click(within(screen.getByRole('dialog')).getByRole('button', { name: 'Transfer case' }));
  expect(await screen.findByRole('heading', { name: 'HR case queue' })).toBeTruthy();
  expect(await screen.findByText('No open cases in your authorized queue.')).toBeTruthy();
  expect(fetchRequest.mock.calls[2][1]?.body).toBe(fetchRequest.mock.calls[1][1]?.body);
  expect(screen.queryByText('Synthetic reporter')).toBeNull();
  expect(window.location.hash).toBe(staffRoutes.queue);
  window.location.hash = staffRoutes.case(caseId);
  expect(await screen.findByText('Case unavailable')).toBeTruthy();
  expect(screen.queryByText('Synthetic concern')).toBeNull();
  expect(screen.queryByText('Synthetic reporter')).toBeNull();
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-008: A rejected upload displays not saved and never creates a row. */
test('clearly reports an unsuccessful evidence upload', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', `/staff/cases/${caseId}/investigation`);
  fetchRequest.mockResolvedValueOnce(response(200, { ...detail, capabilities: ['uploadEvidence'] }))
    .mockResolvedValueOnce(response(400, { code: 'evidence_rejected' }));
  render(<App session={session} />);

  const field = await screen.findByLabelText('Evidence file');
  await user.upload(field, new File(['synthetic'], 'synthetic.pdf', { type: 'application/pdf' }));
  await user.click(screen.getByRole('button', { name: 'Attach evidence' }));
  expect((await screen.findByRole('alert')).textContent).toMatch(/Evidence was not saved/);
  expect(screen.getByText('No evidence attached.')).toBeTruthy();
  expect(screen.queryByText('Evidence attached.')).toBeNull();
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Verified staff navigation and scoped queue responses determine the workspace. */
test('discovers staff navigation and retries a temporarily unavailable queue', async () => {
  const user = userEvent.setup();
  fetchRequest.mockResolvedValueOnce(response(200, { queueKind: 'independent' }))
    .mockResolvedValueOnce(response(503))
    .mockResolvedValueOnce(response(200, { ...emptyQueue, queueKind: 'independent' }));
  render(<App discoverStaff />);

  await user.click(await screen.findByRole('link', { name: 'Independent queue' }));
  expect((await screen.findByRole('alert')).textContent).toContain('open queue could not be loaded');
  await user.click(screen.getByRole('button', { name: 'Retry' }));
  expect(await screen.findByText('No open cases in your authorized queue.')).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Independent case queue' })).toBeTruthy();
  expect(fetchRequest.mock.calls[0][0]).toBe('/api/v1/staff/session');
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Approved triage options drive controls and only server revisions and timing are displayed after saves. */
test('renders approved triage options and persists confirmation, assignment, and deadlines', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', staffRoutes.case(caseId));
  const owner = { id: newerId, label: 'Approved owner' };
  let persisted: StaffCase = {
    ...detail, timing, triageConfirmed: false, flags: ['Urgency flagged'],
    capabilities: ['confirmTriage', 'changeTriage', 'assign', 'acknowledge', 'classify'],
    options: {
      queues: [{ id: 'intake', label: 'Intake' }, { id: 'review', label: 'Review' }],
      priorities: [{ id: 'urgent', label: 'Urgent' }, { id: 'standard', label: 'Standard' }],
      ownersByQueue: { intake: [owner], review: [{ id: olderId, label: 'Destination owner' }] },
      complexities: [{ id: 'approved', label: 'Approved complexity' }],
    },
  };
  fetchRequest.mockImplementation(async (_path, init) => {
    if (init?.method !== 'POST') return response(200, persisted);
    const action = JSON.parse(String(init.body));
    expect(action.expectedRevision).toBe(persisted.revision);
    persisted = { ...persisted, revision: persisted.revision + 1 };
    if (action.action === 'confirmTriage') persisted = { ...persisted, priority: action.priority, triageConfirmed: true };
    if (action.action === 'assign') persisted = { ...persisted, owner: action.owner };
    if (action.action === 'acknowledge') {
      persisted = { ...persisted, timing: { ...timing, acknowledgedAt: timing.acknowledgmentDueAt, acknowledgment: 'Met' } };
    }
    if (action.action === 'classify') {
      persisted = { ...persisted, timing: { ...persisted.timing!, complexity: action.complexity } };
    }
    return response(204);
  });
  render(<App session={session} />);

  await user.selectOptions(await screen.findByLabelText('Destination queue'), 'review');
  expect(within(screen.getByLabelText('Owner')).getByRole('option', { name: 'Destination owner' })).toBeTruthy();
  await user.selectOptions(screen.getByLabelText('Destination queue'), 'intake');
  await user.selectOptions(screen.getByLabelText('Priority'), 'urgent');
  await user.click(screen.getByRole('button', { name: 'Confirm triage' }));
  expect(await screen.findByText('Confirmed')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Confirm triage' })).toBeNull();
  await user.selectOptions(screen.getByLabelText('Owner'), newerId);
  await user.click(screen.getByRole('button', { name: 'Save owner' }));
  expect(await screen.findByText(newerId)).toBeTruthy();
  await user.click(screen.getByRole('button', { name: 'Acknowledge case' }));
  expect(await screen.findByText('Met')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Acknowledge case' })).toBeNull();
  await user.selectOptions(screen.getByLabelText('Complexity'), 'approved');
  await user.click(screen.getByRole('button', { name: 'Save complexity' }));
  expect(await screen.findByText('approved', { selector: 'dd' })).toBeTruthy();
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Investigation mutations render only committed notes and task completion. */
test('shows persisted notes and tasks and blocks duplicate or stale edits', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', staffRoutes.case(caseId, 'investigation'));
  const note = { id: newerId, text: 'Persisted note', createdAt: detail.submittedAt };
  const task = { ...note, id: olderId, text: 'Persisted task', completedAt: null };
  const open = { ...detail, capabilities: ['addNote', 'addTask', 'setTaskCompletion'] };
  let finishNote: (reply: Response) => void = () => {};
  fetchRequest.mockResolvedValueOnce(response(200, open))
    .mockImplementationOnce(() => new Promise((resolve) => { finishNote = resolve; }))
    .mockResolvedValueOnce(response(200, { ...open, revision: 3, investigation: { notes: [note], tasks: [] } }))
    .mockResolvedValueOnce(response(204))
    .mockResolvedValueOnce(response(200, { ...open, revision: 4, investigation: { notes: [note], tasks: [task] } }))
    .mockResolvedValueOnce(response(409))
    .mockResolvedValueOnce(response(200, {
      ...open, revision: 5, investigation: { notes: [note], tasks: [{ ...task, completedAt: detail.submittedAt }] },
    }));
  render(<App session={session} />);

  await user.type(await screen.findByRole('textbox', { name: 'Note' }), 'Draft note');
  const add = screen.getByRole('button', { name: 'Add note' });
  await user.click(add);
  await user.click(add);
  expect(fetchRequest).toHaveBeenCalledTimes(2);
  expect(screen.queryByText('Persisted note')).toBeNull();
  finishNote(response(204));
  expect(await screen.findByText('Persisted note')).toBeTruthy();
  await user.type(screen.getByRole('textbox', { name: 'Task' }), 'Draft task');
  await user.click(screen.getByRole('button', { name: 'Add task' }));
  expect(await screen.findByText('Persisted task')).toBeTruthy();
  await user.click(screen.getByRole('button', { name: 'Complete task' }));
  expect((await screen.findByRole('alert')).textContent).toContain('Reload the case');
  expect(screen.queryByText('Persisted task')).toBeNull();
  await user.click(screen.getByRole('button', { name: 'Retry' }));
  expect(await screen.findByText('Completed:')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Complete task' })).toBeNull();
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Evidence is listed only after the refreshed record contains it, and downloads recheck access. */
test('keeps pending evidence out of the list and clears revoked download access', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', staffRoutes.case(caseId, 'investigation'));
  const open = { ...detail, capabilities: ['uploadEvidence'] };
  const receipt = { evidenceId: newerId, status: 'pending' };
  const stored = { evidenceId: newerId, mediaType: 'application/pdf', byteCount: 9, availableAt: detail.submittedAt };
  fetchRequest.mockResolvedValueOnce(response(200, open))
    .mockResolvedValueOnce(response(200, receipt))
    .mockResolvedValueOnce(response(200, open))
    .mockResolvedValueOnce(response(200, { ...receipt, status: 'available' }))
    .mockResolvedValueOnce(response(200, { ...open, evidence: [stored] }))
    .mockResolvedValueOnce(response(404));
  render(<App session={session} />);

  const file = new File(['synthetic'], 'synthetic.pdf', { type: 'application/pdf' });
  await user.upload(await screen.findByLabelText('Evidence file'), file);
  await user.click(screen.getByRole('button', { name: 'Attach evidence' }));
  expect(await screen.findByText('Evidence is pending and is not yet available.')).toBeTruthy();
  expect(screen.getByText('No evidence attached.')).toBeTruthy();
  expect(screen.queryByRole('button', { name: /Download evidence/ })).toBeNull();
  await user.click(screen.getByRole('button', { name: 'Attach evidence' }));
  expect(await screen.findByText('Evidence attached.')).toBeTruthy();
  await user.click(screen.getByRole('button', { name: /Download evidence/ }));
  expect(await screen.findByText('Case unavailable')).toBeTruthy();
  expect(screen.queryByText('Synthetic reporter')).toBeNull();
  expect(fetchRequest.mock.calls[5][0]).toBe(`/api/v1/staff/cases/${caseId}/evidence/${newerId}`);
});

/** c49df8d6163b4fd1b8aee92f4f9656bc TASK-004 AC-007: Missing capabilities never grant edits and an unavailable queue never shows stale case rows. */
test('fails closed on missing case capabilities and denied queue pages', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', staffRoutes.case(caseId));
  fetchRequest.mockResolvedValueOnce(response(503))
    .mockResolvedValueOnce(response(200, { ...detail, options: { priorities: [{ id: 'standard', label: 'Standard' }] } }))
    .mockResolvedValueOnce(response(200, { ...emptyQueue, total: 2, items: [detail], nextCursor: 'next' }))
    .mockResolvedValueOnce(response(403));
  render(<App session={session} />);

  await user.click(await screen.findByRole('button', { name: 'Retry' }));
  expect(await screen.findByText('Case editing permissions are not available.')).toBeTruthy();
  expect(screen.queryByRole('combobox', { name: 'Priority' })).toBeNull();
  expect(screen.queryByRole('button', { name: 'Confirm triage' })).toBeNull();
  await user.click(screen.getByRole('link', { name: 'Back to case queue' }));
  expect(await screen.findByRole('link', { name: caseId })).toBeTruthy();
  await user.click(screen.getByRole('button', { name: 'Next page' }));
  expect(await screen.findByText('Staff access is required.')).toBeTruthy();
  expect(screen.queryByRole('link', { name: caseId })).toBeNull();
});
