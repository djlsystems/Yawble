// The core's stats.workSeries contract (core Stats/WorkSeries.cs): work over time, bucketed, for the work chart (the Deliverables page
// and, through the <yawble-work-chart> widget, the cloud's workgroup and org pages).
//   { filter?, bucket?, from, to, tz? } -> { buckets: [{ start, deliverables: { open, completed, closed }, agentMs, scriptMs,
//     busyMs?, hostMs?, agents?, peakAgents? }], bucket, tz, end, now }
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
  /** Every agent run's time in the period, added up (two agents for an hour: 2 h). */
  agentMs: number;
  scriptMs: number;
  /** Clock time in the period with at least one agent running. Absent from an older core (not 0). */
  busyMs?: number;
  /** Every host run's time in the period, added up (two runs for an hour: 2 h). Absent from an older core (not 0). */
  hostMs?: number;
  /** The agents that ran in the period. Absent from an older core. */
  agents?: number;
  /** The most agents running at the same moment in the period. Absent from an older core. */
  peakAgents?: number;
}

// A type, not an interface: the window's senders take any Record<string, unknown> of params.
export type WorkSeriesParams = {
  /** deliverables.list's filter; absent: every deliverable. */
  filter?: Record<string, unknown>;
  /** Absent: the range's default size. */
  bucket?: WorkBucketSize;
  from: string;
  to: string;
  /** IANA zone (the viewer's); the core's own zone when absent. */
  tz?: string;
};

export interface WorkSeriesAnswer {
  buckets: WorkBucket[];
  /** The size used: the one asked for, or the range's default. */
  bucket: WorkBucketSize;
  /** The zone asked for; without one, the core computer's zone id (on Windows a Windows id, e.g. "GMT Standard Time"). */
  tz: string;
  /** The last bucket's end, UTC ISO; null when there are no buckets. */
  end: string | null;
  /** The core's now, ISO 8601 with offset. */
  now: string;
}

/** A per-point breakdown for the tooltip (the cloud: one per computer or per workgroup). */
export interface WorkBreakdown { label: string; buckets: WorkBucket[] }
