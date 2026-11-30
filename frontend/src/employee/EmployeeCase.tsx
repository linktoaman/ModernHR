import { useEffect, useRef, useState } from 'react';
import FollowUpThread from '../shared/FollowUpThread';
import Banner, { Card, Facts, LiveStatus, OutlinedButton, StatusChip } from '../shared/ui';
import { reportingModeLabel } from './Receipt';
import { EmployeeApiError, employeeRoutes, loadTrackerCase, sendEmployeeMessage } from './employeeApi';
import type { IntakePolicy, TrackerDetail } from './employeeApi';

export function CaseUnavailable() {
  const heading = useRef<HTMLHeadingElement>(null);
  useEffect(() => {
    heading.current?.focus();
  }, []);

  return (
    <div className="employee-stack">
      <h1 ref={heading} tabIndex={-1}>Case unavailable</h1>
      <p role="alert">This case cannot be accessed.</p>
      <div><a href={employeeRoutes.grievances}>Back to my grievances</a></div>
    </div>
  );
}

function CaseDate({ value }: { value: string | null }) {
  if (value === null) return 'Not recorded';
  return <time dateTime={value}>{new Date(value).toLocaleString()}</time>;
}

export default function EmployeeCase({ caseId, policy }: { caseId: string; policy: IntakePolicy }) {
  const [result, setResult] = useState<TrackerDetail | 'unavailable' | 'error'>();
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const request = new AbortController();
    void loadTrackerCase(caseId, request.signal).then((item) => {
      if (!request.signal.aborted) setResult(item);
    }).catch((failure: unknown) => {
      if (request.signal.aborted) return;
      const unavailable = failure instanceof EmployeeApiError && [401, 403, 404].includes(failure.status);
      setResult(unavailable ? 'unavailable' : 'error');
    });
    return () => request.abort();
  }, [caseId, attempt]);

  async function refresh(signal: AbortSignal) {
    const item = await loadTrackerCase(caseId, signal);
    if (!signal.aborted) setResult(item);
    return item.canCompose && item.milestones.closedAt === null;
  }

  if (result === 'unavailable') return <CaseUnavailable />;

  const back = <div><a href={employeeRoutes.grievances}>Back to my grievances</a></div>;
  if (!result) return <div className="employee-stack">{back}<LiveStatus>Loading case…</LiveStatus></div>;
  if (result === 'error') return (
    <div className="employee-stack">
      {back}
      <Banner title="Could not load case details">
        <p role="alert">Try again to see the latest case information.</p>
        <OutlinedButton onClick={() => {
          setResult(undefined);
          setAttempt((current) => current + 1);
        }}>Retry</OutlinedButton>
      </Banner>
    </div>
  );

  const { categoryId, status, mode, milestones, messages, canCompose, closureGuidance } = result;
  const category = policy.categories.find(({ id }) => id === categoryId)?.label ?? categoryId;
  const reportingMode = policy.modes.find(({ id }) => id === mode);
  const closed = milestones.closedAt !== null;

  return (
    <div className="employee-stack">
      {back}
      <header className="workspace-hero">
        <p>Case reference: <span className="tracker-reference">{caseId}</span></p>
        <h1>{category}</h1>
      </header>
      {closed && <Banner title="This case is closed">
        <p>Follow-up messages are read-only.</p>
        {closureGuidance && <p>{closureGuidance}</p>}
        <p>Contacting HR outside this workspace may reveal your identity.</p>
      </Banner>}
      <div className="content-grid tracker-grid">
        <section aria-label="Follow-up messages">
          <FollowUpThread messages={messages} canCompose={canCompose && !closed}
            anonymousReporter={reportingMode?.named !== true}
            send={(submission, signal) => sendEmployeeMessage(caseId, submission, signal)}
            refresh={refresh} onUnavailable={() => setResult('unavailable')} />
        </section>
        <aside><Card className="employee-stack">
          <h2>Case information</h2>
          <Facts items={[
            { id: 'status', label: 'Status', value: <StatusChip>{closed ? 'Closed' : status}</StatusChip> },
            { id: 'mode', label: 'Reporting mode', value: reportingMode ? reportingModeLabel(reportingMode) : mode },
            { id: 'submitted', label: 'Submitted', value: <CaseDate value={milestones.submittedAt} /> },
            { id: 'acknowledged', label: 'Acknowledged', value: <CaseDate value={milestones.acknowledgedAt} /> },
            ...(closed ? [{ id: 'closed', label: 'Closed on', value: <CaseDate value={milestones.closedAt} /> }] : []),
          ]} />
        </Card></aside>
      </div>
    </div>
  );
}
