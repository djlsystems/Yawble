import type { TeamSummary } from '../../shared/coreTypes';
import { teamState, type TeamState } from './teamState';
import type { TeamsSort, TeamsSortKey } from './teamsSort';

/**
 * The order the Teams page shows its teams in, the same in Details (the table's rows) and Tiles (the grid and the
 * archived tiles): the kept sort (teamsSort.ts) applied with one comparer per column. No sort = the order given.
 */

/** When the team last did something; null when the core does not say (TeamSummary has no such field yet). */
export function lastActivity(t: TeamSummary): string | null {
  if (!('lastActivityAt' in t)) return null;
  const v = t.lastActivityAt;
  return typeof v === 'string' && v ? v : null;
}

/** The states in the order the state chip ranks them: the busiest first. */
const stateRank: Record<TeamState, number> = { running: 0, waiting: 1, paused: 2, queued: 3, idle: 4 };

/** Ascending comparers, one per sortable column. */
export const teamsCompare: Record<TeamsSortKey, (a: TeamSummary, b: TeamSummary) => number> = {
  name: (a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: 'base', numeric: true }),
  state: (a, b) => stateRank[teamState(a)] - stateRank[teamState(b)],
  running: (a, b) => a.running - b.running,
  queued: (a, b) => a.queued - b.queued,
  // A team with no last activity sorts as the oldest.
  last: (a, b) => (Date.parse(lastActivity(a) ?? '') || 0) - (Date.parse(lastActivity(b) ?? '') || 0),
};

/**
 * The teams in the sort's order: the given array itself when no sort is chosen; otherwise a sorted copy, where the
 * name breaks ties of the other columns and the whole order (ties included) reverses for desc.
 */
export function orderTeams(teams: TeamSummary[], sort: TeamsSort): TeamSummary[] {
  if (!sort) return teams;
  const by = teamsCompare[sort.key];
  if (!by) return teams;
  const sign = sort.dir === 'desc' ? -1 : 1;
  return [...teams].sort((a, b) => sign * (by(a, b) || (sort.key === 'name' ? 0 : teamsCompare.name(a, b))));
}

/** The sort after a click on a column's header: that column ascending, or the other direction when it is already the sort. */
export function nextTeamsSort(current: TeamsSort, key: TeamsSortKey): TeamsSort {
  return current?.key === key ? { key, dir: current.dir === 'asc' ? 'desc' : 'asc' } : { key, dir: 'asc' };
}
