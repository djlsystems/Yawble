// The work chart's rules that are not drawing: the bucket a range gets by default, the bucket remembered per page,
// the period labels (in the viewer's own zone) and the axis scales. Shared by WorkChart.vue, the Deliverables page and
// the <yawble-work-chart> widget (widget.ts exports these for the cloud's pages).
import { WORK_BUCKET_SIZES, type WorkBucket, type WorkBucketSize } from '../../../shared/workSeries';

export { WORK_BUCKET_SIZES };
export type { WorkBucket, WorkBucketSize };

const Day = 86_400_000;

/**
 * The bucket a range gets until the person picks one: Day up to 30 days, Week up to 183 days (about 6 months), Month up to
 * 731 days (2 years), else Quarter. The same edges as the core's WorkSeries.DefaultBucket.
 */
export function defaultBucket(from: Date | string | number, to: Date | string | number): WorkBucketSize {
  const days = (new Date(to).getTime() - new Date(from).getTime()) / Day;
  if (!Number.isFinite(days) || days <= 30) return 'day';
  if (days <= 183) return 'week';
  if (days <= 731) return 'month';
  return 'quarter';
}

export const isBucketSize = (v: unknown): v is WorkBucketSize => typeof v === 'string' && (WORK_BUCKET_SIZES as readonly string[]).includes(v);

const storeKey = (key: string) => `yawble.workChart.bucket:${key}`;
/** The bucket the person chose last on the page `key` names, or null (none yet, or no storage). */
export function rememberedBucket(key: string | null | undefined): WorkBucketSize | null {
  if (!key) return null;
  try { const v = localStorage.getItem(storeKey(key)); return isBucketSize(v) ? v : null; } catch { return null; }
}
export function rememberBucket(key: string | null | undefined, bucket: WorkBucketSize): void {
  if (!key) return;
  try { localStorage.setItem(storeKey(key), bucket); } catch { /* no storage: not remembered */ }
}

/** The most periods one stats.workSeries call returns (the core's WorkSeries.MaxBuckets); more are refused. */
export const MaxBuckets = 1000;
/** A local day's place in the sequence of its bucket's periods (weeks start on Monday), so two places' difference counts periods. */
function periodIndex(d: Date, bucket: WorkBucketSize): number {
  const day = Math.floor(Date.UTC(d.getFullYear(), d.getMonth(), d.getDate()) / Day);
  switch (bucket) {
    case 'day': return day;
    case 'week': return Math.floor((day + 3) / 7); // 1 January 1970 was a Thursday
    case 'month': return d.getFullYear() * 12 + d.getMonth();
    case 'quarter': return d.getFullYear() * 4 + Math.floor(d.getMonth() / 3);
    case 'year': return d.getFullYear();
  }
}
/** How many periods the core gives for a range: from the one holding `from` until one reaches `to`, in the viewer's zone. */
export function bucketsIn(from: Date, to: Date, bucket: WorkBucketSize): number {
  const last = new Date(Math.max(from.getTime(), to.getTime() - 1)); // a range ending at a period's first instant does not enter it
  return periodIndex(last, bucket) - periodIndex(from, bucket) + 1;
}
/** The bucket to ask with: the one given, or the next larger one the core does not refuse for the range (MaxBuckets). */
export function fittingBucket(bucket: WorkBucketSize, from: Date, to: Date): WorkBucketSize {
  return WORK_BUCKET_SIZES.slice(WORK_BUCKET_SIZES.indexOf(bucket)).find((b) => bucketsIn(from, to, b) <= MaxBuckets) ?? 'year';
}

/**
 * The deliverables completed over a series and the instant its count begins: its first period's start, which is before
 * the asked day when that falls inside a period. Null when it cannot be known (no answer, no periods, no counts).
 */
export function completedOver(buckets: readonly WorkBucket[] | null | undefined): { completed: number; since: string } | null {
  if (!buckets?.length) return null;
  let completed = 0;
  for (const b of buckets) {
    const n = given(b.deliverables?.completed);
    if (n === null) return null;
    completed += n;
  }
  return { completed, since: buckets[0].start };
}
/** "since Nov 25", the local day of an instant; with the year when it is not this year. Empty for no date. */
export function sinceText(start: string, now = new Date()): string {
  const d = new Date(start);
  if (Number.isNaN(d.getTime())) return '';
  const year = d.getFullYear() === now.getFullYear() ? {} : { year: 'numeric' as const };
  return `since ${d.toLocaleDateString(undefined, { month: 'short', day: 'numeric', ...year })}`;
}

export const BucketLabels: Record<WorkBucketSize, string> = { day: 'Day', week: 'Week', month: 'Month', quarter: 'Quarter', year: 'Year' };

/** A period's short label (the x axis), in the viewer's local zone. */
export function periodLabel(start: string, bucket: WorkBucketSize): string {
  const d = new Date(start);
  if (Number.isNaN(d.getTime())) return start;
  switch (bucket) {
    case 'day': case 'week': return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
    case 'month': return d.toLocaleDateString(undefined, { month: 'short', year: '2-digit' });
    case 'quarter': return `Q${Math.floor(d.getMonth() / 3) + 1} ${d.getFullYear()}`;
    case 'year': return String(d.getFullYear());
  }
}

/** A period's long label (the tooltip and the table), in the viewer's local zone. */
export function periodTitle(start: string, bucket: WorkBucketSize): string {
  const d = new Date(start);
  if (Number.isNaN(d.getTime())) return start;
  switch (bucket) {
    case 'day': return d.toLocaleDateString(undefined, { weekday: 'short', year: 'numeric', month: 'short', day: 'numeric' });
    case 'week': return `Week of ${d.toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })}`;
    case 'month': return d.toLocaleDateString(undefined, { month: 'long', year: 'numeric' });
    case 'quarter': return `Q${Math.floor(d.getMonth() / 3) + 1} ${d.getFullYear()}`;
    case 'year': return String(d.getFullYear());
  }
}

/** A bucket's deliverables: completed, open and closed together. */
export const deliverablesIn = (b: WorkBucket) => (b.deliverables?.open ?? 0) + (b.deliverables?.completed ?? 0) + (b.deliverables?.closed ?? 0);
export const hoursOf = (ms: number) => (Number.isFinite(ms) && ms > 0 ? ms / 3_600_000 : 0);
/** Hours as the chart writes them: 0, 0.25 h, 3.5 h, 42 h. */
export function hoursText(ms: number): string {
  const h = hoursOf(ms);
  if (h === 0) return '0 h';
  if (h < 1) return `${Math.round(h * 100) / 100} h`;
  if (h < 10) return `${Math.round(h * 10) / 10} h`;
  return `${Math.round(h).toLocaleString()} h`;
}

/** A field an older core leaves out: the number when it is one, else null (absent, never 0). */
export const given = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) && v >= 0 ? v : null);

/** A bucket's Busy hours (clock time with an agent running) as the table writes them; an em dash when the core gave none. */
export const hostText = (b: WorkBucket): string => { const ms = given(b.hostMs); return ms === null ? '—' : hoursText(ms); };
export const busyText = (b: WorkBucket): string => { const ms = given(b.busyMs); return ms === null ? '—' : hoursText(ms); };
/** A count as the table writes it; an em dash when the core gave none. */
export const countText = (v: unknown): string => { const c = given(v); return c === null ? '—' : String(c); };

/**
 * The tooltip's agent line: "Agents: 8, up to 7 at once, 2.6 on average while busy" (the average is agent hours over
 * busy hours, one decimal), "no agent ran" when the period had no busy time, null when the core gave no busy time.
 */
export function agentLine(b: WorkBucket): string | null {
  const busy = given(b.busyMs);
  if (busy === null) return null;
  if (busy === 0) return 'no agent ran';
  const agents = given(b.agents);
  const peak = given(b.peakAgents);
  const parts = [
    agents === null ? null : `Agents: ${agents}`,
    peak === null ? null : `up to ${peak} at once`,
    `${(hoursOf(b.agentMs) / hoursOf(busy)).toFixed(1)} on average while busy`,
  ].filter((p): p is string => p !== null);
  const text = parts.join(', ');
  return text.charAt(0).toUpperCase() + text.slice(1);
}

/** The axis: `ticks` equal steps of 1, 2 or 5 x 10^n reaching the highest value (whole steps for counts). */
export function niceScale(v: number, whole: boolean, ticks = 4): { max: number; step: number } {
  const raw = Number.isFinite(v) && v > 0 ? v / ticks : 0;
  let step = whole ? 1 : 0.1;
  if (raw > 0) {
    const p = 10 ** Math.floor(Math.log10(raw));
    step = ([1, 2, 5, 10].map((m) => m * p).find((s) => s >= raw - 1e-12) ?? 10 * p);
    if (whole) step = Math.max(1, Math.ceil(step));
  }
  return { max: step * ticks, step };
}
