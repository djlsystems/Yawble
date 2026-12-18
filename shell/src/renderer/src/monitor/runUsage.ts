import type { TeamUid } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { createPoll, type Poll } from '../usePoll';

/**
 * What each running member's run holds on this computer (runs.processes): how many processes and how much memory,
 * read every few seconds while the Monitor is open and on screen and someone is running, formatted for the wall.
 */

/**
 * One run in the runs.processes answer. `teamId` is the team's uid, or '' for a run that is not a team's (the core sends
 * null). The core names a run "ENG-R12": a run id that is not a number, or a run sent without one (null), is keyed by its
 * team and member ("team/member"), which is unique per running member.
 */
export interface RunUsage {
  teamId: TeamUid; team: string; member: string; runId: number | string; processes: number; memoryMb: number;
}

/** How often the Monitor reads the runs' processes while it shows. */
export const RunUsagePollMs = 5000;
/** A run at or over this much memory is marked heavy. */
export const HeavyMemoryMb = 2048;
/** The most runs listed on the wall; the rest are counted as "+N more". */
export const RunUsageShown = 6;

/** What the poll reads with: the window's api (only its call is used). */
export type RunProcessesApi = Pick<YawbleApi, 'call'>;

/** One runs.processes read. Its answer is still checked by readRunProcesses (an older core may not answer it). */
export async function callRunProcesses(api: RunProcessesApi): Promise<unknown> {
  return await api.call('runs.processes');
}

const isObj = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null;
const count = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) && v >= 0 ? v : null);

/** The runs in a runs.processes answer, each checked; null when the answer is not one (an older core, a bad answer). */
export function readRunProcesses(raw: unknown): RunUsage[] | null {
  if (!isObj(raw) || !Array.isArray(raw.runs)) return null;
  const out: RunUsage[] = [];
  for (const r of raw.runs) {
    if (!isObj(r)) continue;
    const processes = count(r.processes);
    const memoryMb = count(r.memoryMb);
    if (typeof r.team !== 'string' || typeof r.member !== 'string' || processes === null || memoryMb === null) continue;
    out.push({
      teamId: typeof r.teamId === 'string' ? r.teamId : '', team: r.team, member: r.member,
      runId: typeof r.runId === 'number' && Number.isFinite(r.runId) ? r.runId : `${r.team}/${r.member}`,
      processes: Math.round(processes), memoryMb,
    });
  }
  return out;
}

/** Memory for a person: "640 MB" under 1 GB, "1.2 GB" from there (one decimal, "12 GB" from 10 GB). */
export function formatMemory(mb: number): string {
  if (!Number.isFinite(mb) || mb < 0) return '0 MB';
  if (mb < 1024) return `${Math.round(mb)} MB`;
  const gb = mb / 1024;
  return gb >= 10 ? `${Math.round(gb)} GB` : `${(Math.round(gb * 10) / 10).toFixed(1)} GB`;
}

/** "7 processes · 1.2 GB" (one process: "1 process"). */
export function usageLine(u: Pick<RunUsage, 'processes' | 'memoryMb'>): string {
  return `${u.processes} process${u.processes === 1 ? '' : 'es'} · ${formatMemory(u.memoryMb)}`;
}

/** The key a run is found by from the wall (team and member, case not counted). */
export const usageKey = (team: string, member: string) => `${team.toLowerCase()}\n${member.toLowerCase()}`;

/** The heavy runs: each at or over HeavyMemoryMb, and, when several run, the one holding the most memory. */
export function heavyRuns(runs: readonly RunUsage[]): Set<RunUsage['runId']> {
  const heavy = new Set(runs.filter((r) => r.memoryMb >= HeavyMemoryMb).map((r) => r.runId));
  if (runs.length > 1) {
    const top = runs.reduce((a, b) => (b.memoryMb > a.memoryMb ? b : a));
    if (top.memoryMb > 0 && runs.filter((r) => r.memoryMb === top.memoryMb).length === 1) heavy.add(top.runId);
  }
  return heavy;
}

/** The runs as the wall lists them: most memory first. */
export const byMemory = (runs: readonly RunUsage[]) => [...runs].sort((a, b) => b.memoryMb - a.memoryMb || a.member.localeCompare(b.member));

/**
 * The poll: reads runs.processes every intervalMs while `active()` (someone runs) and the page shows (createPoll stops
 * its timer while the page is hidden), handing each answer to `show`. With nobody running it reads nothing and shows
 * none. A failed read keeps the last values for one cycle; a second in a row hides them. The caller stops it on unmount.
 */
export function createRunUsagePoll(api: RunProcessesApi, show: (runs: RunUsage[]) => void, active: () => boolean, intervalMs = RunUsagePollMs): Poll {
  let failed = 0;
  let shown = false;
  const set = (runs: RunUsage[]) => {
    if (!runs.length && !shown) return;
    shown = runs.length > 0;
    show(runs);
  };
  const read = async () => {
    if (!active()) { failed = 0; set([]); return; }
    let runs: RunUsage[] | null;
    try { runs = readRunProcesses(await callRunProcesses(api)); } catch { runs = null; }
    if (runs) { failed = 0; set(runs); return; }
    failed++;
    if (failed >= 2) set([]);
  };
  // Always "ok": a failed read is handled here (one cycle kept, then hidden), not by the poll's back-off.
  return createPoll(async () => { await read(); return true; }, intervalMs, { immediate: true });
}
