import { ref } from 'vue';
import type { YawbleApi } from '../../shared/ipc';

/**
 * How a team's members table is sorted: a column (name, role, report, agent, status or activity, the table's own
 * column keys) and a direction (asc or desc), or null when none is chosen (the members in the order given, the
 * default). One setting for every team. Same pattern as teamsSort.ts: a reactive shared value, kept on the computer
 * (app.membersSort / app.setMembersSort) when the person sorts, and read again each time a team page is shown
 * (syncMembersSort). The tiles do not follow it.
 *
 * The computer is what counts: the cloud's remote view runs these screens in a sandboxed frame with an opaque origin,
 * where localStorage throws or is gone on the next load. localStorage stays as this window's quick first guess until
 * the computer answers. A failed read or change (an older core without the method, a Visitor's refused change) keeps
 * the sort shown, with no error.
 */
export type MembersSortKey = 'name' | 'role' | 'report' | 'agent' | 'status' | 'activity';
export type MembersSort = { key: MembersSortKey; dir: 'asc' | 'desc' } | null;
export const MEMBERS_SORT_DEFAULT: MembersSort = null;
export const MEMBERS_SORT_KEYS: readonly MembersSortKey[] = ['name', 'role', 'report', 'agent', 'status', 'activity'];
const KEY = 'yawble.membersSort';

const isObject = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null && !Array.isArray(v);

const isKey = (v: unknown): v is MembersSortKey => MEMBERS_SORT_KEYS.some((k) => k === v);

/** Whether v is a sort this page keeps: null, or exactly { key, dir } with a known column and asc or desc. */
export function isMembersSort(v: unknown): v is MembersSort {
  if (v === null) return true;
  if (!isObject(v)) return false;
  return isKey(v.key) && (v.dir === 'asc' || v.dir === 'desc');
}

/** A copy holding only key and dir, so what is shown, kept and sent never carries anything else. */
const copy = (s: MembersSort): MembersSort => (s === null ? null : { key: s.key, dir: s.dir });

/** The sort this window's localStorage keeps; the default when none, unreadable or refused. */
function load(): MembersSort {
  try {
    const text = localStorage.getItem(KEY);
    if (text !== null) {
      const v: unknown = JSON.parse(text);
      if (isMembersSort(v)) return copy(v);
    }
  } catch { /* none */ }
  return MEMBERS_SORT_DEFAULT;
}
function keepHere(sort: MembersSort): void {
  try {
    if (sort === null) localStorage.removeItem(KEY);
    else localStorage.setItem(KEY, JSON.stringify(sort));
  } catch { /* not kept here */ }
}

export const membersSort = ref<MembersSort>(load());

/** The core the sort is kept on (set by syncMembersSort); null until a team page has one. */
type Core = Pick<YawbleApi, 'call'>;
/** app.membersSort is named beside app.teamsSort; the call is cast here so this file does not edit the method list. */
type SortCall = (method: string, params?: { sort: MembersSort }) => Promise<{ sort?: unknown } | undefined>;
let core: Core | null = null;
/** Counts the person's changes, so a read of the computer that started before one never undoes it. */
let changes = 0;

/** Shows the sort (null: none, the order given) and keeps it, on the computer and in this window. */
export function setMembersSort(sort: MembersSort): void {
  if (!isMembersSort(sort)) return;
  const s = copy(sort);
  membersSort.value = s;
  changes++;
  keepHere(s);
  if (!core) return;
  try { void (core.call as SortCall)('app.setMembersSort', { sort: s }).catch(() => { /* not kept on the computer */ }); }
  catch { /* not kept on the computer */ }
}

/**
 * Reads the sort the computer keeps and shows it (a team page calls it each time it is shown), and remembers the
 * core for keeping later changes there. A failed read, or an answer that is not a sort, keeps the sort shown.
 */
export async function syncMembersSort(api: Core): Promise<void> {
  core = api;
  const before = changes;
  let answer: unknown;
  try { answer = await (api.call as SortCall)('app.membersSort'); } catch { return; }
  if (changes !== before || core !== api) return;
  if (!isObject(answer) || !('sort' in answer)) return;
  const sort = answer.sort;
  if (!isMembersSort(sort)) return;
  membersSort.value = copy(sort);
  keepHere(sort);
}

/** Re-reads this window's kept sort and forgets the core (tests: a fresh start of the page). */
export function reloadMembersSort(): void { core = null; changes = 0; membersSort.value = load(); }
