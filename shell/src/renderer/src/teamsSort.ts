import { ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';
import type { TeamsSort, TeamsSortKey } from '../../shared/coreTypes';

/**
 * How the Teams page's table is sorted: a column (name, state, running, queued or last, the table's own column keys)
 * and a direction (asc or desc), or null when none is chosen (the teams in the order given, the default). Same pattern
 * as teamsViewMode.ts: a reactive shared value, kept on the computer (the core's app.teamsSort / app.setTeamsSort)
 * when the person sorts, and read again each time the list is shown (syncTeamsSort), so a reload, a return to the
 * page and every remote view show the sort last chosen.
 *
 * The computer is what counts: the cloud's remote view runs these screens in a sandboxed frame with an opaque origin,
 * where localStorage throws or is gone on the next load. localStorage stays as this window's quick first guess until
 * the computer answers. A failed read or change (an older core without the method, a Visitor's refused change) keeps
 * the sort shown, with no error.
 */
export type { TeamsSort, TeamsSortKey };
export const TEAMS_SORT_DEFAULT: TeamsSort = null;
export const TEAMS_SORT_KEYS: readonly TeamsSortKey[] = ['name', 'state', 'running', 'queued', 'last'];
const KEY = 'yawble.teamsSort';

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

/** Whether v is a sort the core keeps: null, or exactly { key, dir } with a known column and asc or desc. */
export function isTeamsSort(v: unknown): v is TeamsSort {
  if (v === null) return true;
  if (!isObject(v)) return false;
  return (TEAMS_SORT_KEYS as readonly unknown[]).includes(v.key) && (v.dir === 'asc' || v.dir === 'desc');
}

/** A copy holding only key and dir, so what is shown, kept and sent never carries anything else. */
const copy = (s: TeamsSort): TeamsSort => (s === null ? null : { key: s.key, dir: s.dir });

/** The sort this window's localStorage keeps; the default when none, unreadable or refused. */
function load(): TeamsSort {
  try {
    const text = localStorage.getItem(KEY);
    if (text !== null) {
      const v: unknown = JSON.parse(text);
      if (isTeamsSort(v)) return copy(v);
    }
  } catch { /* none */ }
  return TEAMS_SORT_DEFAULT;
}
function keepHere(sort: TeamsSort): void {
  try {
    if (sort === null) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, JSON.stringify(sort));
  } catch { /* not kept here */ }
}

export const teamsSort = ref<TeamsSort>(load());

/** The core the sort is kept on (set by syncTeamsSort); null until the Teams list has one. */
type Core = Pick<YawbleApi, 'call'>;
let core: Core | null = null;
/** Counts the person's changes, so a read of the computer that started before one never undoes it. */
let changes = 0;

/** Shows the sort (null: none, the order given) and keeps it, on the computer and in this window. */
export function setTeamsSort(sort: TeamsSort): void {
  if (!isTeamsSort(sort)) return;
  const s = copy(sort);
  teamsSort.value = s;
  changes++;
  keepHere(s);
  if (!core) return;
  try { void core.call('app.setTeamsSort', { sort: s }).catch(() => { /* not kept on the computer */ }); }
  catch { /* not kept on the computer */ }
}

/**
 * Reads the sort the computer keeps and shows it (the Teams list calls it each time it is shown), and remembers the
 * core for keeping later changes there. A failed read, or an answer that is not a sort, keeps the sort shown.
 */
export async function syncTeamsSort(api: Core): Promise<void> {
  core = api;
  const before = changes;
  let answer: unknown;
  try { answer = await api.call('app.teamsSort'); } catch { return; }
  if (changes !== before || core !== api) return;
  if (!isObject(answer) || !('sort' in answer)) return;
  const sort = answer.sort;
  if (!isTeamsSort(sort)) return;
  teamsSort.value = copy(sort);
  keepHere(sort);
}

/** Re-reads this window's kept sort and forgets the core (tests: a fresh start of the page). */
export function reloadTeamsSort(): void { core = null; changes = 0; teamsSort.value = load(); }
