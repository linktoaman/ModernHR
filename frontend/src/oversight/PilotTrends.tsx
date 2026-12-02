import { useEffect, useState } from 'react';
import Banner, { Card, FormField, LiveStatus, OutlinedButton } from '../shared/ui';
import { loadSnapshot, viewKey } from './oversightApi';
import type { ApprovedView, Measure } from './oversightApi';

type LoadState = Awaited<ReturnType<typeof loadSnapshot>> | { state: 'loading' | 'retry' };

function measureText(measure: Measure, suffix = '') {
  if (measure.state === 'released') return `${measure.value.toLocaleString()}${suffix}`;
  return measure.state === 'suppressed' ? 'Suppressed for privacy' : 'Unavailable';
}

function Categories({ measures }: { measures: readonly Measure[] }) {
  const max = measures.reduce((largest, measure) => (
    measure.state === 'released' ? Math.max(largest, measure.value) : largest
  ), 1);

  if (!measures.length) return <p>No category measures were published for this selection.</p>;

  return (
    <dl className="workspace-facts">
      {measures.map((measure) => (
        <div key={measure.id}>
          <dt>{measure.label}</dt>
          <dd>
            <span>{measureText(measure)}</span>
            {measure.state === 'released' && (
              <svg aria-hidden="true" focusable="false" width="100%" height="0.65rem"
                viewBox="0 0 100 1" preserveAspectRatio="none" style={{ display: 'block' }}>
                <rect width="100" height="1" fill="var(--tint)" />
                <rect width={(measure.value / max) * 100} height="1" fill="var(--accent)" />
              </svg>
            )}
          </dd>
        </div>
      ))}
    </dl>
  );
}

function Timeliness({ acknowledgment, resolution }: {
  acknowledgment: Measure | null;
  resolution: readonly Measure[];
}) {
  return (
    <dl className="workspace-facts">
      <Card>
        <dt>{acknowledgment?.label ?? 'Staff acknowledgment'}</dt>
        <dd>{acknowledgment ? measureText(acknowledgment, '%') : 'Unavailable'}</dd>
      </Card>
      {resolution.map((measure) => (
        <Card key={measure.id}>
          <dt>{measure.label}</dt>
          <dd>{measureText(measure, '%')}</dd>
        </Card>
      ))}
    </dl>
  );
}

function Snapshot({ view }: { view: ApprovedView }) {
  const [result, setResult] = useState<LoadState>({ state: 'loading' });
  const [retryCount, setRetryCount] = useState(0);

  useEffect(() => {
    const request = new AbortController();
    void loadSnapshot(view, request.signal).then((snapshot) => {
      if (!request.signal.aborted) setResult(snapshot);
    }).catch(() => {
      if (!request.signal.aborted) setResult({ state: 'retry' });
    });
    return () => request.abort();
  }, [retryCount, view]);

  if (result.state === 'published') {
    const { categories, acknowledgment, resolution } = result.snapshot;
    if (!categories.length && !acknowledgment && !resolution.length) {
      return <LiveStatus>No measures were published for this selection.</LiveStatus>;
    }
    return (
      <>
        <LiveStatus>Published trends for {view.label}.</LiveStatus>
        <div className="report-grid">
          <Card>
            <h2>Grievance categories</h2>
            <Categories measures={categories} />
          </Card>
          <Card>
            <h2>Within target timeliness</h2>
            <Timeliness acknowledgment={acknowledgment} resolution={resolution} />
          </Card>
        </div>
      </>
    );
  }

  if (result.state === 'retry') {
    return (
      <>
        <LiveStatus>Could not load published trends.</LiveStatus>
        <OutlinedButton onClick={() => {
          setResult({ state: 'loading' });
          setRetryCount((previous) => previous + 1);
        }}>Retry</OutlinedButton>
      </>
    );
  }

  return (
    <LiveStatus>
      {result.state === 'loading' ? 'Loading published trends…' : 'Published trends are unavailable.'}
    </LiveStatus>
  );
}

export default function PilotTrends({ views }: { views: readonly ApprovedView[] }) {
  const [selected, setSelected] = useState(() => views[0] ? viewKey(views[0]) : '');
  const view = views.find((option) => viewKey(option) === selected);

  return (
    <>
      <div className="workspace-hero tracker-hero">
        <p className="tracker-eyebrow">Restricted oversight workspace</p>
        <h1>Pilot trends</h1>
      </div>
      <div className="employee-stack">
        <Banner title="Privacy and reporting">
          <p>Related totals or groups may be withheld to protect privacy.</p>
          <p>
            Automatic receipts do not count as staff acknowledgment. Milestones still open past
            their due date at the reporting cutoff are treated as outside target.
          </p>
        </Banner>
        {view ? (
          <>
            <FormField label="Approved period and slice">
              {(controlProps) => (
                <select {...controlProps} value={selected}
                  onChange={(event) => setSelected(event.currentTarget.value)}>
                  {views.map((option) => (
                    <option key={viewKey(option)} value={viewKey(option)}>{option.label}</option>
                  ))}
                </select>
              )}
            </FormField>
            <Snapshot key={selected} view={view} />
          </>
        ) : <LiveStatus>No approved reporting views are available.</LiveStatus>}
      </div>
    </>
  );
}
