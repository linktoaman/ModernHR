import { useEffect, useId, useRef } from 'react';
import type { ComponentProps, ReactNode } from 'react';

type ContentProps = { children: ReactNode };

export function Card({ children, ...props }: ComponentProps<'div'>) {
  return <div {...props} className={['border-card', props.className].filter(Boolean).join(' ')}>{children}</div>;
}

export function OutlinedButton({ type = 'button', children, ...props }: ComponentProps<'button'>) {
  return (
    <button {...props} className={['outlined-button', props.className].filter(Boolean).join(' ')} type={type}>
      {children}
    </button>
  );
}

export function StatusChip({ children }: ContentProps) {
  return <span className="status-chip">{children}</span>;
}

export default function Banner({ title, children }: ContentProps & { title: string }) {
  return (
    <div className="workspace-banner">
      <strong>{title}</strong>
      <div>{children}</div>
    </div>
  );
}

export function LiveStatus({ children }: ContentProps) {
  return <div className="live-status" role="status">{children}</div>;
}

type Fact = { id: string; label: string; value: ReactNode };

export function Facts({ items }: { items: readonly Fact[] }) {
  return (
    <dl className="workspace-facts">
      {items.map(({ id, label, value }) => (
        <div key={id}>
          <dt>{label}</dt>
          <dd>{value}</dd>
        </div>
      ))}
    </dl>
  );
}

type FormFieldProps = {
  label: string;
  hint?: string;
  error?: string;
  children: (controlProps: {
    id: string;
    'aria-describedby'?: string;
    'aria-invalid'?: true;
  }) => ReactNode;
};

export function FormField({ label, hint, error, children }: FormFieldProps) {
  const controlId = useId();
  const hintId = hint ? `${controlId}-hint` : undefined;
  const errorId = error ? `${controlId}-error` : undefined;

  return (
    <div className="form-field">
      <label htmlFor={controlId}>{label}</label>
      {hint && <div className="form-hint" id={hintId}>{hint}</div>}
      {children({
        id: controlId,
        'aria-describedby': [hintId, errorId].filter(Boolean).join(' ') || undefined,
        'aria-invalid': error ? true : undefined,
      })}
      {error && <div className="form-error" id={errorId}>Error: {error}</div>}
    </div>
  );
}

export function ScrollableTable({ label, children }: ContentProps & { label: string }) {
  return (
    <div className="table-scroll" role="region" aria-label={label} tabIndex={0}>
      {children}
    </div>
  );
}

type DialogProps = ContentProps & {
  title: string;
  open: boolean;
  onDismiss: () => void;
};

export function Dialog({ title, open, onDismiss, children }: DialogProps) {
  const titleId = useId();
  const dialog = useRef<HTMLDialogElement>(null);
  const pendingCleanupCloses = useRef(0);

  useEffect(() => {
    const dialogElement = dialog.current;
    if (!open || !dialogElement) {
      return undefined;
    }

    const opener = document.activeElement;
    dialogElement.showModal();

    return () => {
      if (dialogElement.open) {
        pendingCleanupCloses.current += 1;
        dialogElement.close();
      }
      if (opener instanceof HTMLElement && opener.isConnected) {
        opener.focus();
      }
    };
  }, [open]);

  return (
    <dialog
      className="workspace-dialog"
      aria-labelledby={titleId}
      ref={dialog}
      onCancel={(event) => {
        event.preventDefault();
        onDismiss();
      }}
      onClose={(event) => {
        if (event.target !== event.currentTarget) {
          return;
        }
        if (pendingCleanupCloses.current > 0) {
          pendingCleanupCloses.current -= 1;
        } else if (open && !event.currentTarget.open) {
          onDismiss();
        }
      }}
    >
      <div className="dialog-heading">
        <h2 id={titleId}>{title}</h2>
        <OutlinedButton onClick={onDismiss}>Close</OutlinedButton>
      </div>
      {children}
    </dialog>
  );
}
