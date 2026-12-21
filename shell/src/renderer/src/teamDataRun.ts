// "Remove unneeded" on Team settings > Data: the temp folders and profiles of every idle member, one member after the other
// (teams.dataCleanup each). The run lives here and not in the tab, so leaving the tab does not stop it and coming back finds it.
import { reactive } from 'vue';
import type { DataCleanupKind, DataMemberRow, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { errorCode, errorText } from './api';
import { cleanupResult, countText, sizeWords, type CleanupOp, type CleanupResult, type CleanupSkipped } from './teamDataCleanup';

/** What it removes. Worktrees can hold uncommitted work, so they are never part of it. */
export const UNNEEDED: readonly DataCleanupKind[] = ['temp', 'profiles'];

export interface TeamRun {
  total: number;
  /** The member being cleaned (null once the run ended), its place in the list from 1, and its clean-up as a row shows it. */
  current: string | null; at: number; op: CleanupOp | null;
  removedBytes: number; removedEntries: number; cleaned: number;
  /** Members left out because they run, and those another clean-up already holds. */
  running: string[]; held: string[];
  failed: { member: string; text: string }[];
  skipped: CleanupSkipped[];
  /** Set when the run ended. */
  result: CleanupResult | null;
}

/** By team: the run going, or the last one until its result was seen. */
export const teamRuns = reactive(new Map<TeamUid, TeamRun>());

/** Whether a run is going in this window, for any team: there is never a second one. */
export const teamRunGoing = (): boolean => [...teamRuns.values()].some((r) => r.result === null);

const positive = (n: number) => (typeof n === 'number' && isFinite(n) && n > 0 ? n : 0);
export const unneededBytes = (m: DataMemberRow): number => positive(m.tempBytes) + positive(m.profileBytes);

const memberCount = (n: number) => `${countText(n)} ${n === 1 ? 'member' : 'members'}`;

/** "TesterWren (3 of 16), 1.2 GB removed so far"; now: what the member being cleaned has lost up to now. */
export function teamRunText(run: TeamRun, now: number): string {
  const bytes = run.removedBytes + now;
  return `${run.current} (${countText(run.at)} of ${countText(run.total)})${bytes > 0 ? `, ${sizeWords(bytes)} removed so far` : ''}`;
}

/** The lines under the result: who was cleaned, who was left out and why. */
export function teamRunNotes(run: TeamRun): string[] {
  return [
    ...(run.cleaned ? [`${memberCount(run.cleaned)} cleaned.`] : []),
    ...(run.running.length ? [`Skipped, running: ${run.running.join(', ')}.`] : []),
    ...(run.held.length ? [`Skipped, already being cleaned: ${run.held.join(', ')}.`] : []),
  ];
}

/** Cleans the members in order. A member that is refused or fails is noted and the run goes on. False: a run is going already. */
export async function runTeamCleanup(api: YawbleApi, teamId: TeamUid, members: readonly string[], running: readonly string[]): Promise<boolean> {
  if (teamRunGoing() || !members.length) return false;
  teamRuns.set(teamId, {
    total: members.length, current: null, at: 0, op: null, removedBytes: 0, removedEntries: 0, cleaned: 0,
    running: [...running], held: [], failed: [], skipped: [], result: null,
  });
  const run = teamRuns.get(teamId)!;
  for (const member of members) {
    run.op = { kinds: [...UNNEEDED], startedAt: new Date().toISOString() };
    run.at++;
    run.current = member;
    try {
      const r = await api.call('teams.dataCleanup', { teamId, member, kinds: [...UNNEEDED] });
      run.cleaned++;
      run.removedBytes += r.removedBytes;
      run.removedEntries += r.removedEntries;
      if (Array.isArray(r.skipped)) run.skipped.push(...r.skipped);
    } catch (e) {
      const code = errorCode(e);
      if (code === 'busy') run.running.push(member);
      else if (code === 'cleanup_running') run.held.push(member);
      else run.failed.push({ member, text: errorText(e) });
    }
  }
  run.result = run.cleaned ? cleanupResult(run) : { text: 'No member was cleaned', refused: false, skipped: [], all: false };
  run.op = null;
  run.current = null;
  return true;
}
