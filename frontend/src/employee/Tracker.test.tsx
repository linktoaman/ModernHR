import { render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import { employeeRoutes } from './employeeApi';
import type { IntakePolicy, TrackerDetail } from './employeeApi';

const caseId = '00000000-0000-4000-8000-000000000001';
const otherId = '00000000-0000-4000-8000-000000000002';
const casesPath = '/api/v1/employee/cases';
const submittedAt = '2026-01-03T00:00:00Z';
const summary = { caseId, categoryId: 'example', status: 'Submitted', mode: 'anonymous', submittedAt };
const detail: TrackerDetail = {
  ...summary, messages: [], canCompose: true,
  milestones: { submittedAt, acknowledgedAt: null, closedAt: null },
};
const reporterMessage = {
  messageId: 'message-one', senderSide: 'reporter', senderLabel: 'You',
  text: '<b>Synthetic follow-up</b>', sentAt: '2026-01-04T00:00:00Z',
};
const staffMessage = {
  messageId: 'message-two', senderSide: 'staff', senderLabel: 'Case staff',
  text: 'Synthetic staff reply', sentAt: '2026-01-05T00:00:00Z',
};
const policy: IntakePolicy = {
  policyVersion: 'test', notices: [], urgentChannels: ['Test urgent channel'],
  modes: [{ id: 'anonymous', disclosure: 'Test disclosure.', named: false }],
  categories: [{ id: 'example', label: 'Example category', questions: [] }],
};
const fetchRequest = jest.fn<Promise<Response>, [RequestInfo | URL, RequestInit?]>();
const session = { roles: ['employee'] as const, signOut: async () => {} };
const originalFetch = globalThis.fetch;

function response(status: number, body?: unknown) {
  return { status, json: async () => body } as Response;
}

beforeEach(() => {
  window.history.replaceState(null, '', '/employee/cases');
  globalThis.fetch = fetchRequest;
  fetchRequest.mockReset();
  fetchRequest.mockResolvedValueOnce(response(200, policy));
});

afterEach(() => { globalThis.fetch = originalFetch; });

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-003: The newest-first list opens and refreshes owner detail. */
test('opens an owned case from the tracker by keyboard', async () => {
  const user = userEvent.setup();
  fetchRequest.mockResolvedValueOnce(response(200, [
    { ...summary, caseId: otherId, submittedAt: '2026-01-01T00:00:00Z' }, summary,
  ])).mockResolvedValueOnce(response(200, detail));
  render(<App session={session} />);
  const table = await screen.findByRole('table', { name: 'My grievances' });
  const [newest, older] = within(table).getAllByRole('link');
  expect(newest.getAttribute('href')).toBe(employeeRoutes.case(caseId));
  expect(older.getAttribute('href')).toBe(employeeRoutes.case(otherId));
  expect(screen.getByText('2 grievances')).toBeTruthy();
  expect(screen.getByRole('link', { name: 'Start a grievance' }).getAttribute('href')).toBe(employeeRoutes.intake);
  newest.focus();
  await user.keyboard('{Enter}');
  expect(await screen.findByRole('heading', { name: 'Example category' })).toBeTruthy();
  expect(document.activeElement).toBe(screen.getByRole('main'));
  expect(fetchRequest.mock.calls[2][0]).toBe(`${casesPath}/${caseId}`);
});

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-003: A tracker failure is not presented as an empty list. */
test('distinguishes loading, list failure and the genuine empty state', async () => {
  const user = userEvent.setup();
  let finishList: (result: Response) => void = () => {};
  fetchRequest.mockImplementationOnce(() => new Promise((resolve) => { finishList = resolve; }))
    .mockResolvedValueOnce(response(200, []));
  render(<App session={session} />);
  expect(await screen.findByText('Loading grievances…')).toBeTruthy();
  finishList(response(503));
  expect(await screen.findByText('Grievances could not be loaded')).toBeTruthy();
  expect(screen.queryByText('0 grievances')).toBeNull();
  await user.click(screen.getByRole('button', { name: 'Retry' }));
  expect(await screen.findByText('0 grievances')).toBeTruthy();
});

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-003: Direct denied and unknown entries show the same unavailable page. */
test.each([403, 404])('does not expose case information for a %s direct entry', async (status) => {
  window.history.replaceState(null, '', `/employee/cases/${caseId}`);
  fetchRequest.mockResolvedValueOnce(response(status, { code: 'case_unavailable' }));
  render(<App session={session} />);
  expect(await screen.findByRole('heading', { name: 'Case unavailable' })).toBeTruthy();
  expect(screen.getByRole('alert').textContent).toBe('This case cannot be accessed.');
  expect(screen.queryByText(caseId)).toBeNull();
  expect(screen.queryByRole('textbox')).toBeNull();
});

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-004: Commit confirmation, idempotent retry and closure work on direct entry. */
test('keeps the employee draft on ambiguity and removes the composer on closure', async () => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', `/employee/cases/${caseId}`);
  let finishSend: (result: Response) => void = () => {};
  const open = { ...detail, messages: [staffMessage, reporterMessage] };
  const closed = {
    ...open, canCompose: false, status: 'Closed', closureGuidance: 'Synthetic approved HR contact guidance.',
    milestones: { ...detail.milestones, closedAt: '2026-01-06T00:00:00Z' },
    internalResolution: 'Restricted test findings',
  };
  fetchRequest.mockResolvedValueOnce(response(200, detail))
    .mockImplementationOnce(() => new Promise((resolve) => { finishSend = resolve; }))
    .mockResolvedValueOnce(response(200, reporterMessage))
    .mockResolvedValueOnce(response(200, open))
    .mockResolvedValueOnce(response(409, { code: 'case_closed' }))
    .mockResolvedValueOnce(response(200, closed));
  render(<App session={session} />);
  const draft = await screen.findByRole('textbox', { name: 'Message' });
  const send = screen.getByRole('button', { name: 'Send message' });
  expect(screen.getByText('No messages yet.')).toBeTruthy();
  expect(screen.getByText(/could identify you/)).toBeTruthy();
  await user.type(draft, '   ');
  await user.click(send);
  expect(screen.getByRole('alert').textContent).toMatch(/Enter a message/);
  expect(document.activeElement).toBe(draft);
  expect(fetchRequest).toHaveBeenCalledTimes(2);

  await user.clear(draft);
  await user.type(draft, reporterMessage.text);
  await user.click(send);
  expect(screen.queryByText('Message sent.')).toBeNull();
  finishSend(response(503));
  await screen.findByText(/Sending could not be confirmed/);
  expect(draft).toHaveProperty('value', reporterMessage.text);
  await user.click(send);
  expect(await screen.findByText('Message sent.')).toBeTruthy();
  expect(await screen.findByText(staffMessage.text)).toBeTruthy();
  expect(screen.getByText(reporterMessage.text).querySelector('b')).toBeNull();
  expect(fetchRequest.mock.calls[2][0]).toBe(`${casesPath}/${caseId}/messages`);
  expect(fetchRequest.mock.calls[2][1]?.body).toBe(fetchRequest.mock.calls[3][1]?.body);
  expect(JSON.parse(String(fetchRequest.mock.calls[2][1]?.body))).toEqual({
    text: reporterMessage.text, retryToken: expect.any(String),
  });

  await waitFor(() => expect(send).toHaveProperty('disabled', false));
  await user.type(draft, 'Late synthetic follow-up');
  await user.click(send);
  expect(await screen.findByText('This case is closed')).toBeTruthy();
  expect(screen.getByText(closed.closureGuidance)).toBeTruthy();
  expect(screen.getByText(/may reveal your identity/)).toBeTruthy();
  expect(screen.getByText('Closed')).toBeTruthy();
  expect(screen.queryByRole('textbox')).toBeNull();
  expect(screen.queryByText('Message sent.')).toBeNull();
  expect(screen.queryByText(closed.internalResolution)).toBeNull();
  expect(screen.queryByRole('button', { name: /reopen/i })).toBeNull();
});

/** ab71633e3b9745a5a5742419a59990ca TASK-002 AC-004: Loss of access removes the restricted thread and draft. */
test.each(['access denied', 'sign-out'])('clears the displayed thread and draft on %s', async (reason) => {
  const user = userEvent.setup();
  window.history.replaceState(null, '', `/employee/cases/${caseId}`);
  fetchRequest.mockResolvedValueOnce(response(200, { ...detail, messages: [staffMessage] }))
    .mockResolvedValueOnce(response(404, { code: 'case_unavailable' }));
  render(<App session={session} />);
  await user.type(await screen.findByRole('textbox', { name: 'Message' }), 'Private synthetic draft');
  expect(screen.getByText(staffMessage.text)).toBeTruthy();
  if (reason === 'access denied') {
    await user.click(screen.getByRole('button', { name: 'Refresh messages' }));
    await screen.findByRole('heading', { name: 'Case unavailable' });
  } else {
    await user.click(screen.getByRole('button', { name: 'Sign out' }));
  }
  expect(screen.queryByText(staffMessage.text)).toBeNull();
  expect(screen.queryByRole('textbox', { name: 'Message' })).toBeNull();
});
