/**
 * Archived teams are put away: the sidebar, the Teams grid and the Monitor show only the teams this keeps (a paused
 * team still shows). The overview's `archived` flag says which; an older core without it archives none.
 */
export function isArchived(team: { archived?: boolean }): boolean {
  return team.archived === true;
}

/** The teams that are not archived, in their order. */
export function unarchivedTeams<T extends { archived?: boolean }>(teams: readonly T[]): T[] {
  return teams.filter((t) => !isArchived(t));
}

/** The archived teams, in their order (the "Show archived" lists). */
export function archivedTeams<T extends { archived?: boolean }>(teams: readonly T[]): T[] {
  return teams.filter(isArchived);
}
