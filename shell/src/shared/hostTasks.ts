/**
 * A host run's id as the wire sends it: a string such as "YAWENG-T201" (an older core sent a positive number, kept as it
 * came so a call hands the core back what it sent).
 */
export type HostRunId = string | number;

/** A wire run id: a non-empty string, or an old positive whole number; null for anything else. */
export function hostRunIdOf(v: unknown): HostRunId | null {
  if (typeof v === 'number') return Number.isInteger(v) && v > 0 ? v : null;
  if (typeof v === 'string') return v.trim() ? v.trim() : null;
  return null;
}

/** A run id as the person reads it, as Settings > Integrations > Programs shows it: "#YAWENG-T201". */
export const runLabel = (id: HostRunId): string => `#${id}`;

/** Two ids name the same run (a number and its digits as a string do too). */
export const sameRun = (a: HostRunId | null | undefined, b: HostRunId | null | undefined): boolean =>
  a != null && b != null && String(a) === String(b);

/** The run's number inside its id ("YAWENG-T201" is 201), for putting runs in order; 0 when it has none. */
export function runNumber(id: HostRunId): number {
  const m = /(\d+)\s*$/.exec(String(id));
  return m ? Number(m[1]) : 0;
}

/**
 * A request folded into another run (the core's coveredBy): 'same' when it asked for the same task and values as run
 * runId; 'ancestor' when its commit is an ancestor of that run's commit (all other values equal). It gets run runId's
 * result; should that run fail, the core queues it again on its own.
 */
export interface CoveredBy {
  runId: HostRunId;
  relation: 'same' | 'ancestor';
  commit: string | null;
  coveringCommit: string | null;
}

/** A run record's coveredBy, or null when absent or not one (an older core sends none). */
export function coveredByOf(v: unknown): CoveredBy | null {
  if (!v || typeof v !== 'object' || Array.isArray(v)) return null;
  const r = v as Record<string, unknown>;
  const runId = hostRunIdOf(r.runId);
  if (runId === null) return null;
  if (r.relation !== 'same' && r.relation !== 'ancestor') return null;
  const sha = (x: unknown) => (typeof x === 'string' && x.trim() ? x.trim() : null);
  return { runId, relation: r.relation, commit: sha(r.commit), coveringCommit: sha(r.coveringCommit) };
}

/** A commit as a line shows it: its first 7 characters. */
export const shortCommit = (c: string): string => c.slice(0, 7);

/**
 * How a covered request relates to the run that covers it: "abc1234 is an ancestor of def5678" or "same task and
 * values". An ancestor relation without both commits (an older answer) says "an earlier commit".
 */
export function coverRelationWords(c: CoveredBy): string {
  if (c.relation === 'same') return 'same task and values';
  if (c.commit && c.coveringCommit) return `${shortCommit(c.commit)} is an ancestor of ${shortCommit(c.coveringCommit)}`;
  return 'an earlier commit of the same task and values';
}

/** "covered by #YAWENG-T59 (abc1234 is an ancestor of def5678)", "covered by #YAWENG-T59 (same task and values)". */
export function coveredWords(c: CoveredBy): string {
  return `covered by ${runLabel(c.runId)} (${coverRelationWords(c)})`;
}

/**
 * A task a team's script or agent runs on this computer itself (app.overview hostTasks), such as a release build.
 * Quitting or restarting the app stops it, so the update line and Quit name it and offer to wait for it.
 */
export interface HostTask {
  task: string;
  team: string | null;
  teamId: string | number | null;
  runId: HostRunId | null;
  startedAt: string;
  script: string | null;
  /** running, or queued behind another run (an older core lists only running ones). */
  state: 'running' | 'queued';
  /** The value of each parameter it runs with; null for none (or an older core). */
  values: Record<string, string> | null;
  /** Who asked for the run (a member's name), when known. */
  requestedBy: string | null;
  /** queued: the run it waits for, when known. */
  waitsFor: HostRunId | null;
  /** The member's name when a member of the run's team asked for it; null otherwise (or an older core). */
  member?: string | null;
  /** The deliverable it was asked in; null for the person's own run (or an older core). */
  deliverable?: string | number | null;
  /** Folded into another run: it follows that run's result and does not wait in the queue itself; null otherwise (or an older core). */
  coveredBy?: CoveredBy | null;
}

/** A request folded into another run: it neither runs nor waits for its turn. */
export const isCovered = (t: Pick<HostTask, 'coveredBy'>): boolean => !!t.coveredBy;

const text = (v: unknown): string | null => (typeof v === 'string' && v.trim() ? v.trim() : null);

const runIdOf = (v: unknown): HostRunId | null => {
  if (v && typeof v === 'object') return runIdOf((v as { runId?: unknown }).runId);
  return hostRunIdOf(v);
};
/** A team is named by its uid string; an older core's whole number is kept as it is. */
const teamIdOf = (v: unknown): string | number | null => {
  if (typeof v === 'string') return v.trim() ? v.trim() : null;
  return typeof v === 'number' && Number.isInteger(v) ? v : null;
};
/** A deliverable as the core names it ("ENG-D12"); an older core's number is kept. */
const deliverableOf = (v: unknown): string | number | null => {
  if (typeof v === 'string') {
    const s = v.trim();
    if (/^\d+$/.test(s)) return Number(s) > 0 ? Number(s) : null;
    return /^[A-Za-z][A-Za-z0-9]{1,9}-[Dd]\d+$/.test(s) ? s.toUpperCase() : null;
  }
  return typeof v === 'number' && Number.isInteger(v) && v > 0 ? v : null;
};

const valuesOf = (v: unknown): Record<string, string> | null => {
  if (!v || typeof v !== 'object' || Array.isArray(v)) return null;
  const out: Record<string, string> = {};
  for (const [k, x] of Object.entries(v)) {
    if (!k.trim()) continue;
    if (typeof x === 'string') out[k] = x;
    else if (typeof x === 'number' || typeof x === 'boolean') out[k] = String(x);
  }
  return Object.keys(out).length ? out : null;
};

/**
 * The overview's host tasks, oldest first; null when the core says it could not read them (hostTasks: null), so a
 * task may be running. An older core sends no field (or something else): no tasks, as before.
 */
export function hostTasksOf(overview: unknown): HostTask[] | null {
  const list = overview && typeof overview === 'object' ? (overview as { hostTasks?: unknown }).hostTasks : undefined;
  if (list === null) return null;
  if (!Array.isArray(list)) return [];
  const out: HostTask[] = [];
  for (const e of list) {
    if (!e || typeof e !== 'object') continue;
    const r = e as Record<string, unknown>;
    const task = text(r.task);
    if (!task) continue;
    const coveredBy = coveredByOf(r.coveredBy);
    out.push({
      task,
      team: text(r.team),
      teamId: teamIdOf(r.teamId),
      runId: hostRunIdOf(r.runId),
      startedAt: typeof r.startedAt === 'string' ? r.startedAt : '',
      script: text(r.script),
      // A covered request runs nothing of its own: it is listed beside the queue, never as running.
      state: r.state === 'queued' || coveredBy ? 'queued' : 'running',
      values: valuesOf(r.values),
      requestedBy: text(r.requestedBy),
      waitsFor: r.state === 'queued' && !coveredBy ? runIdOf(r.waitsFor) : null,
      member: text(r.member),
      deliverable: deliverableOf(r.deliverable),
      ...(coveredBy ? { coveredBy } : {}),
    });
  }
  return out;
}

/** "6m", "1h 5m", "under a minute"; '' when the start is unknown or in the future by more than a minute. */
export function elapsedWords(startedAt: string, now: number): string {
  const t = Date.parse(startedAt);
  if (!startedAt || Number.isNaN(t)) return '';
  const ms = now - t;
  if (ms < -60_000) return '';
  const m = Math.floor(Math.max(0, ms) / 60_000);
  if (m < 1) return 'under a minute';
  if (m < 60) return `${m}m`;
  const h = Math.floor(m / 60);
  return m % 60 ? `${h}h ${m % 60}m` : `${h}h`;
}

const VALUE_MAX = 16;
/** A parameter value as a line shows it: at most 16 characters, a longer one cut with "…". */
const shortValue = (v: string): string => (v.length > VALUE_MAX ? `${v.slice(0, VALUE_MAX - 1)}…` : v);

/**
 * One run as the quit or restart question lists it: "Run 59, Yawble Ops, test-ref, running 6m: quitting stops it";
 * queued: "Run 60, Yawble Ops, test-ref, queued behind run 59: quitting cancels it". Values follow the task name
 * ("test-ref (commit <the commit>)"); a team that is gone, or an unknown start, is left out.
 */
export function hostRunLine(t: HostTask, now: number, kind: 'quit' | 'restart' = 'quit'): string {
  const values = t.values ? Object.entries(t.values).map(([k, v]) => `${k} ${shortValue(v)}`).join(', ') : '';
  const what = values ? `${t.task} (${values})` : t.task;
  let where: string;
  if (t.coveredBy) where = `covered by ${runLabel(t.coveredBy.runId)}, so it ends with that run`;
  else if (t.state === 'queued') where = t.waitsFor ? `queued behind ${runLabel(t.waitsFor)}` : 'queued';
  else {
    const took = elapsedWords(t.startedAt, now);
    where = took ? `running ${took}` : 'running';
  }
  const verb = kind === 'restart' ? 'restarting' : 'quitting';
  const head = t.runId !== null ? `Run ${runLabel(t.runId)}` : 'A run';
  return `${[head, t.team, what, where].filter((x): x is string => !!x).join(', ')}: ${verb} ${t.state === 'queued' ? 'cancels' : 'stops'} it`;
}

/**
 * "1 host run is running", "2 host runs are running and 1 is queued", "1 host run is queued"; a request covered by
 * another run is counted on its own: "1 host run is running and 1 is covered by another run".
 */
export function hostRunsCount(tasks: HostTask[]): string {
  const covered = tasks.filter(isCovered).length;
  const queued = tasks.filter((t) => t.state === 'queued' && !isCovered(t)).length;
  const running = tasks.length - queued - covered;
  const runs = (n: number) => `${n} host run${n === 1 ? '' : 's'}`;
  const is = (n: number) => (n === 1 ? 'is' : 'are');
  const parts: [number, string][] = (
    [[running, 'running'], [queued, 'queued'], [covered, 'covered by another run']] as [number, string][]
  ).filter(([n]) => n > 0);
  if (parts.length === 0) return `${runs(0)} are queued`;
  const [first, ...rest] = parts;
  return andList([`${runs(first[0])} ${is(first[0])} ${first[1]}`, ...rest.map(([n, w]) => `${n} ${is(n)} ${w}`)]);
}

/** "a", "a and b", "a, b and c". */
export function andList(items: string[]): string {
  if (items.length <= 1) return items[0] ?? '';
  return `${items.slice(0, -1).join(', ')} and ${items[items.length - 1]}`;
}

/** One task as the person reads it: "release-mac (Deploy)", "release-mac (Deploy, started by the script release-watcher)". */
export function hostTaskWords(t: HostTask, markQueued = false): string {
  const mark = !markQueued || t.state !== 'queued' ? null : t.coveredBy ? `covered by ${runLabel(t.coveredBy.runId)}` : 'queued';
  const about = [t.team, t.script ? `started by the script ${t.script}` : null, mark].filter((x): x is string => !!x);
  return about.length ? `${t.task} (${about.join(', ')})` : t.task;
}

/** "release-mac (Deploy) is running on this computer", "a (X) and b (Y) are running on this computer"; '' for none. */
export function hostTasksRunning(tasks: HostTask[]): string {
  if (tasks.length === 0) return '';
  const queued = tasks.filter((t) => t.state === 'queued').length;
  const mixed = queued > 0 && queued < tasks.length;
  const words = tasks.map((t) => hostTaskWords(t, mixed));
  const how = queued === 0 ? 'running' : mixed ? 'running or queued' : 'queued';
  return `${andList(words)} ${tasks.length === 1 ? 'is' : 'are'} ${how} on this computer`;
}

/** The tasks' names only, for "Restarts when release-mac ends". */
export function hostTaskNames(tasks: HostTask[]): string[] {
  return tasks.map((t) => t.task);
}

/** "release-mac ends", "release-mac and release-linux end". */
export function whenTheyEnd(names: string[]): string {
  if (names.length === 0) return 'the host task ends';
  return `${andList(names)} ${names.length === 1 ? 'ends' : 'end'}`;
}

/** When the core could not read the host tasks (hostTasks: null). */
export const HOST_TASKS_UNREAD = 'The tasks running on this computer could not be read, so one may be running';

/** What a wait waits for: "release-mac ends", or, while the tasks could not be read, until they can be and have ended. */
export function whenWaitEnds(names: string[], unknown: boolean): string {
  return unknown ? 'the tasks running on this computer can be read and have ended' : whenTheyEnd(names);
}

/** The task names for a log line: "release-mac, release-linux", "could not be read" or "none listed now". */
export function hostTasksLogText(tasks: HostTask[] | null): string {
  if (tasks === null) return 'the host tasks could not be read';
  return hostTaskNames(tasks).join(', ') || 'none listed now';
}

/** How many program requests a team may have waiting for the person at once (the core's limit). */
export const MAX_WAITING_ASKS = 10;
