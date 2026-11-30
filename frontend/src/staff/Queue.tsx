import { useEffect, useState } from 'react';
import Banner, { Card, LiveStatus, OutlinedButton, ScrollableTable } from '../shared/ui';
import { isDenied, loadQueue, staffRoutes } from './staffApi';
import type { QueueKind, QueueStatus } from './staffApi';

type QueueResult = Awaited<ReturnType<typeof loadQueue>> | 'denied' | 'error';

function QueueResults({ result, status, retry }: {
  result: QueueResult | undefined;
  status: QueueStatus;
  retry: () => void;
}) {
  if (!result) return <LiveStatus>Loading {status} cases…</LiveStatus>;
  if (result === 'denied') return <Banner title="Queue unavailable">Staff access is required.</Banner>;
  if (result === 'error') {
    return (
      <Banner title="Queue unavailable">
        <p role="alert">The {status} queue could not be loaded.</p>
        <OutlinedButton onClick={retry}>Retry</OutlinedButton>
      </Banner>
    );
  }

  return (
    <>
      <LiveStatus>{result.total} {status} {result.total === 1 ? 'case' : 'cases'}</LiveStatus>
      {result.items.length === 0 ? <p>No {status} cases in your authorized queue.</p> : (
        <ScrollableTable label={`${status === 'open' ? 'Open' : 'Closed'} cases`}>
          <table>
            <thead><tr>
              <th scope="col">Reference</th><th scope="col">Category</th>
              <th scope="col">Priority</th><th scope="col">Owner</th>
              <th scope="col">Acknowledgment</th><th scope="col">Resolution</th>
            </tr></thead>
            <tbody>{result.items.map((item) => (
              <tr key={item.caseId}>
                <th scope="row"><a href={staffRoutes.case(item.caseId)}>{item.caseId}</a></th>
                <td>{item.categoryId}</td><td>{item.priority ?? 'Not set'}</td>
                <td>{item.owner ?? 'Unassigned'}</td>
                <td>{item.timing?.acknowledgment ?? 'Not recorded'}</td>
                <td>{item.timing?.resolution ?? 'Not recorded'}</td>
              </tr>
            ))}</tbody>
          </table>
        </ScrollableTable>
      )}
    </>
  );
}

export default function Queue({ status, kind, notice }: {
  status: QueueStatus;
  kind?: QueueKind;
  notice?: string;
}) {
  const [result, setResult] = useState<QueueResult>();
  const [attempt, setAttempt] = useState(0);
  const [cursors, setCursors] = useState<string[]>([]);
  const cursor = cursors.at(-1);

  useEffect(() => {
    const request = new AbortController();
    void loadQueue(status, request.signal, cursor).then((page) => {
      if (!request.signal.aborted) setResult(page);
    }).catch((error: unknown) => {
      if (!request.signal.aborted) setResult(isDenied(error) ? 'denied' : 'error');
    });
    return () => request.abort();
  }, [attempt, cursor, status]);

  const page = typeof result === 'object' ? result : undefined;
  const queue = page?.queueKind ?? kind;
  const nextCursor = page?.nextCursor;
  let title = 'Case queue';
  if (queue === 'independent') title = 'Independent case queue';
  if (queue === 'hr') title = 'HR case queue';

  return (
    <div className="employee-stack">
      <header className="workspace-hero"><p>Restricted workspace</p><h1>{title}</h1></header>
      {notice && <LiveStatus>{notice}</LiveStatus>}
      <Card className="employee-stack">
        <nav aria-label="Case queue views">
          <ul className="workspace-nav-list">
            <li><a href={staffRoutes.queue} aria-current={status === 'open' ? 'page' : undefined}>Open</a></li>
            <li><a href={staffRoutes.closed} aria-current={status === 'closed' ? 'page' : undefined}>Closed</a></li>
          </ul>
        </nav>
        <QueueResults result={result} status={status} retry={() => {
          setResult(undefined);
          setAttempt((current) => current + 1);
        }} />
        {result && result !== 'denied' && (cursor || nextCursor) && (
          <div className="employee-actions">
            {cursor && <OutlinedButton onClick={() => {
              setResult(undefined);
              setCursors((current) => current.slice(0, -1));
            }}>Previous page</OutlinedButton>}
            {nextCursor && <OutlinedButton onClick={() => {
              setResult(undefined);
              setCursors((current) => [...current, nextCursor]);
            }}>Next page</OutlinedButton>}
          </div>
        )}
      </Card>
    </div>
  );
}
