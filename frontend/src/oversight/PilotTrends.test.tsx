import { act, render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';

const views = [
  { periodId: 'fixture-a', sliceId: 'approved', label: 'Test period A' },
  { periodId: 'fixture-b', sliceId: 'approved', label: 'Test period B' },
  { periodId: 'fixture-c', sliceId: 'alternate', label: 'Test period C' },
];
const session = { roles: ['oversight'] as const, signOut: jest.fn(async () => {}) };
const fetchMock = jest.fn<ReturnType<typeof fetch>, Parameters<typeof fetch>>();
const originalFetch = globalThis.fetch;

function response(status: number, body?: unknown): Response {
  return { status, ok: status >= 200 && status < 300, json: async () => body } as Response;
}

function published(view: typeof views[number], count: number) {
  return {
    periodId: view.periodId,
    sliceId: view.sliceId,
    version: 'test.v1',
    categories: [
      { id: 'released', label: 'Published category', value: count, suppressed: false },
      { id: 'withheld', label: 'Withheld category', value: 98765, suppressed: true },
      { id: 'unavailable', label: 'Unavailable category', value: null, suppressed: false },
    ],
    acknowledgment: { id: 'acknowledgment', label: 'Staff acknowledgment', value: 73, suppressed: false },
    resolution: [{ id: 'tier', label: 'Test complexity tier', value: 81, suppressed: false }],
    denominator: 12345,
  };
}

beforeEach(() => {
  window.history.replaceState(null, '', '/oversight/trends?periodId=unapproved');
  const config = document.createElement('meta');
  config.name = 'oversight-approved-views';
  config.content = JSON.stringify(views);
  document.head.append(config);
  fetchMock.mockReset();
  globalThis.fetch = fetchMock;
});

afterEach(() => {
  document.querySelector('meta[name="oversight-approved-views"]')?.remove();
  window.history.replaceState(null, '', '/');
  globalThis.fetch = originalFetch;
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-003 AC-004: Switches approved views without exposing hidden data or losing focus. */
test('redraws released values and distinguishes suppression and unavailability', async () => {
  const user = userEvent.setup();
  fetchMock.mockResolvedValueOnce(response(200, published(views[0], 21)))
    .mockResolvedValueOnce(response(200, published(views[1], 47)))
    .mockResolvedValueOnce(response(404));
  render(<App session={session} />);

  await screen.findByText('21');
  expect(screen.getByText('73%')).toBeTruthy();
  expect(screen.getByText('81%')).toBeTruthy();
  expect(screen.getByText('Suppressed for privacy')).toBeTruthy();
  expect(screen.getByText('Unavailable')).toBeTruthy();
  expect(screen.queryByText(/98765|98,765|12345|12,345/)).toBeNull();
  expect(screen.getByText('Suppressed for privacy').closest('dd')?.querySelector('svg')).toBeNull();
  const selector = screen.getByRole('combobox', { name: 'Approved period and slice' });
  expect(within(selector).getAllByRole('option').map((option) => option.textContent))
    .toEqual(views.map((view) => view.label));
  selector.focus();
  await user.selectOptions(selector, 'fixture-b:approved');
  await screen.findByText('47');
  expect(document.activeElement).toBe(selector);
  expect(screen.queryByText('21')).toBeNull();
  expect(fetchMock).toHaveBeenNthCalledWith(2,
    '/api/v1/oversight/snapshots?periodId=fixture-b&sliceId=approved',
    expect.objectContaining({ credentials: 'same-origin', cache: 'no-store' }));

  await user.selectOptions(selector, 'fixture-c:alternate');
  await screen.findByText('Published trends are unavailable.');
  expect(screen.queryByText('47')).toBeNull();
  expect(screen.queryByText('0')).toBeNull();
  expect(fetchMock).toHaveBeenNthCalledWith(3,
    '/api/v1/oversight/snapshots?periodId=fixture-c&sliceId=alternate', expect.anything());
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-003 AC-004: A late response cannot overwrite the selected view. */
test('discards stale results and clears values while loading the selected view', async () => {
  const user = userEvent.setup();
  let finishOldRequest!: (result: Response) => void;
  fetchMock.mockReturnValueOnce(new Promise((resolve) => { finishOldRequest = resolve; }))
    .mockResolvedValueOnce(response(200, published(views[1], 47)));
  render(<App session={session} />);
  expect(screen.getByText('Loading published trends…')).toBeTruthy();

  await user.selectOptions(screen.getByRole('combobox'), 'fixture-b:approved');
  await screen.findByText('47');
  await act(async () => finishOldRequest(response(200, published(views[0], 21))));
  expect(fetchMock.mock.calls[0][1]?.signal?.aborted).toBe(true);
  expect(screen.queryByText('21')).toBeNull();
  expect(screen.getByText('47')).toBeTruthy();
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-003 AC-004: Empty and retried responses do not invent values. */
test('retries transport errors and treats a published empty response as empty', async () => {
  const user = userEvent.setup();
  fetchMock.mockRejectedValueOnce(new Error('Sensitive server message'))
    .mockResolvedValueOnce(response(200, {
      ...published(views[0], 21), categories: [], acknowledgment: null, resolution: [],
    }));
  render(<App session={session} />);

  await user.click(await screen.findByRole('button', { name: 'Retry' }));
  await screen.findByText('No measures were published for this selection.');
  expect(screen.queryByText(/Sensitive server message|^0%?$/)).toBeNull();
  expect(fetchMock.mock.calls[0][0]).toBe(fetchMock.mock.calls[1][0]);
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-003 AC-005: Restricted navigation has no case links or unapproved controls. */
test('shows only restricted navigation, one approved selector, and no fabricated metrics', async () => {
  fetchMock.mockResolvedValueOnce(response(200, published(views[1], 47)));
  render(<App session={{ ...session, roles: ['oversight', 'case-staff', 'employee'] }} />);

  expect(screen.getByRole('heading', { name: 'Pilot trends' })).toBeTruthy();
  const nav = within(screen.getByRole('navigation', { name: 'Workspace' }));
  expect(nav.getAllByRole('link').map((link) => link.textContent)).toEqual(['Overview', 'Reports']);
  expect(nav.getByRole('link', { name: 'Reports' }).getAttribute('aria-current')).toBe('page');
  const main = within(screen.getByRole('main'));
  expect(main.queryByRole('link')).toBeNull();
  expect(main.getAllByRole('combobox')).toHaveLength(1);
  await main.findByText('Published trends are unavailable.');
  expect(main.queryByText('47')).toBeNull();
  expect(main.queryByText('0%')).toBeNull();
});

/** 17017d4258fb4681a105e863e47e04a3 TASK-003 AC-005: Unverified access cannot open the selector or read a snapshot. */
test('requires server-confirmed oversight access for a direct visit without an injected session', async () => {
  fetchMock.mockResolvedValueOnce(response(403));
  render(<App />);

  await screen.findByText('This restricted workspace cannot be accessed.');
  expect(screen.queryByRole('combobox')).toBeNull();
  expect(screen.queryByRole('link', { name: 'Reports' })).toBeNull();
  expect(fetchMock).toHaveBeenCalledTimes(1);
  expect(fetchMock.mock.calls[0][0]).toBe('/api/v1/oversight/');
});
