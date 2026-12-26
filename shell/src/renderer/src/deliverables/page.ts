import { shallowRef } from 'vue';
import {
  DELIVERABLES_LIST, type ItemTime, type DeliverableItem, type DeliverableRow,
  type DeliverableRowStatus, type DeliverablesListParams,
} from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { deliverableSearchTerms } from '../../../shared/deliverableLabel';
import type { Ident, TeamUid } from '../../../shared/coreTypes';
import { displayName } from '../faces/faces';
import { categoryLabel, categoryVar, shares } from '../timeline/time';
import { capitalized, holdText, waitSays } from '../waiting';

// The Deliverables page's pure parts - the status looks, the text filter and its highlight, the default order and the
// column sorts, the time bar, the filters in the hash and in the window's memory, the sort in localStorage, and the
// requests other screens make to open the page (or the Backlog at an item). The core (deliverables.list / deliverables.get,
// its contract in the team's documents) does the reading; nothing here calls it.

// ---- the Status column ----
export interface StatusLook { status: DeliverableRowStatus; label: string; icon: string; tone: string; open: boolean }
/** Each state's mark on a 16-unit box (drawn with a round stroke), its word and its colour token. */
export const StatusLooks: Record<DeliverableRowStatus, StatusLook> = {
  running: { status: 'running', label: 'Running', icon: 'M6 4.6v6.8l5.4-3.4Z', tone: 'var(--state-running)', open: true },
  'needs-you': { status: 'needs-you', label: 'Needs you', icon: 'M6.2 6.2a1.8 1.8 0 1 1 2.6 1.6c-.6.3-.8.7-.8 1.3 M8 11.3h.01 M8 2.4a5.6 5.6 0 1 0 .01 0', tone: 'var(--state-decision)', open: true },
  waiting: { status: 'waiting', label: 'Waiting', icon: 'M5 2.8h6 M5 13.2h6 M5.6 2.8c0 3 4.8 3 4.8 5.2s-4.8 2.2-4.8 5.2 M10.4 2.8c0 3-4.8 3-4.8 5.2s4.8 2.2 4.8 5.2', tone: 'var(--state-waiting)', open: true },
  idle: { status: 'idle', label: 'Idle', icon: 'M6.4 5v6 M9.6 5v6', tone: 'var(--state-blocked)', open: true },
  stopped: { status: 'stopped', label: 'Stopped', icon: 'M5.4 5.4h5.2v5.2H5.4Z', tone: 'var(--state-stopped)', open: true },
  completed: { status: 'completed', label: 'Completed', icon: 'M4.5 8.5l2.5 2.5 4.5-5', tone: 'var(--ok)', open: false },
  closed: { status: 'closed', label: 'Closed', icon: 'M5.5 5.5l5 5 M10.5 5.5l-5 5', tone: 'var(--state-idle)', open: false },
  expired: { status: 'expired', label: 'Expired', icon: 'M8 3.4a4.6 4.6 0 1 0 .01 0 M8 5.4V8l2 1.2', tone: 'var(--state-idle)', open: false },
};
/** A row's look; a status this build does not know reads as Idle when open, else Closed. */
export function statusLook(w: Pick<DeliverableRow, 'status' | 'state'>): StatusLook {
  return StatusLooks[w.status] ?? (w.state === 'open' ? StatusLooks.idle : StatusLooks.closed);
}
/**
 * The Status filter's choices, in this order and in these words on the cloud's Deliverables tab too (yawble-cloud's
 * dashboard.js STATUSES and statusLabel). All are always offered.
 */
export type StatusChoice = 'working' | 'pending' | 'waiting' | 'completed' | 'closed' | 'expired';
export const StatusChoices: readonly { id: StatusChoice; label: string }[] = [
  { id: 'working', label: 'Being worked' }, { id: 'pending', label: 'Waiting' }, { id: 'waiting', label: 'Waiting, nobody on it' },
  { id: 'completed', label: 'Completed' }, { id: 'closed', label: 'Closed' }, { id: 'expired', label: 'Expired' },
];
/**
 * The choice a row falls under, as the cloud lists it: the core sends a row that needs the person as waiting on a person,
 * also while a run is on it, and an idle or stopped one as worked by nobody; the site puts all three under "nobody on it".
 */
export function statusChoiceOf(w: Pick<DeliverableRow, 'status' | 'state'>): StatusChoice {
  const s = statusLook(w).status;
  return s === 'running' ? 'working' : s === 'waiting' ? 'pending' : s === 'needs-you' || s === 'idle' || s === 'stopped' ? 'waiting' : s;
}
const WaitingFor: Record<string, string> = {
  slot: 'Waiting for a run slot', lease: 'Waiting for the heavy-work lease', wake: 'Waiting for a wake-up',
  // Undelivered work that is in no run queue says what it waits for, in the waiting.ts words.
  held: 'Waiting: team paused', pending: 'Has work waiting',
};
/** waits-for-run: the sender from the row's waiting worker when one names it, else "another member's run". */
function waitsForRunSays(members: DeliverableRow['members'] | undefined): string {
  const sender = (members ?? []).find((m) => m.state === 'waits-for-run' && m.waitsFor?.trim())?.waitsFor?.trim();
  return `Waiting for ${sender ? `${displayName(sender)}'s` : "another member's"} run to end`;
}
/**
 * A waiting row whose deliveries are not in the run queue waits for what its workers wait for ("Waiting: Developer
 * Ada waits for Tester Ben's run to end"), not for a run slot; null when a worker is queued or none says otherwise.
 */
function workersWait(members: DeliverableRow['members'] | undefined): string | null {
  const ws = members ?? [];
  if (!ws.length || ws.some((m) => m.state === 'queued' || m.state === 'running' || m.state === 'lease')) return null;
  return `Waiting: ${ws.map((m) => `${displayName(m.name)} ${waitSays(m.state, m.waitsFor, m.memoryWait, m.kernelMemoryHold)}`).join('; ')}`;
}
/** A row waiting for a slot: "Waiting for memory (…)" or "Held: the kernel paged pool …" when the core says the row's (or a queued worker's) run is held so. */
function slotSays(w: Partial<Pick<DeliverableRow, 'members' | 'memoryWait' | 'kernelMemoryHold'>>): string {
  const held = holdText(w) ?? (w.members ?? []).map((m) => (m.state === 'queued' ? holdText(m) : null)).find((x) => x) ?? null;
  return held ? capitalized(held) : WaitingFor.slot;
}
/** The Status cell's tooltip: what it waits for, or the expiry countdown of an idle one. */
export function statusTip(w: Pick<DeliverableRow, 'status' | 'state' | 'waitingFor' | 'expiresAt' | 'working'> & Partial<Pick<DeliverableRow, 'members' | 'memoryWait' | 'kernelMemoryHold'>>, now = Date.now()): string {
  const look = statusLook(w);
  if (w.status === 'waiting') return (w.waitingFor !== 'lease' && w.waitingFor !== 'wake' ? workersWait(w.members) : null)
    ?? (w.waitingFor === 'waits-for-run' ? waitsForRunSays(w.members)
      : w.waitingFor === 'slot' ? slotSays(w)
        : WaitingFor[w.waitingFor ?? ''] ?? 'Waiting');
  if (w.status === 'idle') {
    if (!w.expiresAt) return 'Open, nobody is working it';
    const left = Date.parse(w.expiresAt) - now;
    return `Open, nobody is working it. Expires ${left > 0 ? `in ${countdown(left)}` : 'soon'} if nothing happens in it`;
  }
  if (w.status === 'needs-you') return w.working ? 'Waits on your answer (a run is on it too)' : 'Waits on your answer';
  if (w.status === 'stopped') return 'You stopped its last run';
  return look.label;
}
/** "2d 4h", "5h 12m", "14m": a countdown for a tooltip. */
export function countdown(ms: number): string {
  const m = Math.max(0, Math.floor(ms / 60_000));
  const d = Math.floor(m / 1440), h = Math.floor((m % 1440) / 60), mm = m % 60;
  if (d) return `${d}d ${h}h`;
  if (h) return `${h}h ${mm}m`;
  return `${mm}m`;
}

// ---- the text filter (the core's rule: every word matches one field) and its highlight ----
export const words = (q: string): string[] => q.trim().toLowerCase().split(/\s+/).filter(Boolean);
function fields(w: DeliverableRow): string[] {
  return [...deliverableSearchTerms(w.id), w.title, w.item?.label ?? '', w.item?.title ?? '', w.team, w.owner ?? '', ...w.members.map((m) => m.name)].map((s) => s.toLowerCase());
}
export function matchesText(w: DeliverableRow, q: string): boolean {
  const ws = words(q);
  if (!ws.length) return true;
  const fs = fields(w);
  return ws.every((x) => fs.some((f) => f.includes(x)));
}
/** A text cut into plain and matched parts for the words of `q` (case-insensitive; overlapping matches merged). */
export function highlight(text: string, q: string): { text: string; hit: boolean }[] {
  const ws = words(q);
  if (!ws.length || !text) return [{ text, hit: false }];
  const low = text.toLowerCase();
  const marks = new Array<boolean>(text.length).fill(false);
  for (const x of ws) for (let i = low.indexOf(x); i >= 0; i = low.indexOf(x, i + 1)) marks.fill(true, i, i + x.length);
  const out: { text: string; hit: boolean }[] = [];
  for (let i = 0; i < text.length; i++) {
    const last = out[out.length - 1];
    if (last && last.hit === marks[i]) last.text += text[i];
    else out.push({ text: text[i], hit: marks[i] });
  }
  return out;
}

// ---- the order ----
export type SortKey = 'default' | 'status' | 'id' | 'title' | 'item' | 'team' | 'elapsed' | 'last';
export interface Sort { key: SortKey; desc: boolean }
const SortKeys: SortKey[] = ['default', 'status', 'id', 'title', 'item', 'team', 'elapsed', 'last'];
/** The status column's order: what wants attention first. */
const StatusRank: Record<DeliverableRowStatus, number> = { 'needs-you': 0, running: 1, waiting: 2, idle: 3, stopped: 4, completed: 5, closed: 6, expired: 7 };
const t = (iso: string | null | undefined) => (iso ? Date.parse(iso) || 0 : 0);
export function elapsedMs(w: Pick<DeliverableRow, 'time'>): number { return w.time?.overallMs ?? 0; }
/** A row's id as a sortable number: "ENG-D12" gives 12 (an older integer id is itself). */
function idOrder(id: Ident): number { return Number(/(\d+)$/.exec(id)?.[1] ?? 0); }
/** The rows in a column's order; `default` is the newest activity first, whatever the status. */
export function sortRows(rows: readonly DeliverableRow[], sort: Sort): DeliverableRow[] {
  const cmp = (a: DeliverableRow, b: DeliverableRow): number => {
    switch (sort.key) {
      case 'default': return t(b.lastAt) - t(a.lastAt) || idOrder(b.id) - idOrder(a.id);
      case 'status': return (StatusRank[a.status] ?? 9) - (StatusRank[b.status] ?? 9);
      case 'id': return idOrder(a.id) - idOrder(b.id);
      case 'title': return a.title.localeCompare(b.title, undefined, { sensitivity: 'base' });
      case 'item': return !a.item || !b.item ? (a.item ? -1 : 0) + (b.item ? 1 : 0) : a.item.label.localeCompare(b.item.label, undefined, { numeric: true });
      case 'team': return a.team.localeCompare(b.team, undefined, { sensitivity: 'base' });
      case 'elapsed': return elapsedMs(a) - elapsedMs(b);
      case 'last': return t(a.lastAt) - t(b.lastAt);
    }
  };
  const sorted = [...rows].sort((a, b) => cmp(a, b) || b.id.localeCompare(a.id, undefined, { numeric: true }));
  return sort.key !== 'default' && sort.desc ? sorted.reverse() : sorted;
}
/** A header click: the same column flips its direction; a new one starts ascending (times and lengths: longest/newest first). */
export function nextSort(cur: Sort, key: SortKey): Sort {
  if (cur.key === key) return { key, desc: !cur.desc };
  return { key, desc: key === 'last' || key === 'elapsed' || key === 'id' };
}

// ---- the time bar under Elapsed ----
export interface BarSegment { category: string; label: string; ms: number; pct: number; color: string }
/** The breakdown as bar segments in the core's order, each its whole-percent share (adding up to 100); empty for no time. */
export function timeBar(time: ItemTime | null | undefined): BarSegment[] {
  const parts = (time?.breakdown ?? []).filter((b) => b.ms > 0);
  const pct = shares(parts.map((b) => b.ms));
  return parts.map((b, i) => ({ category: b.category, label: categoryLabel(b.category), ms: b.ms, pct: pct[i], color: categoryVar(b.category) }));
}

// ---- the filters: in the hash (#deliverables?t=<team uid>&q=..&sel=ENG-D12) and remembered ----
// The team, the status and the text are remembered in this window's memory: they stay while the person moves between
// pages, and a fresh start begins without them. The status is not in the hash. Only the sort outlasts the window (localStorage).
// Keys never named "team" or "deliverable": remoteHash.ts reads those as a link into the remote view.
/** A team's uid ("a1b2c3...") or a deliverable's identifier ("ENG-D12"). A number is an old id the core no longer uses. */
export type { Ident };
/** `status` narrows the list only, in the page: it is not asked of the core, so the tiles and the chart do not follow it. */
export interface Filters { teamId: string | null; status: StatusChoice | null; q: string; sort: Sort }
export const DefaultFilters: Filters = { teamId: null, status: null, q: '', sort: { key: 'default', desc: false } };
let kept: Pick<Filters, 'teamId' | 'status' | 'q'> = { teamId: null, status: null, q: '' };
export const HashPrefix = '#deliverables';
export const StorageKey = 'yawble.deliverables';
/** A team uid read from a hash or a saved filter: a word that is not only digits (an old integer id is dropped, the page shows every team). */
export function teamUidOf(v: unknown): string | null {
  return typeof v === 'string' && /^(?!\d+$)[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(v) ? v : null;
}
/** A deliverable identifier ("ENG-D12", any case) in its written form, or null for anything else (an old bare number too). */
export function deliverableIdentOf(v: unknown): string | null {
  return typeof v === 'string' && /^[A-Za-z][A-Za-z0-9]{1,9}-[Dd][0-9]{1,18}$/.test(v) ? v.toUpperCase() : null;
}

export function isDeliverablesHash(hash: string): boolean { return hash === HashPrefix || hash.startsWith(`${HashPrefix}?`); }
/** What a #deliverables hash asks for (only the parts it names), or null for another hash. */
export function parseHash(hash: string): (Partial<Filters> & { selected?: string | null }) | null {
  if (!isDeliverablesHash(hash)) return null;
  const p = new URLSearchParams(hash.slice(HashPrefix.length + 1));
  const out: Partial<Filters> & { selected?: string | null } = {};
  if (p.has('t')) out.teamId = teamUidOf(p.get('t'));
  if (p.has('q')) out.q = p.get('q') ?? '';
  const o = p.get('o');
  if (o) { const [key, dir] = o.split('.'); if (SortKeys.includes(key as SortKey)) out.sort = { key: key as SortKey, desc: dir === 'desc' }; }
  if (p.has('sel')) out.selected = deliverableIdentOf(p.get('sel'));
  return out;
}
export function formatHash(f: Filters, selected: Ident | null): string {
  const p = new URLSearchParams();
  if (f.teamId !== null) p.set('t', String(f.teamId));
  if (f.q.trim()) p.set('q', f.q);
  if (f.sort.key !== 'default') p.set('o', `${f.sort.key}.${f.sort.desc ? 'desc' : 'asc'}`);
  if (selected !== null) p.set('sel', String(selected));
  const s = p.toString();
  return s ? `${HashPrefix}?${s}` : HashPrefix;
}
/** The filters the page opens with: this window's team, status and text, and the stored sort (anything else stored there is ignored). */
export function loadFilters(store: Pick<Storage, 'getItem'> | null = safeStorage()): Filters {
  let sort = { ...DefaultFilters.sort };
  try {
    const v = JSON.parse(store?.getItem(StorageKey) ?? '{}') as Partial<Filters>;
    if (v.sort && SortKeys.includes(v.sort.key)) sort = { key: v.sort.key, desc: !!v.sort.desc };
  } catch { /* no storage, or broken: the default order */ }
  return { ...kept, sort };
}
export function saveFilters(f: Filters, store: Pick<Storage, 'setItem'> | null = safeStorage()): void {
  kept = { teamId: f.teamId, status: f.status, q: f.q };
  try { store?.setItem(StorageKey, JSON.stringify({ sort: f.sort })); } catch { /* storage blocked: not remembered */ }
}
function safeStorage(): Storage | null { try { return localStorage; } catch { return null; } }

// ---- On the other screens: the backlog item of each deliverable (bus.deliverables does not carry it) ----
export interface ItemsOf { items: Map<Ident, DeliverableItem>; backlog: boolean }
/**
 * The items of a team's deliverables (or every team's), by deliverable id, from one deliverables.list; null when the core has no
 * deliverables.list (an older core): the screens then show no item.
 */
export async function deliverableItems(api: Pick<YawbleApi, 'call'>, o: Pick<DeliverablesListParams, 'teamId' | 'q' | 'state' | 'limit'> = {}): Promise<ItemsOf | null> {
  try {
    const a = await api.call(DELIVERABLES_LIST, { ...o, limit: o.limit ?? 200 });
    const items = new Map<Ident, DeliverableItem>();
    for (const w of a?.deliverables ?? []) if (w.item) items.set(w.id, w.item);
    return { items, backlog: a?.backlog !== false };
  } catch { return null; }
}

// ---- other screens ask to open the page, or the Backlog at an item (App.vue does it) ----
/** A goal filter: a goal's id (or "none": the deliverables with no goal) and its name for the label. */
export interface GoalFilter { id: number | 'none'; name: string }
export interface DeliverablesRequest { teamId?: Ident | null; deliverable?: Ident | null; goal?: GoalFilter | null; seq: number }
/**
 * A request to show the Backlog: at an item (label, and archived for its tab), or filtered to one team (teamId; null:
 * all teams). A request with no teamId leaves the team filter as it is.
 */
export interface BacklogRequest { label?: string; archived?: boolean; teamId?: TeamUid | null; seq: number }
let seq = 0;
export const deliverablesRequest = shallowRef<DeliverablesRequest | null>(null);
export const backlogRequest = shallowRef<BacklogRequest | null>(null);
/** Opens the Deliverables page: filtered to a team (null: all teams) or a goal, with a deliverable selected when given. */
export function openDeliverablesPage(o: { teamId?: Ident | null; deliverable?: Ident | null; goal?: GoalFilter | null } = {}): void { deliverablesRequest.value = { ...o, seq: ++seq }; }
/** Opens the Backlog with this item selected (an archived one in the archive view). */
export function openBacklogItem(label: string, archived = false): void { backlogRequest.value = { label, archived, seq: ++seq }; }
/** Opens the Backlog filtered to a team's items (no team, or null: all teams). */
export function openBacklogPage(o: { teamId?: TeamUid | null } = {}): void { backlogRequest.value = { teamId: o.teamId ?? null, seq: ++seq }; }
