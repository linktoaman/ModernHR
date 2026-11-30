import { useEffect, useState } from 'react';
import Banner, { Card, Facts, LiveStatus } from '../shared/ui';
import { accessFailure, employeeRoutes, loadCase } from './employeeApi';
import type { AccessFailure, EmployeeCase, ReportingMode } from './employeeApi';

export function reportingModeLabel(mode: ReportingMode) {
  return mode.named ? 'Confidential named' : 'Anonymous to case staff';
}

export default function Receipt({ caseId, committed, modes, onAccessFailure }: {
  caseId: string;
  committed?: EmployeeCase;
  modes: ReportingMode[];
  onAccessFailure: (failure: AccessFailure) => void;
}) {
  const [loaded, setLoaded] = useState<EmployeeCase | 'unavailable'>();
  const receipt = committed ?? loaded;

  useEffect(() => {
    if (committed) return undefined;
    const request = new AbortController();
    void loadCase(caseId, request.signal).then((item) => {
      if (!request.signal.aborted) setLoaded(item);
    }).catch((error: unknown) => {
      if (request.signal.aborted) return;
      const failure = accessFailure(error);
      if (failure) onAccessFailure(failure);
      else setLoaded('unavailable');
    });
    return () => request.abort();
  }, [caseId, committed, onAccessFailure]);

  if (!receipt) return <LiveStatus>Loading receipt…</LiveStatus>;
  if (receipt === 'unavailable') {
    return (
      <Banner title="Receipt unavailable">
        <a href={employeeRoutes.grievances}>Back to my grievances</a>
      </Banner>
    );
  }

  const mode = modes.find(({ id }) => id === receipt.mode);
  return (
    <Card className="employee-stack">
      <h1>Grievance received</h1>
      <Banner title="Automatic receipt">
        This confirms submission. It is not an acknowledgment from case staff.
      </Banner>
      <Facts items={[
        { id: 'reference', label: 'Case reference', value: receipt.caseId },
        { id: 'time', label: 'Submitted time', value: (
          <time dateTime={receipt.submittedAt}>
            {new Date(receipt.submittedAt).toLocaleString(undefined, {
              dateStyle: 'medium', timeStyle: 'short',
            })}
          </time>
        ) },
        { id: 'mode', label: 'Reporting mode', value: mode ? reportingModeLabel(mode) : receipt.mode },
        { id: 'status', label: 'Status', value: receipt.status },
      ]} />
      <div className="employee-actions">
        <a className="outlined-button employee-action" href={employeeRoutes.case(receipt.caseId)}>Open case</a>
        <a href={employeeRoutes.grievances}>Back to my grievances</a>
      </div>
    </Card>
  );
}
