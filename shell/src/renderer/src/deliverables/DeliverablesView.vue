<script setup lang="ts">
import type { TeamUid, Ident } from '../../../shared/coreTypes';
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { OVERVIEW_CHANGED, setIfChanged, TEAMS_CHANGED, usePoll } from '../usePoll';
import {
  DELIVERABLES_GET, DELIVERABLES_LIST, GOALS_LIST, type Goal, type TeamSummary, type DeliverableRow,
  type DeliverablesListAnswer,
} from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import CardPanel from '../board/CardPanel.vue';
import Icon from '../components/Icon.vue';
import { useNarrow } from '../narrowScreen';
import { pushEscape } from '../escapeClose';
import { readOnly } from '../remoteAccess';
import DeliverablePane from './DeliverablePane.vue';
import DeliverablesTable from './DeliverablesTable.vue';
import TileGrip from '../components/TileGrip.vue';
import { deliverablePane } from './deliverablePaneSize';
import AssignGoalDialog from '../goals/AssignGoalDialog.vue';
import WorkChart from '../charts/WorkChart.vue';
import '../charts/workChart.css';
import { completedOver, defaultBucket, fittingBucket, given, rememberedBucket } from '../charts/workChart';
import DeliverablesTiles from './DeliverablesTiles.vue';
import type { WorkBucket, WorkBucketSize } from '../../../shared/workSeries';
import {
  Chips, DefaultFilters, formatHash, inChip, isDeliverablesHash, loadFilters, matchesText, nextSort, parseHash, saveFilters, sortRows,
  summaryLine, teamUidOf, todayByHour, type Chip, type Filters, type GoalFilter, type SortKey, type DeliverablesRequest,
} from './page';

/**
 * The Deliverables page: every team's deliverables in one table. Read with deliverables.list; the core filters by
 * team, text and state and counts the chips, and the page applies the same filters to what it has while an answer is
 * on its way. The filters are remembered and kept in the hash (#deliverables?t=<team uid>&q=..&s=open&sel=ENG-D12).
 * Each row has a checkbox; with any ticked, a bar over the table offers what can be done to all of them at once.
 */
const props = defineProps<{ teams: TeamSummary[]; teamsLoading?: boolean; api?: YawbleApi; pollMs?: number; request?: DeliverablesRequest | null }>();
const emit = defineEmits<{ openTeam: [teamId: TeamUid]; board: [teamId: TeamUid | null]; backlog: [] }>();
const api = resolveApi(props.api);
const phone = useNarrow();

// ---- the filters: remembered, then the hash, then what the screen that opened the page asked for ----
const start = loadFilters();
const selected = ref<Ident | null>(null);
const fromHash = typeof location !== 'undefined' ? parseHash(location.hash) : null;
if (fromHash) {
  if (fromHash.teamId !== undefined) start.teamId = fromHash.teamId;
  if (fromHash.q !== undefined) start.q = fromHash.q;
  if (fromHash.chip) start.chip = fromHash.chip;
  if (fromHash.sort) start.sort = fromHash.sort;
  if (fromHash.selected !== undefined) selected.value = fromHash.selected;
}
const filters = ref<Filters>(start);
/** The Managers' retrospectives are left out unless this is ticked (the chips' Retrospectives toggle); off each time the page opens. */
const showRetros = ref(false);
/** The goal the page is filtered to (opened from the Goals page): not remembered, cleared with its chip. */
const goalFilter = ref<GoalFilter | null>(null);
/** The deliverable the page was opened at when the list does not hold it (an old one past the newest): read by itself. */
const single = ref<DeliverableRow | null>(null);
/** "Deliverable #N was not found": the page was opened at a deliverable the core does not know. */
const notFound = ref<string | null>(null);
function applyRequest(r: DeliverablesRequest | null | undefined) {
  if (!r) return;
  const f = { ...filters.value };
  if (r.teamId !== undefined) f.teamId = teamUidOf(r.teamId); // a number (an old id) is no team: every team shows
  // Opened at a goal: every one of its deliverables, whatever its state or team.
  if (r.goal !== undefined) { goalFilter.value = r.goal ?? null; if (r.goal) { f.chip = 'all'; f.q = ''; f.teamId = teamUidOf(r.teamId); } }
  // Opened at one deliverable: whatever its state, it is shown (All, no text).
  // ...and in no goal's filter unless the request names one, so its row is in the table.
  if (r.deliverable != null && r.goal === undefined) goalFilter.value = null;
  if (r.deliverable != null) { f.chip = 'all'; f.q = ''; selected.value = r.deliverable; cursor.value = r.deliverable; notFound.value = null; single.value = null; }
  filters.value = f;
}
const cursor = ref<Ident | null>(selected.value);
applyRequest(props.request);
watch(() => props.request?.seq, () => applyRequest(props.request));

// ---- loading ----
const answer = ref<DeliverablesListAnswer | null>(null);
/** The filter that answer was asked with, its state aside. */
const answerOf = ref('');
const error = ref<string | null>(null);
const Limit = 500;
let asked = 0;
/**
 * This computer's IANA zone: the list's "completed today" and the work chart's buckets both count local days in it, so the
 * header and the chart's today agree. Unknown: not sent, and the core uses its own zone. An older core ignores it.
 */
const localZone = (() => { try { return Intl.DateTimeFormat().resolvedOptions().timeZone || undefined; } catch { return undefined; } })();
const zoneParam = localZone ? { tz: localZone } : {};
/** What deliverables.list is asked to filter by (without its limit): the work chart asks stats.workSeries with the same object. */
function listFilter(): Record<string, unknown> {
  const f = filters.value;
  return {
    ...(f.teamId !== null ? { teamId: f.teamId } : {}), ...(f.q.trim() ? { q: f.q.trim() } : {}), state: f.chip,
    ...(goalFilter.value ? { goal: goalFilter.value.id } : {}),
    ...(showRetros.value ? { retros: true } : {}),
  };
}
async function load() {
  const n = ++asked;
  const filter = listFilter();
  void loadChart(filter);
  try {
    const a = await api.call(DELIVERABLES_LIST, { ...filter, limit: Limit, ...zoneParam });
    if (n !== asked) return; // a newer filter asked meanwhile
    noteFresh(a.deliverables);
    answer.value = a;
    answerOf.value = JSON.stringify(allStates(filter));
    error.value = null;
  } catch (e) {
    if (n !== asked) return;
    // A team that is gone (no_such_team): back to all teams rather than an empty page.
    if ((e as { code?: string })?.code === 'no_such_team' && filters.value.teamId !== null) { filters.value = { ...filters.value, teamId: null }; return; }
    error.value = errorText(e);
    return false;
  }
}
// ---- the work chart: stats.workSeries with the list's filter over the chosen range, in this computer's zone ----
// Asked again when the filter, the range or the period changes, and with the list's poll at most once a minute. A
// core without the method (or any error) hides the chart quietly; the next change asks again.
// The Deliverables tile counts what was completed whatever the status chip, so its question is the same one with every
// state (`whole`). With the chip All that is the chart's question too: asked once, and both show the one answer.
const ChartKey = 'deliverables';
const ChartRanges = [
  { id: '7d', label: 'Last 7 days', days: 7 }, { id: '30d', label: 'Last 30 days', days: 30 }, { id: '90d', label: 'Last 90 days', days: 90 },
  { id: '6m', label: 'Last 6 months', days: 182 }, { id: '1y', label: 'Last year', days: 365 }, { id: '2y', label: 'Last 2 years', days: 730 },
  { id: '5y', label: 'Last 5 years', days: 1826 },
] as const;
type ChartRangeId = (typeof ChartRanges)[number]['id'];
const RangeStore = 'yawble.deliverables.chartRange';
function keptRange(): ChartRangeId {
  try { const v = localStorage.getItem(RangeStore); if (ChartRanges.some((r) => r.id === v)) return v as ChartRangeId; } catch { /* no storage */ }
  return '30d';
}
const chartRange = ref<ChartRangeId>(keptRange());
/** The range's first and last instant: local midnight `days - 1` days ago, to now. */
function rangeOf(id: ChartRangeId, now = new Date()): { from: Date; to: Date } {
  const days = ChartRanges.find((r) => r.id === id)?.days ?? 30;
  const from = new Date(now.getFullYear(), now.getMonth(), now.getDate() - (days - 1));
  return { from, to: now };
}
const chartBucket = ref<WorkBucketSize>(rememberedBucket(ChartKey) ?? defaultBucket(rangeOf(chartRange.value).from, rangeOf(chartRange.value).to));
/** The bucket asked with: the chosen one, or the next larger when the core would refuse the range in it (the choice stays remembered). */
function askedBucket(): WorkBucketSize { const { from, to } = rangeOf(chartRange.value); return fittingBucket(chartBucket.value, from, to); }
const series = ref<WorkBucket[] | null>(null);
/** The bucket the shown series is in (the switch shows it; both change when the answer comes). */
const seriesBucket = ref<WorkBucketSize>(askedBucket());
const allStates = (filter: Record<string, unknown>) => ({ ...filter, state: 'all' });
const questionOf = (filter: Record<string, unknown>) => JSON.stringify([filter, chartRange.value, askedBucket()]);
/** One stats.workSeries answer's periods, or null for an error or an older core. */
async function askSeries(filter: Record<string, unknown>, bucket: WorkBucketSize): Promise<WorkBucket[] | null> {
  const { from, to } = rangeOf(chartRange.value);
  try {
    const a = await api.call('stats.workSeries', { filter, bucket, from: from.toISOString(), to: to.toISOString(), ...zoneParam });
    return Array.isArray(a?.buckets) ? a.buckets : null;
  } catch { return null; } // asked again on the next change, or a minute on with the poll
}
/** The answer for every state (the tile's, and the chart's with the chip All), with the question it answers. */
const whole = ref<{ key: string; bucket: WorkBucketSize; buckets: WorkBucket[] | null } | null>(null);
let wholeAsked = 0;
let wholeLast = '';
let wholeAt = 0;
async function loadWhole(filter: Record<string, unknown>) {
  const key = questionOf(filter);
  if (key === wholeLast && Date.now() - wholeAt < 60_000) return; // the same question, asked less than a minute ago
  if (key !== wholeLast) whole.value = null; // another question: a repeat keeps its number until the new answer
  wholeLast = key; wholeAt = Date.now();
  const n = ++wholeAsked;
  const bucket = askedBucket();
  const buckets = await askSeries(filter, bucket);
  if (n !== wholeAsked) return;
  whole.value = { key, bucket, buckets };
  drawWhole();
}
/** With the chip All the chart shows the tile's own answer, as soon as it is there. */
function drawWhole() {
  const a = whole.value;
  if (!a || a.key !== questionOf(listFilter())) return;
  series.value = a.buckets;
  seriesBucket.value = a.bucket;
}
let chartAsked = 0;
let chartLast = '';
let chartAt = 0;
async function loadChart(filter: Record<string, unknown> = listFilter()) {
  void loadWhole(allStates(filter));
  if (filter.state === 'all') { chartLast = ''; ++chartAsked; drawWhole(); return; }
  const key = questionOf(filter);
  if (key === chartLast && Date.now() - chartAt < 60_000) return;
  chartLast = key; chartAt = Date.now();
  const n = ++chartAsked;
  const bucket = askedBucket();
  const buckets = await askSeries(filter, bucket);
  if (n !== chartAsked) return;
  series.value = buckets;
  if (buckets) seriesBucket.value = bucket;
}
function setChartRange(v: string) {
  const r = ChartRanges.find((x) => x.id === v);
  if (!r) return;
  chartRange.value = r.id;
  try { localStorage.setItem(RangeStore, r.id); } catch { /* not remembered */ }
  // The period chosen on this page; none yet: the new range's default.
  const { from, to } = rangeOf(r.id);
  chartBucket.value = rememberedBucket(ChartKey) ?? defaultBucket(from, to);
  void loadChart();
}
function setChartBucket(b: WorkBucketSize) { chartBucket.value = b; void loadChart(); }

// ---- the tiles above the chart: a number is shown only while it answers what the page asks now, else a dash ----
const tileCompleted = computed(() => (whole.value?.key === questionOf(allStates(listFilter())) ? completedOver(whole.value.buckets) : null));
/** The list's open count is taken before its state filter: it stands for every chip, but only for its own team, text, goal and toggle. */
const tileInProgress = computed(() => (!error.value && answerOf.value === JSON.stringify(allStates(listFilter())) ? given(answer.value?.counts?.open) : null));

// ---- the goals every row's picker offers: one goals.list with each load (an older core without goals: none) ----
const goals = ref<Goal[] | null>(null);
async function loadGoals() {
  let got: Goal[];
  try { got = (await api.call(GOALS_LIST, {}))?.goals ?? []; } catch { goals.value = goals.value ?? []; return; }
  setIfChanged(goals, got); // the same goals again draw nothing
  // The goal the page is filtered to was deleted (another window, the Concierge): the chip goes, the page shows every goal's.
  const g = goalFilter.value;
  if (g && g.id !== 'none' && !got.some((x) => x.id === g.id)) goalFilter.value = null;
}
onMounted(loadGoals);
async function goalChanged() { await Promise.all([load(), loadGoals()]); }
let typing: ReturnType<typeof setTimeout> | null = null;
watch([() => filters.value.teamId, () => filters.value.chip, () => goalFilter.value?.id, showRetros], () => { void load(); });
watch(() => filters.value.q, () => { if (typing) clearTimeout(typing); typing = setTimeout(() => { typing = null; void load(); }, 200); });
watch(filters, (f) => saveFilters(f), { deep: true });
onMounted(() => { void load(); });
// Each poll reads the goals too (one small call), so a goal made elsewhere reaches the pickers. A core that sends
// change events: the poll runs when the bus moves or a call changes something (a goal saved), and every 15 s beside that.
usePoll(async () => (await Promise.all([load(), loadGoals()]))[0], props.pollMs ?? 3000,
  { immediate: false, on: { api, events: [TEAMS_CHANGED, OVERVIEW_CHANGED] } });

// ---- the hash: kept while the page is shown, cleared when it goes ----
function writeHash() {
  try {
    const h = formatHash(filters.value, selected.value);
    if (location.hash !== h) history.replaceState(history.state, '', `${location.pathname}${location.search}${h}`);
  } catch { /* no history (a test page): nothing kept */ }
}
watch([filters, selected], writeHash, { deep: true, immediate: true });
onBeforeUnmount(() => {
  if (typing) clearTimeout(typing);
  try { if (isDeliverablesHash(location.hash)) history.replaceState(history.state, '', `${location.pathname}${location.search}`); } catch { /* likewise */ }
});

// ---- what is shown ----
/** The team filter's choices: the person's teams, and any team a row names that is not among them. */
const teamOptions = computed(() => {
  const m = new Map<Ident, string>(props.teams.map((t) => [t.id, t.name]));
  for (const w of answer.value?.deliverables ?? []) if (!m.has(w.teamId)) m.set(w.teamId, w.team);
  return [...m].map(([id, name]) => ({ id, name })).sort((a, b) => a.name.localeCompare(b.name));
});
/** The list's rows, and the deliverable read by itself when the list does not hold it. */
const rowsAll = computed<DeliverableRow[]>(() => {
  const list = answer.value?.deliverables ?? [];
  const s = single.value;
  return s && !list.some((w) => w.id === s.id) ? [...list, s] : list;
});
const shown = computed(() => {
  const f = filters.value;
  const g = goalFilter.value;
  const inGoal = (w: DeliverableRow) => !g || w.goal === undefined || (g.id === 'none' ? !w.goal : w.goal?.id === g.id);
  // A retrospective: only with the toggle on, unless it is the one the page was opened at.
  const inRetros = (w: DeliverableRow) => showRetros.value || w.retroOf == null || w.id === selected.value;
  const rows = rowsAll.value.filter((w) => (f.teamId === null || String(w.teamId) === f.teamId) && inChip(w, f.chip) && matchesText(w, f.q) && inGoal(w) && inRetros(w));
  return sortRows(rows, f.sort);
});
const counts = computed(() => answer.value?.counts ?? null);
const backlogReadable = computed(() => answer.value?.backlog ?? true);
const open = computed(() => (selected.value === null ? null : rowsAll.value.find((w) => w.id === selected.value) ?? null));
// Opened at a deliverable the list does not hold (older than the newest the core lists, or the list not yet in): read that
// one with deliverables.get and open its pane; one the core does not know is named in a note and no pane opens.
let reading: Ident | null = null;
async function readSingle(id: Ident) {
  if (reading === id) return;
  reading = id;
  try {
    const d = await api.call(DELIVERABLES_GET, { deliverable: id }); // the identifier ("ENG-D12")
    if (selected.value !== id) return;
    if (d?.deliverable?.id !== id) throw Object.assign(new Error('no such deliverable'), { code: 'no_such_deliverable' });
    single.value = d.deliverable;
  } catch (e) {
    if (selected.value !== id) return;
    const shownId = id;
    notFound.value = (e as { code?: string })?.code === 'no_such_deliverable' ? `Deliverable ${shownId} was not found.` : `Deliverable ${shownId} could not be loaded: ${errorText(e)}`;
    selected.value = null;
  } finally { if (reading === id) reading = null; }
}
watch([selected, answer], ([id, a]) => {
  if (id === null || !a || single.value?.id === id || (a.deliverables ?? []).some((w) => w.id === id)) return;
  void readSingle(id);
}, { immediate: true });
const filtered = computed(() => filters.value.teamId !== null || !!filters.value.q.trim() || filters.value.chip !== 'all' || !!goalFilter.value);
// The header's Clear shows only when the filters differ from the defaults (the page opens on the Open chip) and puts them back.
const atDefaults = computed(() => filters.value.teamId === DefaultFilters.teamId && !filters.value.q.trim() && filters.value.chip === DefaultFilters.chip && !goalFilter.value);
function resetFilters() { goalFilter.value = null; filters.value = { ...filters.value, teamId: DefaultFilters.teamId, q: '', chip: DefaultFilters.chip }; }

// ---- the summary line and today's sparkline (started per hour, completed per hour) ----
const summary = computed(() => summaryLine(counts.value));
const spark = computed(() => {
  const { started, completed } = todayByHour(answer.value?.deliverables ?? []);
  const max = Math.max(1, ...started, ...completed);
  const line = (v: number[]) => v.map((n, i) => `${i === 0 ? 'M' : 'L'}${(i * 60) / 23},${14 - (n / max) * 12}`).join(' ');
  const total = (v: number[]) => v.reduce((a, b) => a + b, 0);
  return { started: line(started), completed: line(completed), any: total(started) + total(completed) > 0, says: `Today: ${total(started)} started, ${total(completed)} completed` };
});

// ---- rows that appear after the first answer ease in ----
const seen = new Set<Ident>();
const fresh = ref(new Set<Ident>());
let first = true;
function noteFresh(rows: DeliverableRow[]) {
  const now = new Set<Ident>();
  for (const w of rows) { if (!first && !seen.has(w.id)) now.add(w.id); seen.add(w.id); }
  first = false;
  if (now.size) { fresh.value = now; setTimeout(() => { if (fresh.value === now) fresh.value = new Set(); }, 1200); }
}

// ---- sorting ----
function sortBy(key: SortKey) { filters.value = { ...filters.value, sort: nextSort(filters.value.sort, key) }; }
function setChip(c: Chip) { filters.value = { ...filters.value, chip: c }; }
function setTeam(v: string) { filters.value = { ...filters.value, teamId: v || null }; }
function clearFilters() { goalFilter.value = null; filters.value = { ...filters.value, teamId: null, q: '', chip: 'all' }; }

// ---- selection and the keyboard: up/down move the selection, Enter opens the pane, Esc closes it ----
function select(w: DeliverableRow) { cursor.value = w.id; selected.value = w.id; notFound.value = null; }
function closePane() { selected.value = null; }
const listEl = ref<HTMLElement | null>(null);
function move(step: 1 | -1) {
  const rows = shown.value;
  if (!rows.length) return;
  const at = rows.findIndex((w) => w.id === cursor.value);
  const to = at < 0 ? (step > 0 ? 0 : rows.length - 1) : Math.min(rows.length - 1, Math.max(0, at + step));
  cursor.value = rows[to].id;
  if (selected.value !== null) selected.value = rows[to].id; // the pane follows while it is open
  void nextTick(() => listEl.value?.querySelector(`[data-wf="${cursor.value}"]`)?.scrollIntoView?.({ block: 'nearest' }));
}
function onKey(e: KeyboardEvent) {
  if (e.defaultPrevented || e.altKey || e.ctrlKey || e.metaKey) return;
  const t = e.target instanceof HTMLElement ? e.target : null;
  if (t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName))) return;
  if (document.querySelector('[aria-modal="true"]') || openCard.value !== null) return; // a dialog or the card panel has the keys
  if (e.key === 'ArrowDown') { e.preventDefault(); move(1); }
  else if (e.key === 'ArrowUp') { e.preventDefault(); move(-1); }
  else if (e.key === 'Enter' && cursor.value !== null && t?.tagName !== 'BUTTON' && t?.getAttribute('role') !== 'button') { e.preventDefault(); selected.value = cursor.value; }
}
onMounted(() => window.addEventListener('keydown', onKey));
onBeforeUnmount(() => window.removeEventListener('keydown', onKey));
let releaseEsc: (() => void) | null = null;
watch(() => selected.value !== null, (on) => { releaseEsc?.(); releaseEsc = on ? pushEscape(closePane) : null; }, { immediate: true });
onBeforeUnmount(() => releaseEsc?.());

// ---- ticked rows: the deliverables an action applies to at once ----
// A tick is kept only while its row is shown: a filter that hides a row unticks it, so the count is what the person sees.
const picked = ref(new Set<Ident>());
const pickedRows = computed(() => shown.value.filter((w) => picked.value.has(w.id)));
const allPicked = computed(() => shown.value.length > 0 && pickedRows.value.length === shown.value.length);
watch(shown, (rows) => {
  if (!picked.value.size) return;
  const ids = new Set<Ident>(rows.map((w) => w.id));
  const kept = [...picked.value].filter((id) => ids.has(id));
  if (kept.length !== picked.value.size) picked.value = new Set(kept);
});
/** The row ticked or unticked last: Shift with the next click does the same to every row between the two. */
let pickedLast: Ident | null = null;
function pick(w: DeliverableRow, e: MouseEvent) {
  const next = new Set(picked.value);
  const on = !next.has(w.id);
  const rows = shown.value;
  const from = e.shiftKey && pickedLast !== null ? rows.findIndex((r) => r.id === pickedLast) : -1;
  const to = rows.findIndex((r) => r.id === w.id);
  const range = from >= 0 && to >= 0 ? rows.slice(Math.min(from, to), Math.max(from, to) + 1) : [w];
  for (const r of range) { if (on) next.add(r.id); else next.delete(r.id); }
  picked.value = next;
  pickedLast = w.id;
}
function pickAll() { picked.value = allPicked.value ? new Set() : new Set(shown.value.map((w) => w.id)); pickedLast = null; }
function clearPicked() { picked.value = new Set(); pickedLast = null; }
const assigning = ref(false);
function assigned() { assigning.value = false; clearPicked(); }

// ---- the card panel (the board's), opened from the pane's cards ----
const openCard = ref<number | null>(null);
const Lanes = [{ id: 'todo' as const, label: 'To Do' }, { id: 'in-progress' as const, label: 'In Progress' }, { id: 'blocked' as const, label: 'Needs You' }, { id: 'done' as const, label: 'Done' }];

// ---- the deliverable pane is as wide as its handle was dragged (deliverablePaneSize.ts); the table keeps its minimum ----
const splitEl = ref<HTMLElement | null>(null);
deliverablePane.watchRow(splitEl);
const splitColumns = computed(() => (phone.value || !open.value ? undefined : { gridTemplateColumns: deliverablePane.columns.value }));
const paneStore = deliverablePane.store;
</script>

<template>
  <div class="wf-place" :class="{ phone, 'card-open': openCard !== null }" data-test="deliverables-view">
    <section class="wf-main">
      <div class="wrap">
        <header v-show="!(phone && open)" class="head">
          <h2 v-if="!phone">Deliverables</h2>
          <select :value="filters.teamId ?? ''" data-test="deliverables-team-filter" title="Team" aria-label="Team" @change="setTeam(($event.target as HTMLSelectElement).value)">
            <option value="">All teams</option>
            <option v-for="t in teamOptions" :key="t.id" :value="t.id">{{ t.name }}</option>
          </select>
          <input v-model="filters.q" class="search" type="search" placeholder="Filter: id, title, item, team, member" aria-label="Filter the deliverables" data-test="deliverables-search" />
          <span class="grow" />
          <button v-if="!atDefaults" class="link" data-test="deliverables-clear" @click="resetFilters">{{ phone ? 'Clear' : 'Clear filters' }}</button>
        </header>
        <div v-show="!(phone && open)" class="chips" role="tablist" aria-label="Status" data-test="deliverables-chips">
          <button v-for="c in Chips" :key="c.id" type="button" role="tab" class="chip" :class="[c.id, { on: filters.chip === c.id }]" :aria-selected="filters.chip === c.id"
            :data-test="`deliverables-chip-${c.id}`" @click="setChip(c.id)">
            {{ c.label }}<span class="n" data-test="deliverables-chip-count">{{ counts ? counts[c.count] : '·' }}</span>
          </button>
          <span v-if="goalFilter" class="goal-chip" data-test="deliverables-goal-chip" :title="`Only the deliverables of ${goalFilter.id === 'none' ? 'no goal' : `the goal ${goalFilter.name}`}`">
            <Icon name="goals" :size="13" />{{ goalFilter.id === 'none' ? 'No goal' : `Goal: ${goalFilter.name}` }}
            <button type="button" class="chip-x" aria-label="Clear the goal filter" title="Clear the goal filter" data-test="deliverables-goal-chip-clear" @click="goalFilter = null">×</button>
          </span>
          <label v-if="showRetros || (counts?.retros ?? 0) > 0" class="chip retro-toggle" :class="{ on: showRetros }" data-test="deliverables-retros"
            title="The Managers' retrospectives: each looks back on a completed deliverable and keeps the team's lessons">
            <input v-model="showRetros" type="checkbox" data-test="deliverables-retros-toggle" />Retrospectives<span class="n" data-test="deliverables-retros-count">{{ counts?.retros ?? 0 }}</span>
          </label>
          <span class="grow" />
          <span v-if="summary && !phone" class="summary muted" data-test="deliverables-summary">
            {{ summary }}
            <svg v-if="spark.any" class="spark" viewBox="-1 0 62 16" role="img" :aria-label="spark.says" data-test="deliverables-sparkline"><title>{{ spark.says }}</title>
              <path class="s-started" :d="spark.started" /><path class="s-completed" :d="spark.completed" /></svg>
          </span>
        </div>
        <p v-if="summary && phone && !open" class="summary muted phone-sum" data-test="deliverables-summary">{{ summary }}</p>
        <DeliverablesTiles v-show="!(phone && open)" :teams="teamsLoading ? null : teams" :team-id="filters.teamId" :in-progress="tileInProgress" :completed="tileCompleted" />
        <section v-if="series" v-show="!(phone && open)" class="work" aria-label="Work over time" data-test="deliverables-work-chart">
          <div class="work-head">
            <h3>Work over time</h3>
            <select :value="chartRange" aria-label="Range" title="Range" data-test="deliverables-work-range" @change="setChartRange(($event.target as HTMLSelectElement).value)">
              <option v-for="r in ChartRanges" :key="r.id" :value="r.id">{{ r.label }}</option>
            </select>
          </div>
          <WorkChart :buckets="series" :bucket="seriesBucket" :storage-key="ChartKey" @bucket-change="setChartBucket" />
        </section>
        <p v-if="error" class="error" data-test="deliverables-error">{{ error }}</p>
        <p v-if="notFound" class="note" role="status" data-test="deliverables-not-found">{{ notFound }}
          <button class="link" data-test="deliverables-not-found-dismiss" @click="notFound = null">Dismiss</button></p>
        <p v-if="answer?.truncated" class="muted small" data-test="deliverables-truncated">Showing every open deliverable and the newest {{ Limit }} others; filter to find an older one.</p>

        <div v-if="pickedRows.length && !(phone && open)" class="actions" role="toolbar" aria-label="Selected deliverables" data-test="deliverables-actions">
          <strong data-test="deliverables-picked-count">{{ pickedRows.length }} selected</strong>
          <button type="button" data-test="deliverables-assign-goal" @click="assigning = true"><Icon name="goals" :size="13" />Assign goal…</button>
          <span class="grow" />
          <button type="button" class="link" data-test="deliverables-picked-clear" @click="clearPicked">Clear selection</button>
        </div>

        <div ref="splitEl" class="split" :class="{ withItem: !!open }" :style="splitColumns" data-test="deliverables-split">
          <div v-show="!(phone && open)" ref="listEl" class="listwrap" data-test="deliverables-listwrap">
            <DeliverablesTable :rows="shown" :q="filters.q" :chip="filters.chip" :sort="filters.sort" :selected="selected" :cursor="cursor" :fresh="fresh" :picked="picked"
              :all-picked="allPicked" :some-picked="pickedRows.length > 0" :api="api" :backlog="backlogReadable" :goals="goals ?? []" :narrow="!!open"
              :loading="!answer && !error" :loaded="!!answer" :filtered-out="filtered && ((counts?.all ?? 0) > 0 || !!goalFilter)"
              @select="select" @pick="pick" @pick-all="pickAll" @sort="sortBy" @changed="load" @goals-changed="loadGoals" @clear-filters="clearFilters" @backlog="emit('backlog')" />
          </div>

          <div v-if="open" class="item-side" data-test="deliverables-item-side">
            <DeliverablePane :key="open.id" :row="open" :api="api" :poll-ms="pollMs" :read-only="readOnly" :phone="phone"
              :goals="goals ?? []" @close="closePane" @card="openCard = $event" @open-team="emit('openTeam', $event)" @board="emit('board', $event)" @changed="goalChanged" />
            <TileGrip v-if="!phone" axis="w" reverse :store="paneStore" />
          </div>
        </div>
      </div>
    </section>
    <AssignGoalDialog v-if="assigning" :api="api" :deliverables="pickedRows" :goals="goals ?? []" @changed="goalChanged" @done="assigned" @close="assigning = false" />
    <CardPanel v-if="openCard !== null" :id="openCard" :lanes="Lanes" :api="api" @close="openCard = null" @changed="load" @open-team="emit('openTeam', $event)" />
  </div>
</template>

<style scoped>
.wf-place { height: 100%; display: flex; min-height: 0; }
.wf-main { flex: 1; min-width: 0; overflow: auto; padding: 4px 24px 24px; display: flex; flex-direction: column; }
.wrap { max-width: 1440px; width: 100%; box-sizing: border-box; margin: 12px auto 0; flex: 1 1 0; min-height: 360px; display: flex; flex-direction: column; }
.wrap > * { flex: none; }
.wrap > .split { flex: 1 1 0; min-height: 0; grid-template-rows: minmax(0, 1fr); align-items: stretch; }
.head { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; }
.head h2 { margin: 0 12px 0 0; font-size: 22px; }
.head select, .search { font: inherit; font-size: 13px; padding: 5px 8px; border: 1px solid var(--line); border-radius: 6px; }
.search { width: 260px; }
.grow { flex: 1; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; font-size: 12.5px; cursor: pointer; }
.chips { display: flex; flex-wrap: wrap; gap: 6px; align-items: center; margin: 10px 0 10px; }
.chip { display: inline-flex; align-items: center; gap: 6px; border: 1px solid var(--line); background: transparent; border-radius: 14px; padding: 3px 10px; font-size: 12.5px; color: var(--ink-soft); cursor: pointer; }
.chip:hover { border-color: var(--accent); color: var(--ink); }
.chip.on { background: color-mix(in srgb, var(--accent) 12%, transparent); border-color: var(--accent); color: var(--accent); font-weight: 600; }
.chip .n { font-size: 11px; min-width: 16px; text-align: center; padding: 0 5px; border-radius: 8px; background: var(--chip); color: var(--ink-soft); font-variant-numeric: tabular-nums; }
.chip.needs-you .n { background: color-mix(in srgb, var(--state-decision) 18%, transparent); color: var(--state-decision); }
.summary { display: inline-flex; align-items: center; gap: 8px; font-size: 12.5px; }
.spark { width: 62px; height: 16px; overflow: visible; }
.spark path { fill: none; stroke-width: 1.3; stroke-linejoin: round; stroke-linecap: round; }
.s-started { stroke: var(--state-running); opacity: .55; }
.s-completed { stroke: var(--ok); }
.work { margin: 0 0 12px; padding: 10px 12px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.work-head { display: flex; align-items: center; gap: 8px; margin-bottom: 6px; }
.work-head h3 { margin: 0; font-size: 13px; font-weight: 600; flex: 1; }
.work-head select { font: inherit; font-size: 12.5px; padding: 3px 6px; border: 1px solid var(--line); border-radius: 6px; }
.error { color: var(--bad); }
.note { margin: 0 0 8px; padding: 6px 10px; border: 1px solid var(--line); border-radius: 6px; font-size: 13px; color: var(--ink-soft); display: flex; gap: 10px; align-items: center; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.split { display: grid; grid-template-columns: 1fr; gap: 14px; align-items: start; }
.split.withItem { grid-template-columns: minmax(0, 1fr) minmax(340px, 420px); }
/* The opened deliverable and the handle in the gap on its left (TileGrip: the whole gap is the hit area). */
.item-side { position: relative; min-width: 0; min-height: 0; display: flex; }
.item-side > :not(.tile-grip) { flex: 1 1 0; min-width: 0; }
.split .item-side > .tile-grip { right: auto; left: -14px; }
.listwrap { min-height: 0; min-width: 0; overflow: auto; outline: none; }
.retro-toggle input { margin: 0; }
/* The bar of what can be done to the ticked rows. */
.actions { display: flex; align-items: center; gap: 10px; margin: 0 0 8px; padding: 6px 10px; border: 1px solid var(--accent); border-radius: 8px; font-size: 13px;
  background: color-mix(in srgb, var(--accent) 7%, var(--surface)); }
.actions button:not(.link) { display: inline-flex; align-items: center; gap: 5px; font-size: 13px; }
.goal-chip { display: inline-flex; align-items: center; gap: 5px; border: 1px solid var(--accent); border-radius: 14px; padding: 2px 4px 2px 9px; font-size: 12.5px;
  color: var(--accent); background: color-mix(in srgb, var(--accent) 8%, transparent); max-width: 100%; min-width: 0; }
.chip-x { border: 0; background: transparent; color: inherit; padding: 0 5px; font-size: 15px; line-height: 1; cursor: pointer; border-radius: 10px; }
.chip-x:hover { background: color-mix(in srgb, var(--accent) 16%, transparent); }
/* The card panel beside the page, as on the board; on a phone it takes the page. */
.wf-place.phone.card-open > .wf-main { display: none; }
/* A phone: an opened deliverable takes the page (Back returns to the list). */
@media (max-width: 759.98px) {
  .wf-main { padding: 4px 10px 16px; }
  .wrap { min-height: 0; margin-top: 4px; display: block; }
  .head { gap: 6px; }
  .search { width: auto; flex: 1 1 100%; min-width: 0; order: -1; }
  .head select { flex: 1 1 0; min-width: 0; }
  .head .grow { display: none; }
  .head select, .search, .chip, .link { min-height: 44px; box-sizing: border-box; }
  .chips { gap: 4px; flex-wrap: nowrap; overflow-x: auto; margin: 8px -10px; padding: 0 10px; scrollbar-width: none; }
  .chip { flex: none; }
  .chip { padding: 3px 9px; }
  .chips .grow { display: none; }
  .phone-sum { margin: 0 0 6px; font-size: 12.5px; }
  .work { padding: 8px; }
  .work-head select { min-height: 44px; box-sizing: border-box; }
  .split.withItem { grid-template-columns: minmax(0, 1fr); }
  .listwrap { overflow: visible; }
  .actions { flex-wrap: wrap; }
  .actions button { min-height: 44px; box-sizing: border-box; }
  .goal-chip { flex: none; min-height: 44px; box-sizing: border-box; }
  .chip-x { min-width: 36px; min-height: 36px; }
}
</style>
