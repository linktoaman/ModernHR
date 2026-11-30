import { act, render, screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import App from './App';
import { listGrievances, loadPolicy } from './employee/employeeApi';
import { FormField, ScrollableTable } from './shared/ui';
import WorkspaceShell from './shared/WorkspaceShell';

jest.mock('./employee/employeeApi', () => ({
  ...jest.requireActual('./employee/employeeApi'),
  loadPolicy: jest.fn(),
  listGrievances: jest.fn(),
}));

beforeEach(() => {
  window.history.replaceState(null, '', '/');
  jest.mocked(listGrievances).mockResolvedValue([]);
  jest.mocked(loadPolicy).mockResolvedValue({
    policyVersion: 'test',
    modes: [],
    categories: [],
    notices: [],
    urgentChannels: ['Test urgent channel'],
  });
});

/** 3cb8b2bb37814f13b94bd422f10d71c5 TASK-002 AC-003: Skip, fields and table region are keyboard reachable. */
test('lets keyboard users skip the header and reach form and table controls', async () => {
  const user = userEvent.setup();
  render(
    <WorkspaceShell navigation={[{ href: '#/workspace', label: 'Overview' }]} pageKey="">
      <h1>Workspace</h1>
      <form>
        <FormField label="Case reference" hint="Enter the reference on your receipt">
          {(controlProps) => <input {...controlProps} />}
        </FormField>
      </form>
      <ScrollableTable label="Case history">
        <table><tbody><tr><td>Case history entry</td></tr></tbody></table>
      </ScrollableTable>
    </WorkspaceShell>,
  );

  await user.tab();
  expect(document.activeElement).toBe(screen.getByRole('link', { name: 'Skip to main content' }));
  await user.keyboard('{Enter}');
  expect(document.activeElement).toBe(screen.getByRole('main'));
  await user.tab();
  const field = screen.getByRole('textbox', { name: 'Case reference' });
  expect(document.activeElement).toBe(field);
  expect(document.getElementById(field.getAttribute('aria-describedby') ?? '')?.textContent)
    .toBe('Enter the reference on your receipt');
  await user.keyboard('REF-1');
  expect(field).toHaveProperty('value', 'REF-1');
  await user.tab();
  expect(document.activeElement).toBe(screen.getByRole('region', { name: 'Case history' }));
});

/** 3cb8b2bb37814f13b94bd422f10d71c5 TASK-002 AC-003: Sign-out and workspace navigation work via Tab and Enter. */
test('keeps sign-out in the tab order and moves focus on workspace navigation', async () => {
  const user = userEvent.setup();
  const signOut = jest.fn(async () => {});
  render(<App session={{ roles: ['employee'], signOut }} />);

  await user.tab();
  await user.tab();
  await user.tab();
  expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Sign out' }));

  await user.tab();
  await user.tab();
  await user.tab();
  expect(document.activeElement).toBe(screen.getByRole('link', { name: 'Submit a grievance' }));
  await user.keyboard('{Enter}');
  await waitFor(() => expect(screen.getByRole('link', { name: 'Submit a grievance' })
    .getAttribute('aria-current')).toBe('page'));
  expect(document.activeElement).toBe(screen.getByRole('main'));
});

/** 3cb8b2bb37814f13b94bd422f10d71c5 TASK-002 AC-004: URL input cannot add roles or expose role controls. */
test('derives role areas only from the authenticated session', async () => {
  window.history.replaceState(null, '', '/?role=oversight#/reports');
  const user = userEvent.setup();
  const signOut = jest.fn(async () => {});
  const { rerender } = render(<App session={{ roles: ['employee'], signOut }} />);
  const navigation = within(screen.getByRole('navigation', { name: 'Workspace' }));

  expect(screen.getByRole('heading', { name: 'Workspace unavailable' })).toBeTruthy();
  expect(navigation.getByRole('link', { name: 'My grievances' })).toBeTruthy();
  expect(navigation.queryByRole('link', { name: 'Reports' })).toBeNull();
  expect(screen.queryByRole('combobox')).toBeNull();
  expect(screen.queryByText(/preview as personas/i)).toBeNull();
  await user.click(navigation.getByRole('link', { name: 'My grievances' }));
  await screen.findByRole('heading', { name: 'My grievances' });
  expect(navigation.queryByRole('link', { name: 'Reports' })).toBeNull();
  expect(signOut).not.toHaveBeenCalled();

  rerender(<App session={{ roles: ['oversight'], signOut }} />);
  expect(navigation.getByRole('link', { name: 'Reports' })).toBeTruthy();
  expect(navigation.queryByRole('link', { name: 'My grievances' })).toBeNull();
});

test('keeps the pilot unavailable without a session and lets visitors toggle the theme', async () => {
  window.history.replaceState(null, '', '/#/workspace');
  const user = userEvent.setup();
  render(<App />);

  expect(screen.getByText('The pilot is not enabled.')).toBeTruthy();
  expect(screen.queryByRole('button', { name: 'Sign out' })).toBeNull();
  const theme = screen.getByRole('button', { name: 'Dark theme' });
  await user.click(theme);
  expect(theme.getAttribute('aria-pressed')).toBe('true');
  expect(theme.closest('[data-theme]')?.getAttribute('data-theme')).toBe('dark');
  await user.click(theme);
  expect(theme.getAttribute('aria-pressed')).toBe('false');

  await user.click(screen.getByRole('link', { name: 'Overview' }));
  expect(document.activeElement).toBe(screen.getByRole('main'));
});

test('announces sign-out failure and allows retry without overlapping requests', async () => {
  const user = userEvent.setup();
  const signOut = jest.fn<Promise<void>, []>();
  let rejectAttempt: (error: Error) => void = () => {};
  signOut.mockImplementationOnce(() => new Promise<void>((resolve, reject) => {
    rejectAttempt = reject;
  }));
  signOut.mockResolvedValueOnce(undefined);
  render(<App session={{ roles: ['employee'], signOut }} />);
  const button = screen.getByRole('button', { name: 'Sign out' });
  const status = screen.getByRole('status');

  button.focus();
  await user.keyboard('{Enter}');
  expect(status.textContent).toBe('Signing out…');
  expect(button.getAttribute('aria-disabled')).toBe('true');
  await user.click(button);
  expect(signOut).toHaveBeenCalledTimes(1);

  await act(async () => rejectAttempt(new Error('Sign-out unavailable')));
  expect(status.textContent).toBe('Could not sign out. Try again.');
  await user.click(button);
  expect(signOut).toHaveBeenCalledTimes(2);
  await screen.findByRole('heading', { name: 'Company sign-in required' });
  expect(screen.queryByRole('button', { name: 'Sign out' })).toBeNull();
});
