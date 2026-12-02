import { useEffect, useRef, useState } from 'react';
import FollowUpThread from '../shared/FollowUpThread';
import Banner, { Card, Dialog, Facts, FormField, LiveStatus, OutlinedButton, StatusChip } from '../shared/ui';
import Investigation from './Investigation';
import Resolution from './Resolution';
import {
  canWrite, downloadEvidence, formatDate, isDenied, loadCase, sections, staffRoutes,
  sendStaffMessage, StaffApiError, submitAction, uploadEvidence,
} from './staffApi';
import type { Section, StaffAction, StaffActionRequest, StaffCase } from './staffApi';

type ConfirmAction = { title: string; body: string; button: string; command: StaffAction };
type SelectOption = { id: string; label: string };

function SelectField({ label, value, options, placeholder, disabled, change }: {
  label: string;
  value: string;
  options: SelectOption[];
  placeholder: string;
  disabled: boolean;
  change: (value: string) => void;
}) {
  return <FormField label={label}>{(field) => (
    <select {...field} value={value} disabled={disabled} onChange={(event) => change(event.target.value)}>
      <option value="">{placeholder}</option>
      {options.map(({ id, label: optionLabel }) => <option key={id} value={id}>{optionLabel}</option>)}
    </select>
  )}</FormField>;
}

function Triage({ detail, busy, act, confirmTransfer }: {
  detail: StaffCase;
  busy: boolean;
  act: (command: StaffAction) => Promise<boolean>;
  confirmTransfer: (command: StaffAction) => void;
}) {
  const [destination, setDestination] = useState(detail.queue);
  const [priority, setPriority] = useState(detail.priority ?? '');
  const [owner, setOwner] = useState(detail.owner ?? '');
  const [complexity, setComplexity] = useState(detail.timing?.complexity ?? '');
  const { options, timing } = detail;
  const queues = options?.queues ?? [];
  const priorities = options?.priorities ?? [];
  const owners = options?.ownersByQueue?.[destination];
  const complexities = options?.complexities ?? [];
  const canChange = canWrite(detail, 'changeTriage');
  const canConfirm = canWrite(detail, 'confirmTriage');
  const confirmationQueue = detail.conflict ? detail.queue : detail.suggestedRoute ?? detail.queue;
  const approvedPriority = priorities.some(({ id }) => id === priority);

  function changeRoute(command: StaffAction, nextQueue: string) {
    if (nextQueue !== detail.queue) confirmTransfer(command);
    else void act(command);
  }

  return (
    <div className="employee-stack">
      <Card className="employee-stack">
        <h2>Submitted concern</h2>
        {Object.keys(detail.answers).length === 0 ? <p>No answers were recorded.</p> : (
          <Facts items={Object.entries(detail.answers).map(([id, answer]) => ({
            id, label: id,
            value: <span style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{answer}</span>,
          }))} />
        )}
        {detail.conflict && <Banner title="Conflict flagged">This case requires independent handling.</Banner>}
        {detail.flags.length > 0 && <div><h3>Submission flags</h3>
          <ul>{detail.flags.map((flag) => <li key={flag}>{flag}</li>)}</ul>
        </div>}
      </Card>
      <Card className="employee-stack">
        <h2>Triage and assignment</h2>
        <Facts items={[
          { id: 'suggestion', label: 'Suggested route', value: detail.suggestedRoute ?? 'Manual routing required' },
          { id: 'triage', label: 'Triage confirmation', value: detail.triageConfirmed == null
            ? 'Not available' : (detail.triageConfirmed ? 'Confirmed' : 'Not confirmed') },
        ]} />
        {canChange && queues.length > 0 && <SelectField label="Destination queue" value={destination}
          options={queues} placeholder="Select a queue" disabled={busy} change={(value) => {
            setDestination(value);
            setOwner(value === detail.queue ? detail.owner ?? '' : '');
          }} />}
        {(canChange || canConfirm) && priorities.length > 0 && <SelectField label="Priority"
          value={priority} options={priorities} placeholder="Select a priority"
          disabled={busy} change={setPriority} />}
        <div className="employee-actions">
          {canConfirm && !detail.triageConfirmed && priorities.length > 0 && (
            <OutlinedButton disabled={busy || !approvedPriority || destination !== detail.queue}
              onClick={() => changeRoute({ action: 'confirmTriage', priority }, confirmationQueue)}>
              Confirm triage
            </OutlinedButton>
          )}
          {canChange && queues.length > 0 && priorities.length > 0 && (
            <OutlinedButton disabled={busy || !approvedPriority || !queues.some(({ id }) => id === destination)}
              onClick={() => changeRoute({ action: 'changeTriage', queue: destination, priority }, destination)}>
              Save routing and priority
            </OutlinedButton>
          )}
          {canWrite(detail, 'reportConflict') && !detail.conflict && (
            <OutlinedButton disabled={busy} onClick={() => confirmTransfer({ action: 'reportConflict' })}>
              Report conflict and transfer
            </OutlinedButton>
          )}
        </div>
        {canWrite(detail, 'assign') && owners && (
          <>
            <SelectField label="Owner" value={owner} options={owners} placeholder="Unassigned"
              disabled={busy || !destination} change={setOwner} />
            {destination !== detail.queue && <p>Save the destination before assigning an owner.</p>}
            <div><OutlinedButton disabled={busy || destination !== detail.queue
              || owner === (detail.owner ?? '') || (!!owner && !owners.some(({ id }) => id === owner))}
              onClick={() => void act({ action: 'assign', owner: owner || null })}>Save owner</OutlinedButton></div>
          </>
        )}
      </Card>
      <Card className="employee-stack">
        <h2>Deadlines</h2>
        <Facts items={[
          { id: 'ack-due', label: 'Acknowledgment due', value: formatDate(timing?.acknowledgmentDueAt) },
          { id: 'ack', label: 'Acknowledged at', value: formatDate(timing?.acknowledgedAt) },
          { id: 'ack-status', label: 'Acknowledgment status', value: timing?.acknowledgment ?? 'Not recorded' },
          { id: 'complexity', label: 'Recorded complexity', value: timing?.complexity ?? 'Not set' },
          { id: 'res-due', label: 'Resolution due', value: formatDate(timing?.resolutionDueAt) },
          { id: 'res-status', label: 'Resolution status', value: timing?.resolution ?? 'Not recorded' },
        ]} />
        {canWrite(detail, 'acknowledge') && timing && !timing.acknowledgedAt && (
          <div><OutlinedButton disabled={busy} onClick={() => void act({ action: 'acknowledge' })}>
            Acknowledge case
          </OutlinedButton></div>
        )}
        {canWrite(detail, 'classify') && complexities.length > 0 && (
          <>
            <SelectField label="Complexity" value={complexity} options={complexities}
              placeholder="Select complexity" disabled={busy} change={setComplexity} />
            <div><OutlinedButton disabled={busy || complexity === timing?.complexity
              || !complexities.some(({ id }) => id === complexity)}
              onClick={() => void act({ action: 'classify', complexity })}>Save complexity</OutlinedButton></div>
          </>
        )}
      </Card>
    </div>
  );
}

type CaseResult = StaffCase | 'denied' | 'error';
type Operation = 'update' | 'upload' | 'download';

export default function CaseWorkspace({ caseId, section, onTransfer }: {
  caseId: string;
  section: Section;
  onTransfer: () => void;
}) {
  const [result, setResult] = useState<CaseResult>();
  const [attempt, setAttempt] = useState(0);
  const [pending, setPending] = useState<Operation>();
  const [notice, setNotice] = useState('');
  const [error, setError] = useState('');
  const [confirmation, setConfirmation] = useState<ConfirmAction>();
  const operation = useRef<AbortController | null>(null);
  const retry = useRef<{ actionKey: string; request: StaffActionRequest } | null>(null);

  useEffect(() => {
    const controller = new AbortController();
    void loadCase(caseId, controller.signal).then((detail) => {
      if (!controller.signal.aborted) setResult(detail);
    }).catch((failure: unknown) => {
      if (!controller.signal.aborted) setResult(isDenied(failure) ? 'denied' : 'error');
    });
    return () => controller.abort();
  }, [attempt, caseId]);

  useEffect(() => () => operation.current?.abort(), []);

  function clearCase(next: 'denied' | 'error') {
    retry.current = null;
    setConfirmation(undefined);
    setNotice('');
    setResult(next);
  }

  function reloadCase() {
    setNotice('');
    setError('');
    setResult(undefined);
    setAttempt((current) => current + 1);
  }

  async function run(kind: Operation, perform: (signal: AbortSignal) => Promise<boolean>) {
    if (operation.current) return false;
    const controller = new AbortController();
    operation.current = controller;
    setPending(kind);
    setError('');
    setNotice('');
    try {
      return await perform(controller.signal);
    } catch (failure) {
      if (controller.signal.aborted) return false;
      if (isDenied(failure)) {
        if (kind === 'upload') setError('Evidence was not saved.');
        clearCase('denied');
      } else if (kind === 'upload') {
        if (failure instanceof StaffApiError && ([400, 413, 415, 422].includes(failure.status)
          || ['evidence_rejected', 'evidence_unavailable', 'case_revision_conflict'].includes(failure.code ?? ''))) {
          setError('Evidence was not saved. Check the file and try again.');
        } else {
          setError('Evidence could not be confirmed as saved. Refresh the case before trying again.');
        }
      } else if (kind === 'download') {
        setError('Evidence could not be downloaded. Try again.');
      } else if (failure instanceof StaffApiError && failure.status === 409) {
        clearCase('error');
        setError('The change was not applied. Reload the case before trying again.');
      } else {
        setError('The change could not be confirmed. Try again.');
      }
      return false;
    } finally {
      operation.current = null;
      if (!controller.signal.aborted) setPending(undefined);
    }
  }

  async function refresh(signal: AbortSignal) {
    try {
      const detail = await loadCase(caseId, signal);
      if (signal.aborted) return undefined;
      setResult(detail);
      return detail;
    } catch (failure) {
      if (!signal.aborted) {
        clearCase(isDenied(failure) ? 'denied' : 'error');
        setError('The latest case information could not be loaded.');
      }
      return undefined;
    }
  }

  async function refreshMessages(signal: AbortSignal) {
    const updated = await loadCase(caseId, signal);
    if (!signal.aborted) setResult(updated);
    return !!updated.messages && canWrite(updated, 'sendMessage');
  }

  const detail = typeof result === 'object' ? result : undefined;
  const busy = !!pending;

  async function act(command: StaffAction) {
    if (!detail || !canWrite(detail, command.action)) return false;
    return run('update', async (signal) => {
      const actionKey = JSON.stringify({ ...command, expectedRevision: detail.revision });
      if (retry.current?.actionKey !== actionKey) {
        retry.current = { actionKey, request: {
          ...command, expectedRevision: detail.revision, retryToken: crypto.randomUUID(),
        } };
      }
      const receipt = await submitAction(caseId, retry.current.request, signal);
      if (signal.aborted) return false;
      retry.current = null;
      if (receipt && 'transferred' in receipt) {
        setResult(undefined);
        onTransfer();
        return true;
      }
      if (await refresh(signal)) {
        setNotice(command.action === 'close' ? 'Case closed.' : 'Case updated.');
        return true;
      }
      return false;
    });
  }

  function upload(file: File) {
    if (!detail || !canWrite(detail, 'uploadEvidence')) return Promise.resolve(false);
    return run('upload', async (signal) => {
      const receipt = await uploadEvidence(caseId, file, signal);
      if (signal.aborted) return false;
      const updated = await refresh(signal);
      if (!updated) return false;
      const listed = updated.evidence?.some(({ evidenceId }) => evidenceId === receipt.evidenceId);
      if (receipt.status === 'available' && listed !== false) {
        setNotice('Evidence attached.');
        return true;
      }
      if (receipt.status === 'pending') setNotice('Evidence is pending and is not yet available.');
      else if (receipt.status === 'failure' || receipt.status === 'failed') setError('Evidence was not saved.');
      else setError('Evidence could not be confirmed as saved. Refresh the case before trying again.');
      return false;
    });
  }

  async function download(evidenceId: string) {
    await run('download', async (signal) => {
      const file = await downloadEvidence(caseId, evidenceId, signal);
      if (signal.aborted) return false;
      const url = URL.createObjectURL(file);
      const link = document.createElement('a');
      link.href = url;
      link.download = 'evidence';
      link.click();
      window.setTimeout(() => URL.revokeObjectURL(url), 0);
      setNotice('Evidence download started.');
      return true;
    });
  }

  function startTransfer(command: StaffAction) {
    setConfirmation({
      title: 'Confirm case transfer',
      body: 'You may lose access after this transfer. Information already disclosed cannot be taken back.',
      button: 'Transfer case', command,
    });
  }

  let status = notice;
  if (pending === 'upload') status = 'Uploading evidence…';
  if (pending === 'download') status = 'Downloading evidence…';
  if (pending === 'update') status = 'Saving case update…';

  return (
    <div className="employee-stack">
      <div><a className="employee-action" href={detail?.closed ? staffRoutes.closed : staffRoutes.queue}>
        Back to case queue
      </a></div>
      {error && <p role="alert" className="form-error">{error}</p>}
      {!result && <LiveStatus>Loading case…</LiveStatus>}
      {result === 'denied' && <Banner title="Case unavailable">This case cannot be accessed.</Banner>}
      {result === 'error' && <Banner title="Case unavailable">
        <p>The case could not be loaded.</p>
        <OutlinedButton onClick={reloadCase}>Retry</OutlinedButton>
      </Banner>}
      {detail && <>
        <header className="workspace-hero">
          <p>Restricted workspace</p><h1>{detail.categoryId}</h1><p>Case reference: {detail.caseId}</p>
          {section === 'messages' && detail.closed && <p><StatusChip>Closed</StatusChip></p>}
        </header>
        <nav aria-label="Case sections">
          <ul className="workspace-nav-list">{sections.map(({ id, label }) => (
            <li key={id}><a href={staffRoutes.case(caseId, id)} aria-current={section === id ? 'page' : undefined}>
              {label}
            </a></li>
          ))}</ul>
        </nav>
        <LiveStatus>{status}</LiveStatus>
        {section === 'investigation' && (
          <div><OutlinedButton disabled={busy} onClick={reloadCase}>Refresh case</OutlinedButton></div>
        )}
        {detail.closed && section !== 'resolution' && <p>This case is closed and read-only.</p>}
        {!detail.closed && !detail.capabilities && <p>Case editing permissions are not available.</p>}
        <div className="content-grid">
          <section aria-label={sections.find(({ id }) => id === section)?.label}>
            {section === 'triage' && <Triage key={detail.revision} detail={detail} busy={busy}
              act={act} confirmTransfer={startTransfer} />}
            {section === 'investigation' && <Investigation detail={detail} busy={busy}
              act={act} upload={upload} download={download} />}
            {section === 'messages' && <FollowUpThread messages={detail.messages}
              canCompose={canWrite(detail, 'sendMessage')}
              send={(submission, signal) => sendStaffMessage(caseId, detail.revision, submission, signal)}
              refresh={refreshMessages} onUnavailable={() => clearCase('denied')} />}
            {section === 'resolution' && <Resolution detail={detail} busy={busy} confirmClose={(resolution) => {
              setConfirmation({
                title: 'Confirm case closure', body: 'Closing this case makes it read-only.',
                button: 'Close case', command: { action: 'close', internalResolution: resolution },
              });
            }} />}
          </section>
          <aside><Card className="employee-stack">
            <h2>Case information</h2>
            <Facts items={[
              { id: 'mode', label: 'Reporting mode', value: detail.mode },
              ...(detail.namedReporter ? [{ id: 'reporter', label: 'Named reporter', value: detail.namedReporter }] : []),
              { id: 'submitted', label: 'Submitted', value: formatDate(detail.submittedAt) },
              { id: 'queue', label: 'Queue', value: detail.queue },
              { id: 'owner', label: 'Owner', value: detail.owner ?? 'Unassigned' },
              { id: 'priority', label: 'Priority', value: detail.priority ?? 'Not set' },
            ]} />
          </Card></aside>
        </div>
        {confirmation && <Dialog title={confirmation.title} open onDismiss={() => setConfirmation(undefined)}>
          <p>{confirmation.body}</p>
          <div className="employee-actions">
            <OutlinedButton onClick={() => setConfirmation(undefined)}>Cancel</OutlinedButton>
            <OutlinedButton disabled={busy} onClick={() => {
              setConfirmation(undefined);
              void act(confirmation.command);
            }}>{confirmation.button}</OutlinedButton>
          </div>
        </Dialog>}
      </>}
    </div>
  );
}
