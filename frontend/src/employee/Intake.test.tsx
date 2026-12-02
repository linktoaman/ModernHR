import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from '../App';
import { employeeRoutes } from './employeeApi';
import type { IntakePolicy } from './employeeApi';

const policy: IntakePolicy = {
  policyVersion: 'test-version',
  modes: [
    { id: 'named', disclosure: 'Test named disclosure.', named: true },
    { id: 'anonymous', disclosure: 'Test anonymous disclosure.', named: false },
  ],
  categories: [{
    id: 'example',
    label: 'Example category',
    questions: [
      { id: 'narrative', prompt: 'What happened?', required: true, maximumLength: 250 },
      { id: 'urgent', prompt: 'Immediate concern', required: false, maximumLength: 3, choices: ['yes', 'no'] },
      { id: 'details', prompt: 'Follow-up details', required: false, maximumLength: 250,
        when: { questionId: 'urgent', equalsAnswer: 'yes' } },
    ],
  }],
  notices: ['Test privacy notice.'],
  urgentChannels: ['Test approved channel.'],
  guidanceRules: [{ categoryId: 'example', kind: 'urgent', when: { questionId: 'urgent', equalsAnswer: 'yes' } }],
};

const committed = {
  caseId: '7dc886dd-cd92-401d-b337-4ae96593b380',
  mode: 'anonymous',
  submittedAt: '2026-01-01T09:00:00Z',
  status: 'Submitted',
};

function response(status: number, data: unknown) {
  return { status, json: async () => data } as Response;
}

const originalFetch = Object.getOwnPropertyDescriptor(globalThis, 'fetch');
const fetchRequest = jest.fn<Promise<Response>, [string, RequestInit]>();

beforeEach(() => {
  window.history.replaceState(null, '', `/${employeeRoutes.intake}`);
  Object.defineProperty(globalThis, 'fetch', { configurable: true, value: fetchRequest });
  fetchRequest.mockReset();
  fetchRequest.mockResolvedValueOnce(response(200, policy));
});

afterEach(() => {
  if (originalFetch) Object.defineProperty(globalThis, 'fetch', originalFetch);
  else Reflect.deleteProperty(globalThis, 'fetch');
});

async function openForm(user: ReturnType<typeof userEvent.setup>) {
  render(<App session={{ roles: ['employee'], signOut: async () => {} }} />);
  await user.click(await screen.findByRole('radio', { name: /Anonymous to case staff/ }));
  await user.tab();
  const category = screen.getByRole('combobox', { name: /Category/ });
  expect(document.activeElement).toBe(category);
  await user.selectOptions(category, 'example');
}

/** b787f3d5b5b6414a862a7ce9e83f9693 TASK-003 AC-005: A keyboard submission focuses the missing answer and hidden answers are discarded. */
test('focuses a required question and removes obsolete answers from the draft and payload', async () => {
  const user = userEvent.setup();
  fetchRequest.mockResolvedValueOnce(response(201, committed));
  await openForm(user);
  const submit = screen.getByRole('button', { name: 'Submit grievance' });
  await user.tab();
  await user.tab();
  await user.tab();
  expect(document.activeElement).toBe(submit);
  await user.keyboard('{Enter}');

  const narrative = screen.getByRole('textbox', { name: 'What happened? (required)' });
  expect(document.activeElement).toBe(narrative);
  expect(narrative.getAttribute('aria-invalid')).toBe('true');
  expect(screen.getByText('Error: This field is required.')).toBeTruthy();
  expect(fetchRequest).toHaveBeenCalledTimes(1);
  await user.keyboard('Synthetic account of what happened');

  await user.tab();
  const choice = screen.getByRole('combobox', { name: 'Immediate concern' });
  expect(document.activeElement).toBe(choice);
  await user.selectOptions(choice, 'yes');
  await user.tab();
  await user.keyboard('Synthetic follow-up');
  expect(screen.getByRole('textbox', { name: 'Follow-up details' })).toHaveProperty('value', 'Synthetic follow-up');
  await user.selectOptions(choice, 'no');
  expect(screen.queryByRole('textbox', { name: 'Follow-up details' })).toBeNull();
  await user.selectOptions(choice, 'yes');
  expect(screen.getByRole('textbox', { name: 'Follow-up details' })).toHaveProperty('value', '');
  await user.selectOptions(choice, 'no');
  await user.click(submit);

  const [path, { body }] = fetchRequest.mock.calls[1];
  expect(path).toBe('/api/v1/employee/cases');
  expect(JSON.parse(String(body)).answers).toEqual({
    narrative: 'Synthetic account of what happened', urgent: 'no',
  });
  await screen.findByRole('heading', { name: 'Grievance received' });
});

/** b787f3d5b5b6414a862a7ce9e83f9693 TASK-003 AC-006: Guidance precedes submit and only a commit shows the receipt.
 * ab71633e3b9745a5a5742419a59990ca TASK-002 AC-003: The new-case receipt opens a freshly loaded owner detail. */
test('shows matching urgent guidance before posting and waits for a committed receipt', async () => {
  const user = userEvent.setup();
  let finishSubmission: (result: Response) => void = () => {};
  fetchRequest.mockImplementationOnce(() => new Promise((resolve) => { finishSubmission = resolve; }));
  fetchRequest.mockResolvedValueOnce(response(201, committed));
  await openForm(user);
  expect(screen.queryByText('Test approved channel.')).toBeNull();
  await user.type(screen.getByRole('textbox', { name: /What happened/ }), 'Synthetic urgent concern');
  await user.selectOptions(screen.getByRole('combobox', { name: 'Immediate concern' }), 'yes');
  expect(screen.getByText('Test approved channel.')).toBeTruthy();
  expect(screen.getByText(/Submitting a grievance is not an emergency response/)).toBeTruthy();
  expect(fetchRequest).toHaveBeenCalledTimes(1);

  const submit = screen.getByRole('button', { name: 'Submit grievance' });
  await user.dblClick(submit);
  expect(fetchRequest).toHaveBeenCalledTimes(2);
  expect(screen.queryByRole('heading', { name: 'Grievance received' })).toBeNull();
  finishSubmission(response(503, { code: 'submission_pending' }));

  const retry = await screen.findByRole('button', { name: 'Retry submission' });
  expect(screen.queryByRole('heading', { name: 'Grievance received' })).toBeNull();
  expect(screen.getByRole('textbox', { name: /What happened/ })).toHaveProperty('value', 'Synthetic urgent concern');
  await user.click(retry);
  expect(fetchRequest.mock.calls[2][1].body).toBe(fetchRequest.mock.calls[1][1].body);
  await screen.findByRole('heading', { name: 'Grievance received' });
  expect(screen.getByText(committed.caseId)).toBeTruthy();
  expect(screen.getByText(/not an acknowledgment from case staff/)).toBeTruthy();
  fetchRequest.mockResolvedValueOnce(response(200, {
    ...committed, categoryId: 'example', canCompose: true, messages: [],
    milestones: { submittedAt: committed.submittedAt, acknowledgedAt: null, closedAt: null },
  })).mockResolvedValueOnce(response(200, [{ ...committed, categoryId: 'example' }]));
  const openCase = screen.getByRole('link', { name: 'Open case' });
  expect(openCase.getAttribute('href')).toBe(employeeRoutes.case(committed.caseId));
  await user.click(openCase);
  expect(await screen.findByRole('heading', { name: 'Example category' })).toBeTruthy();
  expect(screen.getByRole('heading', { name: 'Case information' })).toBeTruthy();
  expect(fetchRequest.mock.calls[3][0]).toBe(`/api/v1/employee/cases/${committed.caseId}`);
  await user.click(screen.getByRole('link', { name: 'Back to my grievances' }));
  await waitFor(() => expect(screen.getByRole('heading', { name: 'My grievances' })).toBeTruthy());
  expect(await screen.findByRole('link', { name: new RegExp(committed.caseId) })).toBeTruthy();
});
