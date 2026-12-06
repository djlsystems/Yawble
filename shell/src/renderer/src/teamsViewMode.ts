import { ref } from 'vue';

/**
 * How the Teams page shows the teams: 'tiles' (the grid of team tiles, the default) or 'details' (one table row per
 * team, with checkboxes). Same pattern as teamTileSize.ts: a reactive shared value, saved when the person switches (a
 * blocked storage just means the default next time), and read again each time the list is shown (syncTeamsViewMode),
 * so a reload and a return to the page show the view last chosen.
 *
 * Only this window's localStorage keeps it: the core has no method to keep it on the computer yet (teamTileSize.ts uses
 * app.teamTiles for that), so the cloud's remote view, whose opaque frame keeps no localStorage, starts on Tiles.
 */
export type TeamsViewMode = 'tiles' | 'details';
export const TEAMS_VIEW_DEFAULT: TeamsViewMode = 'tiles';
const KEY = 'yawble.teamsView';

const isMode = (v: unknown): v is TeamsViewMode => v === 'tiles' || v === 'details';

/** The view this window's localStorage keeps; the default when none (or the storage is refused). */
function load(): TeamsViewMode {
  try {
    const v = localStorage.getItem(KEY);
    if (isMode(v)) return v;
  } catch { /* none */ }
  return TEAMS_VIEW_DEFAULT;
}

export const teamsViewMode = ref<TeamsViewMode>(load());

/** Shows the view and keeps it. */
export function setTeamsViewMode(mode: TeamsViewMode): void {
  if (!isMode(mode)) return;
  teamsViewMode.value = mode;
  try {
    if (mode === TEAMS_VIEW_DEFAULT) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, mode);
  } catch { /* not kept */ }
}

/** Reads the kept view again (the Teams list calls it each time it is shown; tests use it to show it survives a remount). */
export function syncTeamsViewMode(): void { teamsViewMode.value = load(); }
