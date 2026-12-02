// The core's stats.workSeries contract (core Stats/WorkSeries.cs): work over time, bucketed, for the work chart (the Deliverables page
// and, through the <yawble-work-chart> widget, the cloud's workgroup and org pages).
//   { filter, bucket, from, to, tz? } -> { buckets: [{ start, deliverables: { open, completed, closed }, agentMs, scriptMs }] }
// filter: the same object deliverables.list takes (without its limit). Buckets start at local midnight in tz (week:
// Monday) and come back as UTC ISO instants; an empty period is there with zeros.

/** A period's length. */
export type WorkBucketSize = 'day' | 'week' | 'month' | 'quarter' | 'year';
export const WORK_BUCKET_SIZES: readonly WorkBucketSize[] = ['day', 'week', 'month', 'quarter', 'year'];

/** One period: the deliverables open or ended in it (by their end state), agent run time and script run time. */
export interface WorkBucket {
  /** The period's first instant, UTC ISO. */
  start: string;
  deliverables: { open: number; completed: number; closed: number };
  agentMs: number;
  scriptMs: number;
}

// A type, not an interface: the window's senders take any Record<string, unknown> of params.
export type WorkSeriesParams = {
  filter: Record<string, unknown>;
  bucket: WorkBucketSize;
  from: string;
  to: string;
  /** IANA zone (the viewer's); the core's own zone when absent. */
  tz?: string;
};

export interface WorkSeriesAnswer { buckets: WorkBucket[] }

/** A per-point breakdown for the tooltip (the cloud: one per computer or per workgroup). */
export interface WorkBreakdown { label: string; buckets: WorkBucket[] }
