import { fireEvent, render, screen } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { Card, Dialog, Facts, FormField } from './ui';

test('preserves fact identity when entries with matching labels change order', () => {
  const first = { id: 'first', label: 'Date', value: '1 June' };
  const second = { id: 'second', label: 'Date', value: '2 June' };
  const { rerender } = render(<Facts items={[first, second]} />);
  const firstValue = screen.getByText('1 June');
  const secondValue = screen.getByText('2 June');

  rerender(<Facts items={[second, first]} />);

  expect(screen.getAllByText('Date')).toHaveLength(2);
  const [firstDefinition, secondDefinition] = screen.getAllByRole('definition');
  expect(firstDefinition).toBe(secondValue);
  expect(secondDefinition).toBe(firstValue);
});

/** 3cb8b2bb37814f13b94bd422f10d71c5 TASK-002 AC-003: Invalid fields are keyboard reachable with a linked error. */
test('links a tab-reachable field to its validation message', async () => {
  const user = userEvent.setup();
  render(
    <Card className="case-details" data-testid="case-details">
      <FormField label="Case reference" error="Enter the reference">
        {(controlProps) => <input {...controlProps} />}
      </FormField>
    </Card>,
  );

  await user.tab();
  const field = screen.getByRole('textbox', { name: 'Case reference' });
  expect(document.activeElement).toBe(field);
  expect(field.getAttribute('aria-invalid')).toBe('true');
  expect(field.getAttribute('aria-describedby')).toBe(screen.getByText(/Enter the reference/).id);
  expect(screen.getByTestId('case-details').className).toBe('border-card case-details');
});

function renderDialog() {
  const dismiss = jest.fn();
  const dialogContent = (open: boolean) => (
    <>
      <button type="button">Open case details</button>
      <Dialog title="Case details" open={open} onDismiss={dismiss}>
        <form method="dialog">
          <button type="submit">Done</button>
        </form>
      </Dialog>
    </>
  );
  const { rerender } = render(dialogContent(false));
  const opener = screen.getByRole('button', { name: 'Open case details' });
  const element = screen.getByRole('dialog', { hidden: true }) as HTMLDialogElement;
  const showModal = jest.fn(() => {
    element.open = true;
    screen.getByRole('button', { name: 'Close' }).focus();
  });
  const close = jest.fn(() => { element.open = false; });
  Object.assign(element, { showModal, close });

  opener.focus();
  rerender(dialogContent(true));

  return {
    element, opener, dismiss, close, setOpen: (open: boolean) => rerender(dialogContent(open)),
  };
}

test('synchronizes a native dialog close without closing a second time', () => {
  const { element, opener, dismiss, close, setOpen } = renderDialog();

  element.open = false;
  fireEvent(element, new Event('close'));
  expect(dismiss).toHaveBeenCalledTimes(1);

  setOpen(false);
  expect(close).not.toHaveBeenCalled();
  expect(document.activeElement).toBe(opener);
});

test('requests dismissal on Escape or Close without notifying again during cleanup', async () => {
  const user = userEvent.setup();
  const { element, opener, dismiss, close, setOpen } = renderDialog();
  expect(screen.getByRole('dialog', { name: 'Case details' })).toBe(element);
  expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Close' }));

  const cancel = new Event('cancel', { cancelable: true });
  fireEvent(element, cancel);
  expect(cancel.defaultPrevented).toBe(true);
  expect(dismiss).toHaveBeenCalledTimes(1);

  setOpen(false);
  expect(document.activeElement).toBe(opener);
  setOpen(true);
  fireEvent(element, new Event('close'));
  expect(element.open).toBe(true);
  expect(dismiss).toHaveBeenCalledTimes(1);

  await user.click(screen.getByRole('button', { name: 'Close' }));
  setOpen(false);
  fireEvent(element, new Event('close'));
  expect(close).toHaveBeenCalledTimes(2);
  expect(dismiss).toHaveBeenCalledTimes(2);
  expect(document.activeElement).toBe(opener);
});
