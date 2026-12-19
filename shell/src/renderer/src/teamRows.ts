import type { TeamSummary } from '../../shared/coreTypes';

/**
 * A team row as a screen reads it: `id` is the team's uid. The core names a team by its uid (teams.list sends `uid` and
 * no `id`; app.overview sends both, equal), so a screen that reads `id` gets the uid from either answer.
 */
export function withTeamId<T extends Pick<TeamSummary, 'id' | 'uid'>>(rows: readonly T[]): T[] {
  return rows.map((r) => (r.uid && r.id !== r.uid ? { ...r, id: r.uid } : r));
}
