import type { TeamSummary } from '../../shared/coreTypes';
import { WaitingLabel } from './reportFormat';
import { hostCounts } from './hostRuns';

/**
 * What a team is doing, for its card and its sidebar dot. One order everywhere: running > waiting > paused > queued > idle.
 * Waiting is a member with an open needs_decision (the core's TeamSummary.waiting; an older core leaves it out: 0).
 */
/** A team's size in words: its agents, and its scripts when it has any (a script is a member, not an agent). */
export function memberCounts(t: Pick<TeamSummary, 'members' | 'scripts'>): string {
  const scripts = t.scripts ?? 0;
  return `${t.members} ${memberNoun('agent', t.members)}${scripts ? ` · ${scripts} ${memberNoun('script', scripts)}` : ''}`;
}

/** The word after a count of agents or scripts: "agent" for one, "agents" for any other number. */
export function memberNoun(kind: 'agent' | 'script', count: number): string {
  return count === 1 ? kind : `${kind}s`;
}

export type TeamState = 'running' | 'waiting' | 'queued' | 'paused' | 'idle';

/** A host run running counts as running, and one queued as queued, even with no agent running (an older core: none). */
export type TeamStateInput = Pick<TeamSummary, 'running' | 'queued' | 'paused' | 'waiting'> & Partial<Pick<TeamSummary, 'hostRunning' | 'hostQueued'>>;

export function teamState(t: TeamStateInput): TeamState {
  const host = hostCounts(t);
  if (t.running > 0 || host.running > 0) return 'running';
  if ((t.waiting ?? 0) > 0) return 'waiting';
  if (t.paused) return 'paused';
  if (t.queued > 0 || host.queued > 0) return 'queued';
  return 'idle';
}

export const teamStateLabel: Record<TeamState, string> = {
  running: 'Running', waiting: WaitingLabel, queued: 'Queued', paused: 'Paused', idle: 'Idle',
};
