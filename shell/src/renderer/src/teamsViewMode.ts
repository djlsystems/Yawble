import { ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { TeamsView } from '../../shared/methods';

/**
 * How the Teams page shows the teams: 'tiles' (the grid of team tiles, the default) or 'details' (one table row per
 * team, with checkboxes). Same pattern as teamTileSize.ts: a reactive shared value, kept on the computer (the core's
 * app.teamsView / app.setTeamsView) when the person switches, and read again each time the list is shown
 * (syncTeamsViewMode), so a reload, a return to the page and every remote view show the view last chosen.
 *
 * The computer is what counts: the cloud's remote view runs these screens in a sandboxed frame with an opaque origin,
 * where localStorage throws or is gone on the next load. localStorage stays as this window's quick first guess until
 * the computer answers. A failed read or change (an older core without the method, a Visitor's refused change) keeps
 * the view shown, with no error.
 */
export type TeamsViewMode = TeamsView;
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
function keepHere(mode: TeamsViewMode): void {
  try {
    if (mode === TEAMS_VIEW_DEFAULT) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, mode);
  } catch { /* not kept here */ }
}

export const teamsViewMode = ref<TeamsViewMode>(load());

/** The core the view is kept on (set by syncTeamsViewMode); null until the Teams list has one. */
type Core = Pick<YawbleApi, 'call'>;
let core: Core | null = null;
/** Counts the person's switches, so a read of the computer that started before one never undoes it. */
let changes = 0;

/** Shows the view and keeps it, on the computer and in this window. */
export function setTeamsViewMode(mode: TeamsViewMode): void {
  if (!isMode(mode)) return;
  teamsViewMode.value = mode;
  changes++;
  keepHere(mode);
  if (!core) return;
  try { void core.call('app.setTeamsView', { view: mode }).catch(() => { /* not kept on the computer */ }); }
  catch { /* not kept on the computer */ }
}

/**
 * Reads the view the computer keeps and shows it (the Teams list calls it each time it is shown), and remembers the
 * core for keeping later switches there. A failed read, or an answer that is not a view, keeps the view shown.
 */
export async function syncTeamsViewMode(api: Core): Promise<void> {
  core = api;
  const before = changes;
  let view: unknown;
  try { view = (await api.call('app.teamsView'))?.view; } catch { return; }
  if (changes !== before || core !== api) return;
  if (!isMode(view)) return;
  teamsViewMode.value = view;
  keepHere(view);
}

/** Re-reads this window's kept view and forgets the core (tests: a fresh start of the page). */
export function reloadTeamsViewMode(): void { core = null; changes = 0; teamsViewMode.value = load(); }
