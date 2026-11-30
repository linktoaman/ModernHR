import { useState } from 'react';
import { Card, Facts, FormField, OutlinedButton } from '../shared/ui';
import { canWrite, formatDate } from './staffApi';
import type { StaffCase } from './staffApi';

export default function Resolution({ detail, busy, confirmClose }: {
  detail: StaffCase;
  busy: boolean;
  confirmClose: (resolution: string) => void;
}) {
  const [draft, setDraft] = useState('');
  const [error, setError] = useState<string>();
  const mayRead = detail.capabilities?.includes('readResolution') || detail.internalResolution != null;

  return (
    <Card className="employee-stack">
      <h2>Resolution</h2>
      {detail.closed && <p>This case is closed and read-only.</p>}
      {mayRead && detail.closed && <>
        <Facts items={[
          { id: 'resolved', label: 'Resolved at', value: formatDate(detail.timing?.resolvedAt) },
          { id: 'closed', label: 'Closed at', value: formatDate(detail.timing?.closedAt) },
        ]} />
        <h3>Recorded internal resolution</h3>
        <p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>
          {detail.internalResolution ?? 'No internal resolution recorded.'}
        </p>
      </>}
      {!mayRead && detail.closed && <p>The internal resolution is not available to you.</p>}
      {!detail.closed && <p>No closure has been recorded.</p>}
      {canWrite(detail, 'close') && (
        <form className="employee-stack" noValidate onSubmit={(event) => {
          event.preventDefault();
          const resolution = draft.trim();
          if (!resolution || draft.length > 16000 || draft.includes('\0')) {
            setError('Enter an internal resolution of up to 16,000 characters.');
            event.currentTarget.querySelector('textarea')?.focus();
            return;
          }
          setError(undefined);
          confirmClose(resolution);
        }}>
          <FormField label="Internal resolution" error={error}>{(field) => (
            <textarea {...field} rows={6} required maxLength={16000} value={draft} disabled={busy}
              onChange={(event) => { setDraft(event.target.value); setError(undefined); }} />
          )}</FormField>
          <div><OutlinedButton type="submit" disabled={busy}>Review closure</OutlinedButton></div>
        </form>
      )}
    </Card>
  );
}
