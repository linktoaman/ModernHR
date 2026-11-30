import { useState } from 'react';
import { Card, FormField, OutlinedButton } from '../shared/ui';
import { canWrite, formatDate } from './staffApi';
import type { StaffAction, StaffCase } from './staffApi';

function EntryForm({ label, limit, busy, save }: {
  label: string;
  limit: number;
  busy: boolean;
  save: (text: string) => Promise<boolean>;
}) {
  const [text, setText] = useState('');

  return (
    <form className="employee-stack" onSubmit={async (event) => {
      event.preventDefault();
      if (text.trim() && await save(text.trim())) setText('');
    }}>
      <FormField label={label}>{(field) => (
        <textarea {...field} rows={3} value={text} maxLength={limit} required disabled={busy}
          onChange={(event) => setText(event.target.value)} />
      )}</FormField>
      <div><OutlinedButton type="submit" disabled={busy || !text.trim()}>Add {label.toLowerCase()}</OutlinedButton></div>
    </form>
  );
}

export default function Investigation({ detail, busy, act, upload, download }: {
  detail: StaffCase;
  busy: boolean;
  act: (command: StaffAction) => Promise<boolean>;
  upload: (file: File) => Promise<boolean>;
  download: (evidenceId: string) => Promise<void>;
}) {
  const [file, setFile] = useState<File>();
  const { investigation, evidence } = detail;

  return (
    <div className="employee-stack">
      <Card className="employee-stack">
        <h2>Investigation notes</h2>
        {!investigation && <p>Notes are not available to you.</p>}
        {investigation?.notes.length === 0 && <p>No notes recorded.</p>}
        {!!investigation?.notes.length && <ul>{investigation.notes.map((note) => (
          <li key={note.id}>
            <p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{note.text}</p>
            <time dateTime={note.createdAt}>{formatDate(note.createdAt)}</time>
          </li>
        ))}</ul>}
        {canWrite(detail, 'addNote') && <EntryForm label="Note" limit={16000} busy={busy}
          save={(text) => act({ action: 'addNote', text })} />}
      </Card>
      <Card className="employee-stack">
        <h2>Investigation tasks</h2>
        {!investigation && <p>Tasks are not available to you.</p>}
        {investigation?.tasks.length === 0 && <p>No tasks recorded.</p>}
        {!!investigation?.tasks.length && <ul>{investigation.tasks.map((task) => (
          <li key={task.id}>
            <p style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{task.text}</p>
            <p>Created: <time dateTime={task.createdAt}>{formatDate(task.createdAt)}</time></p>
            {task.completedAt ? (
              <p>Completed: <time dateTime={task.completedAt}>{formatDate(task.completedAt)}</time></p>
            ) : <p>Incomplete</p>}
            {!task.completedAt && canWrite(detail, 'setTaskCompletion') && (
              <OutlinedButton disabled={busy} onClick={() => void act({
                action: 'setTaskCompletion', taskId: task.id, completed: true,
              })}>Complete task</OutlinedButton>
            )}
          </li>
        ))}</ul>}
        {canWrite(detail, 'addTask') && <EntryForm label="Task" limit={1024} busy={busy}
          save={(text) => act({ action: 'addTask', text })} />}
      </Card>
      <Card className="employee-stack">
        <h2>Evidence</h2>
        {!evidence && <p>Evidence is not available to you.</p>}
        {evidence?.length === 0 && <p>No evidence attached.</p>}
        {!!evidence?.length && <ul>{evidence.map((entry) => (
          <li key={entry.evidenceId}>
            <p>{entry.mediaType} · {entry.byteCount.toLocaleString()} bytes · {formatDate(entry.availableAt)}</p>
            <OutlinedButton disabled={busy} onClick={() => void download(entry.evidenceId)}>
              Download evidence {entry.evidenceId}
            </OutlinedButton>
          </li>
        ))}</ul>}
        {canWrite(detail, 'uploadEvidence') && (
          <form className="employee-stack" noValidate onSubmit={async (event) => {
            event.preventDefault();
            const form = event.currentTarget;
            if (file && await upload(file)) {
              form.reset();
              setFile(undefined);
            }
          }}>
            <FormField label="Evidence file">{(field) => (
              <input {...field} type="file" aria-required="true" disabled={busy}
                onChange={(event) => setFile(event.target.files?.[0])} />
            )}</FormField>
            <div><OutlinedButton type="submit" disabled={busy || !file}>Attach evidence</OutlinedButton></div>
          </form>
        )}
      </Card>
    </div>
  );
}
