import type { TeamSummary } from '../../shared/coreTypes';
import { WaitingLabel } from './reportFormat';

/**
 * What a team is doing, for its card and its sidebar dot. One order everywhere: running > waiting > paused > queued > idle.
 * Waiting is a member with an open needs_decision (the core's TeamSummary.waiting; an older core leaves it out: 0).
 */
/** A team's size in words: its agents, and its scripts when it has any (a script is a member, not an agent). */
export function memberCounts(t: Pick<TeamSummary, 'members' | 'scripts'>): string {
  const scripts = t.scripts ?? 0;
  return `${t.members} agents${scripts ? ` · ${scripts} script${scripts === 1 ? '' : 's'}` : ''}`;
}

export type TeamState = 'running' | 'waiting' | 'queued' | 'paused' | 'idle';

export function teamState(t: Pick<TeamSummary, 'running' | 'queued' | 'paused' | 'waiting'>): TeamState {
  if (t.running > 0) return 'running';
  if ((t.waiting ?? 0) > 0) return 'waiting';
  if (t.paused) return 'paused';
  if (t.queued > 0) return 'queued';
  return 'idle';
}

export const teamStateLabel: Record<TeamState, string> = {
  running: 'Running', waiting: WaitingLabel, queued: 'Queued', paused: 'Paused', idle: 'Idle',
};
