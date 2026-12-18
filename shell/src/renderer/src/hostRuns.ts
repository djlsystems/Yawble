import { ref, shallowRef } from 'vue';
import type { AgentCard, TeamSummary } from '../../shared/coreTypes';
import { coveredWords, elapsedWords, hostRunIdOf, isCovered, runLabel, sameRun, type HostRunId, type HostTask } from '../../shared/hostTasks';
import { requesterName } from './requester';

// The host runs going now (programs a team runs on this computer, running or queued), as every screen shows them: the
// team header's counts, the sidebar's busy dot, the Monitor, the Board, a member waiting on its run, and the one live
// view a click on a run opens. App.vue reads app.overview and puts its hostTasks here; the screens only read.

/** The host runs of every team: running first (oldest start first), then queued in queue order (the core's order). */
export const hostRunsNow = shallowRef<HostTask[]>([]);

/**
 * Puts a fresh overview's runs in. null (the core could not read them) keeps what shows: a run may still be going, and
 * the next read says. The same list again changes nothing (no redraw).
 */
export function setHostRuns(list: HostTask[] | null): void {
  if (list === null) return;
  if (JSON.stringify(list) === JSON.stringify(hostRunsNow.value)) return;
  hostRunsNow.value = list;
}

/** A team's runs, in the overview's order. */
export function teamHostRuns(runs: readonly HostTask[], teamId: string | number | null | undefined): HostTask[] {
  return teamId == null || teamId === '' ? [] : runs.filter((r) => r.teamId != null && String(r.teamId) === String(teamId));
}

/** The run whose live view is open (one at a time, over any page), or null. */
export const openRunId = ref<HostRunId | null>(null);
/** Opens a run's live view; a run without a number (an older core) has none to open. */
export function openHostRun(runId: HostRunId | null | undefined): void {
  const id = hostRunIdOf(runId);
  if (id !== null) openRunId.value = id;
}

/** Who asked for a run, as a person reads it. */
export function askerOf(t: Pick<HostTask, 'member' | 'requestedBy'>): string {
  return t.member ?? (t.requestedBy ? requesterName(t.requestedBy) : 'you');
}

/**
 * Everyone who asked for a run: its own requester, then the requester of each request folded into it (the covered
 * entries of the same list), each name once, in the list's order.
 */
export function askersOf(run: HostTask, all: readonly HostTask[]): string[] {
  const names = [askerOf(run)];
  if (run.runId === null) return names;
  for (const o of all) if (o !== run && o.coveredBy && sameRun(o.coveredBy.runId, run.runId)) {
    const n = askerOf(o);
    if (!names.includes(n)) names.push(n);
  }
  return names;
}

/** How many runs there are: a request folded into another run is not one. */
export const runsOnly = (all: readonly HostTask[]): HostTask[] => all.filter((t) => !isCovered(t));
export function closeHostRun(): void { openRunId.value = null; }

/** How many host runs a team has running and queued (an older core sends neither: 0). */
export function hostCounts(t: Partial<Pick<TeamSummary, 'hostRunning' | 'hostQueued'>>): { running: number; queued: number } {
  const n = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) && v > 0 ? Math.floor(v) : 0);
  return { running: n(t.hostRunning), queued: n(t.hostQueued) };
}
/** A team with a host run running or queued is busy, even with no agent running. */
export function hostBusy(t: Partial<Pick<TeamSummary, 'hostRunning' | 'hostQueued'>>): boolean {
  const c = hostCounts(t);
  return c.running + c.queued > 0;
}

const runs = (n: number) => `${n} host run${n === 1 ? '' : 's'}`;
/**
 * The team header's chips beside the agents' counts: "1 host run" and "1 queued"; with none running, "1 host run
 * queued" (a bare "1 queued" would read as the agents' queue). [] for none.
 */
export function hostCountChips(t: Partial<Pick<TeamSummary, 'hostRunning' | 'hostQueued'>>): { kind: 'running' | 'queued'; text: string }[] {
  const { running, queued } = hostCounts(t);
  const out: { kind: 'running' | 'queued'; text: string }[] = [];
  if (running) out.push({ kind: 'running', text: runs(running) });
  if (queued) out.push({ kind: 'queued', text: running ? `${queued} queued` : `${runs(queued)} queued` });
  return out;
}

/**
 * One run as a chip: "Run 59 · test-ref · 6m"; queued: "Run 60 · build · queued behind run 59"; folded into another run:
 * "Run 61 · build · covered by run 59". `withTeam` (a page of every team): "Run 59 · Yawble Ops · test-ref · 6m".
 */
export function hostRunChip(t: HostTask, now: number, withTeam = false): string {
  const head = t.runId !== null ? `Run ${runLabel(t.runId)}` : 'A run';
  let where: string;
  if (t.coveredBy) where = `covered by ${runLabel(t.coveredBy.runId)}`;
  else if (t.state === 'queued') where = t.waitsFor ? `queued behind ${runLabel(t.waitsFor)}` : 'queued';
  else where = elapsedWords(t.startedAt, now) || 'running';
  return [head, withTeam ? t.team : null, t.task, where].filter((x): x is string => !!x).join(' · ');
}

/** The chip's title: who asked, in which deliverable, its values, and what a click does. */
export function hostRunTitle(t: HostTask): string {
  const values = t.values ? Object.entries(t.values).map(([k, v]) => `${k} ${v}`).join(', ') : '';
  const who = t.member ?? (t.requestedBy ? requesterName(t.requestedBy) : 'you');
  const parts = [
    `Run ${t.runId !== null ? runLabel(t.runId) : 'a run'} (${t.task}${values ? `, ${values}` : ''})`,
    t.team ? `of ${t.team}` : null,
    `asked by ${who}`,
    t.deliverable ? `in deliverable ${t.deliverable}` : null,
  ].filter((x): x is string => !!x);
  if (t.coveredBy) return `${parts.join(', ')}, ${coveredWords(t.coveredBy)}: it gets that run's result. Click to see it.`;
  return `${parts.join(', ')}. Click to see its log live.`;
}

export type HostRunWait = NonNullable<AgentCard['waitingOnHostRun']>;

/** A member's state word in place of Idle while it waits on its host run. */
export const HostWaitLabel = 'Waiting on a host run';

/** The run a member waits on, while it does not run itself; null otherwise (or an older core). */
export function hostWaitOf(card: Pick<AgentCard, 'state' | 'waitingOnHostRun'>): HostRunWait | null {
  const w = card.waitingOnHostRun;
  if (!w || card.state === 'running' || hostRunIdOf(w.runId) === null || typeof w.task !== 'string') return null;
  return w;
}

/** "waiting on host run 59 (test-ref, 6m)"; queued: "waiting on host run 60 (build, queued)". */
export function hostWaitLine(w: HostRunWait, now: number): string {
  const how = w.state === 'queued' ? 'queued' : elapsedWords(w.startedAt, now);
  return `waiting on host run ${runLabel(w.runId)} (${w.task}${how ? `, ${how}` : ''})`;
}
