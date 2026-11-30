import { useEffect, useRef, useState } from 'react';
import type { FormEvent } from 'react';
import type { CaseMessage, MessageSubmission } from './messageApi';
import { Card, FormField, LiveStatus, OutlinedButton } from './ui';

type ThreadProps = {
  messages?: readonly CaseMessage[];
  canCompose: boolean;
  anonymousReporter?: boolean;
  send: (submission: MessageSubmission, signal: AbortSignal) => Promise<CaseMessage>;
  refresh: (signal: AbortSignal) => Promise<boolean>;
  onUnavailable: () => void;
};

function messageFailure(error: unknown) {
  if (error instanceof Error) return error as Error & { status?: number; code?: string };
  return undefined;
}

export default function FollowUpThread({
  messages, canCompose, anonymousReporter, send, refresh, onUnavailable,
}: ThreadProps) {
  const [draft, setDraft] = useState('');
  const [pending, setPending] = useState(false);
  const [error, setError] = useState('');
  const [invalid, setInvalid] = useState(false);
  const [receipt, setReceipt] = useState<CaseMessage>();
  const [closed, setClosed] = useState(false);
  const [needsRefresh, setNeedsRefresh] = useState(false);
  const operation = useRef<AbortController | null>(null);
  const retry = useRef<MessageSubmission | null>(null);
  const textarea = useRef<HTMLTextAreaElement>(null);
  const heading = useRef<HTMLHeadingElement>(null);

  useEffect(() => () => operation.current?.abort(), []);

  function denied(failure: unknown) {
    const status = messageFailure(failure)?.status;
    if (status !== 401 && status !== 403 && status !== 404) return false;
    onUnavailable();
    return true;
  }

  async function refreshThread(signal: AbortSignal) {
    try {
      const stillCanCompose = await refresh(signal);
      if (signal.aborted) return;
      if (!stillCanCompose) {
        retry.current = null;
        setDraft('');
        if (canCompose) heading.current?.focus();
      }
      setNeedsRefresh(false);
    } catch (failure) {
      if (signal.aborted || denied(failure)) return;
      setNeedsRefresh(true);
      setError('The latest messages and case status could not be loaded. Refresh messages to try again.');
    }
  }

  async function run(perform: (signal: AbortSignal) => Promise<void>) {
    if (operation.current) return;
    const controller = new AbortController();
    operation.current = controller;
    setPending(true);
    setError('');
    try {
      await perform(controller.signal);
    } finally {
      operation.current = null;
      if (!controller.signal.aborted) setPending(false);
    }
  }

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault();
    if (!canCompose || closed || needsRefresh || operation.current) return;
    const text = draft.trim();
    if (!text) {
      setInvalid(true);
      setError('Enter a message before sending.');
      textarea.current?.focus();
      return;
    }

    await run(async (signal) => {
      setReceipt(undefined);
      try {
        if (retry.current?.text !== text) retry.current = { text, retryToken: crypto.randomUUID() };
        const sent = await send(retry.current, signal);
        if (signal.aborted) return;
        retry.current = null;
        setDraft('');
        setReceipt(sent);
        await refreshThread(signal);
      } catch (failure) {
        if (signal.aborted || denied(failure)) return;
        const { code, status } = messageFailure(failure) ?? {};
        if (code === 'case_closed') {
          retry.current = null;
          setDraft('');
          setClosed(true);
          heading.current?.focus();
          setError('The case is closed. Your message was not sent.');
          await refreshThread(signal);
        } else if (code === 'case_revision_conflict') {
          setError('The case changed. Your message was not sent.');
          await refreshThread(signal);
        } else if (status === 400 || code === 'retry_conflict') {
          retry.current = null;
          setError('Your message was not accepted. Review it and try again.');
        } else {
          setError('Sending could not be confirmed. You can retry the same message.');
        }
      }
    });
  }

  const history = messages && receipt && !messages.some(({ messageId }) => messageId === receipt.messageId)
    ? [...messages, receipt] : messages;

  return (
    <Card className="employee-stack">
      <h2 ref={heading} tabIndex={-1}>Follow-up messages</h2>
      {!history && <p>Follow-up messages are unavailable.</p>}
      {history?.length === 0 && <p>No messages yet.</p>}
      {!!history?.length && <ol className="follow-up-history">
        {history.map(({ messageId, senderLabel, sentAt, text }) => (
          <li key={messageId}>
            <strong>{senderLabel}</strong>{' · '}
            <time dateTime={sentAt}>{new Date(sentAt).toLocaleString()}</time>
            <p className="follow-up-text">{text}</p>
          </li>
        ))}
      </ol>}
      {history && <div><OutlinedButton disabled={pending} onClick={() => run(refreshThread)}>
        Refresh messages
      </OutlinedButton></div>}
      {closed && canCompose && <p>This thread is read-only.</p>}
      {history && canCompose && !closed && !needsRefresh && (
        <form className="employee-stack" onSubmit={submit}>
          <FormField label="Message" error={invalid ? 'Enter a message before sending.' : undefined}
            hint={anonymousReporter ? 'Avoid including details that could identify you.' : undefined}>
            {(field) => <textarea {...field} ref={textarea} value={draft} rows={4} maxLength={4000}
              readOnly={pending} onChange={(event) => {
                setDraft(event.target.value);
                setInvalid(false);
                setError('');
              }} />}
          </FormField>
          <div><OutlinedButton type="submit" disabled={pending}>Send message</OutlinedButton></div>
        </form>
      )}
      {error && <p className="form-error" role="alert">{error}</p>}
      <LiveStatus>{receipt ? 'Message sent.' : pending ? 'Updating messages…' : ''}</LiveStatus>
    </Card>
  );
}
