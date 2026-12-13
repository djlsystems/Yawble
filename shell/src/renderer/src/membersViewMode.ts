import { ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';

/**
 * How a team's page shows its members: 'tiles' (the grid of member tiles, the default) or 'details' (one table row
 * per member, with checkboxes). One setting for every team. Same pattern as teamsViewMode.ts: a reactive shared
 * value, kept on the computer (app.membersView / app.setMembersView) when the person switches, and read again each
 * time a team page is shown (syncMembersViewMode), so a reload, a return to the page and every remote view show the
 * view last chosen.
 *
 * The computer is what counts: the cloud's remote view runs these screens in a sandboxed frame with an opaque origin,
 * where localStorage throws or is gone on the next load. localStorage stays as this window's quick first guess until
 * the computer answers. A failed read or change (an older core without the method, a Visitor's refused change) keeps
 * the view shown, with no error.
 */
export type MembersViewMode = 'tiles' | 'details';
export const MEMBERS_VIEW_DEFAULT: MembersViewMode = 'tiles';
const KEY = 'yawble.membersView';

const isMode = (v: unknown): v is MembersViewMode => v === 'tiles' || v === 'details';

/** The view this window's localStorage keeps; the default when none (or the storage is refused). */
function load(): MembersViewMode {
  try {
    const v = localStorage.getItem(KEY);
    if (isMode(v)) return v;
  } catch { /* none */ }
  return MEMBERS_VIEW_DEFAULT;
}
function keepHere(mode: MembersViewMode): void {
  try {
    if (mode === MEMBERS_VIEW_DEFAULT) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, mode);
  } catch { /* not kept here */ }
}

export const membersViewMode = ref<MembersViewMode>(load());

/** The core the view is kept on (set by syncMembersViewMode); null until a team page has one. */
type Core = Pick<YawbleApi, 'call'>;
/** app.membersView is named beside app.teamsView; the call is cast here so this file does not edit the method list. */
type ViewCall = (method: string, params?: { view: MembersViewMode }) => Promise<{ view?: unknown } | undefined>;
let core: Core | null = null;
/** Counts the person's switches, so a read of the computer that started before one never undoes it. */
let changes = 0;

/** Shows the view and keeps it, on the computer and in this window. */
export function setMembersViewMode(mode: MembersViewMode): void {
  if (!isMode(mode)) return;
  membersViewMode.value = mode;
  changes++;
  keepHere(mode);
  if (!core) return;
  try { void (core.call as ViewCall)('app.setMembersView', { view: mode }).catch(() => { /* not kept on the computer */ }); }
  catch { /* not kept on the computer */ }
}

/**
 * Reads the view the computer keeps and shows it (a team page calls it each time it is shown), and remembers the
 * core for keeping later switches there. A failed read, or an answer that is not a view, keeps the view shown.
 */
export async function syncMembersViewMode(api: Core): Promise<void> {
  core = api;
  const before = changes;
  let view: unknown;
  try { view = (await (api.call as ViewCall)('app.membersView'))?.view; } catch { return; }
  if (changes !== before || core !== api) return;
  if (!isMode(view)) return;
  membersViewMode.value = view;
  keepHere(view);
}

/** Re-reads this window's kept view and forgets the core (tests: a fresh start of the page). */
export function reloadMembersViewMode(): void { core = null; changes = 0; membersViewMode.value = load(); }
