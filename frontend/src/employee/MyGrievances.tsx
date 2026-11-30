import { useEffect, useState } from 'react';
import Banner, { Card, LiveStatus, OutlinedButton, ScrollableTable, StatusChip } from '../shared/ui';
import { reportingModeLabel } from './Receipt';
import { accessFailure, employeeRoutes, listGrievances } from './employeeApi';
import type { AccessFailure, IntakePolicy, TrackerSummary } from './employeeApi';

export default function MyGrievances({ policy, onAccessFailure }: {
  policy: IntakePolicy;
  onAccessFailure: (failure: AccessFailure) => void;
}) {
  const [result, setResult] = useState<TrackerSummary[] | 'error'>();
  const [attempt, setAttempt] = useState(0);

  useEffect(() => {
    const request = new AbortController();
    void listGrievances(request.signal).then((items) => {
      if (!request.signal.aborted) {
        setResult([...items].sort((left, right) => Date.parse(right.submittedAt) - Date.parse(left.submittedAt)));
      }
    }).catch((error: unknown) => {
      if (request.signal.aborted) return;
      const failure = accessFailure(error);
      if (failure) onAccessFailure(failure);
      else setResult('error');
    });
    return () => request.abort();
  }, [attempt, onAccessFailure]);

  return (
    <div className="employee-stack">
      <header className="workspace-hero tracker-hero">
        <p className="tracker-eyebrow">Employee workspace</p>
        <h1>My grievances</h1>
        <div className="employee-actions">
          <a className="outlined-button employee-action" href={employeeRoutes.intake}>Start a grievance</a>
        </div>
      </header>
      <div className="content-grid tracker-grid">
        <section aria-label="Your grievances" className="employee-stack">
          {!result && <LiveStatus>Loading grievances…</LiveStatus>}
          {result === 'error' && <Banner title="Grievances could not be loaded">
            <p role="alert">Try again to see your grievances.</p>
            <OutlinedButton onClick={() => {
              setResult(undefined);
              setAttempt((current) => current + 1);
            }}>Retry</OutlinedButton>
          </Banner>}
          {Array.isArray(result) && <Card className="employee-stack">
            <LiveStatus>{result.length} {result.length === 1 ? 'grievance' : 'grievances'}</LiveStatus>
            {result.length === 0 ? <p>You haven’t submitted any grievances yet.</p> : (
              <ScrollableTable label="My grievances">
                <table aria-label="My grievances">
                  <thead><tr>
                    <th scope="col">Grievance</th><th scope="col">Status</th>
                    <th scope="col" aria-sort="descending">Submitted</th><th scope="col">Reporting mode</th>
                  </tr></thead>
                  <tbody>{result.map(({ caseId, categoryId, status, submittedAt, mode }) => {
                    const category = policy.categories.find(({ id }) => id === categoryId)?.label ?? categoryId;
                    const reportingMode = policy.modes.find(({ id }) => id === mode);
                    return (
                      <tr key={caseId}>
                        <th scope="row"><a href={employeeRoutes.case(caseId)}>
                          <strong>{category}</strong><br /><span className="tracker-reference">{caseId}</span>
                        </a></th>
                        <td><StatusChip>{status}</StatusChip></td>
                        <td><time dateTime={submittedAt}>{new Date(submittedAt).toLocaleDateString()}</time></td>
                        <td>{reportingMode ? reportingModeLabel(reportingMode) : mode}</td>
                      </tr>
                    );
                  })}</tbody>
                </table>
              </ScrollableTable>
            )}
          </Card>}
        </section>
        <aside><Card className="employee-stack">
          <h2>Your privacy</h2>
          <p>This list only shows grievances you submitted. Your reporting mode is shown for each grievance.</p>
        </Card></aside>
      </div>
    </div>
  );
}
