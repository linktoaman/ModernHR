const base = '/api/v1/oversight';

export const trendsRoute = '#/oversight/trends';

export type ApprovedView = Readonly<{ periodId: string; sliceId: string; label: string }>;

export type Measure = Readonly<{ id: string; label: string } & (
  { state: 'released'; value: number } | { state: 'suppressed' | 'unavailable' }
)>;

type PublishedSnapshot = Readonly<{
  categories: readonly Measure[];
  acknowledgment: Measure | null;
  resolution: readonly Measure[];
}>;

type SnapshotResult = { state: 'published'; snapshot: PublishedSnapshot } | { state: 'unavailable' };

function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === 'object' && value !== null && !Array.isArray(value);
}

function isId(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= 64
    && !/[^a-zA-Z0-9_.-]/.test(value);
}

function isLabel(value: unknown): value is string {
  return typeof value === 'string' && value.length <= 120 && value.trim().length > 0;
}

export function viewKey({ periodId, sliceId }: ApprovedView) {
  return `${periodId}:${sliceId}`;
}

export function readApprovedViews(): ApprovedView[] {
  const config = document.querySelector<HTMLMetaElement>('meta[name="oversight-approved-views"]');
  if (!config) return [];

  try {
    const entries: unknown = JSON.parse(config.content);
    if (!Array.isArray(entries)) return [];

    const views = new Map<string, ApprovedView>();
    for (const entry of entries as unknown[]) {
      if (!isRecord(entry)) return [];
      const { periodId, sliceId, label } = entry;
      if (!isId(periodId) || !isId(sliceId) || !isLabel(label)) return [];
      const view = { periodId, sliceId, label };
      const key = viewKey(view);
      if (views.has(key)) return [];
      views.set(key, view);
    }
    return [...views.values()];
  } catch {
    return [];
  }
}

function readMeasure(input: unknown, maximum: number): Measure | undefined {
  if (!isRecord(input)) return undefined;
  const { id, label, suppressed, value } = input;
  if (!isId(id) || !isLabel(label)) return undefined;
  if (suppressed === true) return { id, label, state: 'suppressed' };
  if (suppressed === false && typeof value === 'number'
    && Number.isSafeInteger(value) && value >= 0 && value <= maximum) {
    return { id, label, state: 'released', value };
  }
  return { id, label, state: 'unavailable' };
}

function readMeasures(input: unknown, maximum: number): Measure[] | undefined {
  if (!Array.isArray(input)) return undefined;
  const measures = new Map<string, Measure>();
  for (const entry of input as unknown[]) {
    const measure = readMeasure(entry, maximum);
    if (!measure || measures.has(measure.id)) return undefined;
    measures.set(measure.id, measure);
  }
  return [...measures.values()];
}

function readSnapshot(input: unknown, view: ApprovedView): PublishedSnapshot | undefined {
  if (!isRecord(input) || input.periodId !== view.periodId || input.sliceId !== view.sliceId
    || !isId(input.version)) return undefined;

  const categories = readMeasures(input.categories, Number.MAX_SAFE_INTEGER);
  const acknowledgment = input.acknowledgment === null ? null : readMeasure(input.acknowledgment, 100);
  const resolution = readMeasures(input.resolution, 100);
  if (!categories || acknowledgment === undefined || !resolution) return undefined;
  return { categories, acknowledgment, resolution };
}

function request(path: string, signal: AbortSignal) {
  return fetch(`${base}${path}`, {
    signal, credentials: 'same-origin', cache: 'no-store', redirect: 'error',
  });
}

export async function confirmOversightAccess(signal: AbortSignal) {
  const response = await request('/', signal);
  return response.status === 204;
}

export async function loadSnapshot(view: ApprovedView, signal: AbortSignal): Promise<SnapshotResult> {
  const { periodId, sliceId } = view;
  const query = new URLSearchParams({ periodId, sliceId });
  const response = await request(`/snapshots?${query}`, signal);
  if ([400, 401, 403, 404, 410].includes(response.status)) return { state: 'unavailable' };
  if (!response.ok) throw new Error('Snapshot request failed.');

  const input: unknown = await response.json().catch(() => null);
  const snapshot = readSnapshot(input, view);
  return snapshot ? { state: 'published', snapshot } : { state: 'unavailable' };
}
