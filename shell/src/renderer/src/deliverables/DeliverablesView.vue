<script setup lang="ts">
import type { Decision, TeamUid, Ident } from '../../../shared/coreTypes';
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
  formatHash, isDeliverablesHash, loadFilters, matchesText, nextSort, parseHash, saveFilters, sortRows,
  statusChoiceOf, StatusChoices, teamUidOf, type Filters, type GoalFilter, type SortKey, type DeliverablesRequest,
} from './page';

/**
 * The Deliverables page: every team's deliverables in one table, whatever their state, under three tiles and the work
 * chart. Read with deliverables.list; the core filters by team, text and goal, and the page applies the same filters to
 * what it has while an answer is on its way. The status filter narrows the table only, in the page. The filters are kept
 * while the window is open, between visits; the team and the text in the hash too (#deliverables?t=<team uid>&q=..&sel=ENG-D12). The Managers' retrospectives are left out, but for one opened by itself.
 * Each row has a checkbox; with any ticked, a bar over the table offers what can be done to all of them at once.
 */
const props = defineProps<{ teams: TeamSummary[]; teamsLoading?: boolean; api?: YawbleApi; pollMs?: number; request?: DeliverablesRequest | null }>();
const emit = defineEmits<{ openTeam: [teamId: TeamUid]; board: [teamId: TeamUid | null]; backlog: []; discuss: [teamId: TeamUid, decision: Decision] }>();
const api = resolveApi(props.api);
const phone = useNarrow();

// ---- the filters: remembered, then the hash, then what the screen that opened the page asked for ----
const start = loadFilters();
const selected = ref<Ident | null>(null);
const fromHash = typeof location !== 'undefined' ? parseHash(location.hash) : null;
if (fromHash) {
  if (fromHash.teamId !== undefined) start.teamId = fromHash.teamId;
  if (fromHash.q !== undefined) start.q = fromHash.q;
  if (fromHash.sort) start.sort = fromHash.sort;
  if (fromHash.selected !== undefined) selected.value = fromHash.selected;
}
const filters = ref<Filters>(start);
/** The goal the page is filtered to (opened from the Goals page): not remembered, cleared with its label's x. */
const goalFilter = ref<GoalFilter | null>(null);
/** The deliverable the page was opened at when the list does not hold it (an old one past the newest): read by itself. */
const single = ref<DeliverableRow | null>(null);
/** "Deliverable #N was not found": the page was opened at a deliverable the core does not know. */
const notFound = ref<string | null>(null);
function applyRequest(r: DeliverablesRequest | null | undefined) {
  if (!r) return;
  const f = { ...filters.value };
  if (r.teamId !== undefined) f.teamId = teamUidOf(r.teamId); // a number (an old id) is no team: every team shows
  // Opened at a goal: every one of its deliverables, whatever its team.
  if (r.goal !== undefined) { goalFilter.value = r.goal ?? null; if (r.goal) { f.q = ''; f.status = null; f.teamId = teamUidOf(r.teamId); } }
  // Opened at one deliverable: no text, no status, no team and no goal but the request's own, so its row is in the table.
  if (r.deliverable != null) {
    if (r.goal === undefined) goalFilter.value = null;
    f.q = ''; f.status = null; f.teamId = teamUidOf(r.teamId);
    selected.value = r.deliverable; cursor.value = r.deliverable; notFound.value = null; single.value = null;
  }
  filters.value = f;
}
const cursor = ref<Ident | null>(selected.value);
applyRequest(props.request);
watch(() => props.request?.seq, () => applyRequest(props.request));

// ---- loading ----
const answer = ref<DeliverablesListAnswer | null>(null);
/** The filter that answer was asked with. */
const answerOf = ref('');
const error = ref<string | null>(null);
const Limit = 500;
let asked = 0;
/**
 * This computer's IANA zone: the core counts the list's and the work chart's local days in it. Unknown: not sent, and
 * the core uses its own zone. An older core ignores it.
 */
const localZone = (() => { try { return Intl.DateTimeFormat().resolvedOptions().timeZone || undefined; } catch { return undefined; } })();
const zoneParam = localZone ? { tz: localZone } : {};
/** What deliverables.list is asked to filter by (without its limit): the work chart asks stats.workSeries with the same object. */
function listFilter(): Record<string, unknown> {
  const f = filters.value;
  return {
    ...(f.teamId !== null ? { teamId: f.teamId } : {}), ...(f.q.trim() ? { q: f.q.trim() } : {}), state: 'all',
    ...(goalFilter.value ? { goal: goalFilter.value.id } : {}),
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
    answerOf.value = JSON.stringify(filter);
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
// core without the method (or any error) hides the chart quietly; the next change asks again. The Deliverables tile's
// completed count is the sum over the same answer.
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
/** The question the shown series answers: the chart keeps the last answer while another is on its way, the tile does not. */
const seriesOf = ref('');
const questionOf = (filter: Record<string, unknown>) => JSON.stringify([filter, chartRange.value, askedBucket()]);
let chartAsked = 0;
let chartLast = '';
let chartAt = 0;
async function loadChart(filter: Record<string, unknown> = listFilter()) {
  const key = questionOf(filter);
  if (key === chartLast && Date.now() - chartAt < 60_000) return; // the same question, asked less than a minute ago
  if (key !== chartLast) seriesOf.value = ''; // another question: only a repeat keeps the tile's number until the new answer
  chartLast = key; chartAt = Date.now();
  const n = ++chartAsked;
  const bucket = askedBucket();
  const { from, to } = rangeOf(chartRange.value);
  let buckets: WorkBucket[] | null = null;
  try {
    const a = await api.call('stats.workSeries', { filter, bucket, from: from.toISOString(), to: to.toISOString(), ...zoneParam });
    if (Array.isArray(a?.buckets)) buckets = a.buckets;
  } catch { /* no chart: asked again on the next change, or a minute on with the poll */ }
  if (n !== chartAsked) return; // a newer question asked meanwhile
  series.value = buckets;
  seriesBucket.value = bucket;
  seriesOf.value = key;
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
const tileCompleted = computed(() => (seriesOf.value === questionOf(listFilter()) ? completedOver(series.value) : null));
const tileInProgress = computed(() => (!error.value && answerOf.value === JSON.stringify(listFilter()) ? given(answer.value?.counts?.open) : null));

// ---- the goals every row's picker offers: one goals.list with each load (an older core without goals: none) ----
const goals = ref<Goal[] | null>(null);
async function loadGoals() {
  let got: Goal[];
  try { got = (await api.call(GOALS_LIST, {}))?.goals ?? []; } catch { goals.value = goals.value ?? []; return; }
  setIfChanged(goals, got); // the same goals again draw nothing
  // The goal the page is filtered to was deleted (another window, the Concierge): its label goes, the page shows every goal's.
  const g = goalFilter.value;
  if (g && g.id !== 'none' && !got.some((x) => x.id === g.id)) goalFilter.value = null;
}
onMounted(loadGoals);
async function goalChanged() { await Promise.all([load(), loadGoals()]); }
let typing: ReturnType<typeof setTimeout> | null = null;
watch([() => filters.value.teamId, () => goalFilter.value?.id], () => { void load(); });
watch(() => filters.value.q, () => { if (typing) clearTimeout(typing); typing = setTimeout(() => { typing = null; void load(); }, 200); });
watch(filters, (f) => saveFilters(f), { deep: true, immediate: true }); // at once: the team or text it was opened with is remembered too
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
  // A retrospective: only the one the page was opened at.
  const inRetros = (w: DeliverableRow) => w.retroOf == null || w.id === selected.value;
  const rows = rowsAll.value.filter((w) => (f.teamId === null || String(w.teamId) === f.teamId) && (f.status === null || statusChoiceOf(w) === f.status) && matchesText(w, f.q) && inGoal(w) && inRetros(w));
  return sortRows(rows, f.sort);
});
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
/** A team, a status, a text or a goal is on: Clear filters shows, and clears them all. */
const filtered = computed(() => filters.value.teamId !== null || filters.value.status !== null || !!filters.value.q.trim() || !!goalFilter.value);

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
function setTeam(v: string) { filters.value = { ...filters.value, teamId: v || null }; }
function setStatus(v: string) { filters.value = { ...filters.value, status: StatusChoices.find((s) => s.id === v)?.id ?? null }; }
function clearFilters() { goalFilter.value = null; filters.value = { ...filters.value, teamId: null, status: null, q: '' }; }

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
        <h2 v-if="!phone" class="title">Deliverables</h2>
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
        <div v-show="!(phone && open)" class="filters" role="group" aria-label="Filters" data-test="deliverables-filters">
          <select :value="filters.teamId ?? ''" data-test="deliverables-team-filter" title="Team" aria-label="Team" @change="setTeam(($event.target as HTMLSelectElement).value)">
            <option value="">All teams</option>
            <option v-for="t in teamOptions" :key="t.id" :value="t.id">{{ t.name }}</option>
          </select>
          <select :value="filters.status ?? ''" data-test="deliverables-status-filter" title="Status" aria-label="Status" @change="setStatus(($event.target as HTMLSelectElement).value)">
            <option value="">All statuses</option>
            <option v-for="s in StatusChoices" :key="s.id" :value="s.id">{{ s.label }}</option>
          </select>
          <input v-model="filters.q" class="search" type="search" placeholder="Filter: id, title, item, team, member" aria-label="Filter the deliverables" data-test="deliverables-search" />
          <span v-if="goalFilter" class="goal-chip" data-test="deliverables-goal-chip" :title="`Only the deliverables of ${goalFilter.id === 'none' ? 'no goal' : `the goal ${goalFilter.name}`}`">
            <Icon name="goals" :size="13" />{{ goalFilter.id === 'none' ? 'No goal' : `Goal: ${goalFilter.name}` }}
            <button type="button" class="chip-x" aria-label="Clear the goal filter" title="Clear the goal filter" data-test="deliverables-goal-chip-clear" @click="goalFilter = null">×</button>
          </span>
          <button v-if="filtered" type="button" class="link" data-test="deliverables-clear" @click="clearFilters">Clear filters</button>
        </div>
        <p v-if="error" class="error" data-test="deliverables-error">{{ error }}</p>
        <p v-if="notFound" class="note" role="status" data-test="deliverables-not-found">{{ notFound }}
          <button class="link" data-test="deliverables-not-found-dismiss" @click="notFound = null">Dismiss</button></p>
        <p v-if="answer?.truncated" class="muted small" data-test="deliverables-truncated">Only the newest {{ Limit }} and every open one are listed. Choose a team or type more text to find an older one.</p>

        <div v-if="pickedRows.length && !(phone && open)" class="actions" role="toolbar" aria-label="Selected deliverables" data-test="deliverables-actions">
          <strong data-test="deliverables-picked-count">{{ pickedRows.length }} selected</strong>
          <button type="button" data-test="deliverables-assign-goal" @click="assigning = true"><Icon name="goals" :size="13" />Assign goal…</button>
          <span class="grow" />
          <button type="button" class="link" data-test="deliverables-picked-clear" @click="clearPicked">Clear selection</button>
        </div>

        <div ref="splitEl" class="split" :class="{ withItem: !!open }" :style="splitColumns" data-test="deliverables-split">
          <div v-show="!(phone && open)" ref="listEl" class="listwrap" data-test="deliverables-listwrap">
            <DeliverablesTable :rows="shown" :q="filters.q" :sort="filters.sort" :selected="selected" :cursor="cursor" :fresh="fresh" :picked="picked"
              :all-picked="allPicked" :some-picked="pickedRows.length > 0" :api="api" :backlog="backlogReadable" :goals="goals ?? []" :narrow="!!open"
              :loading="!answer && !error" :loaded="!!answer" :filtered-out="filtered"
              @select="select" @pick="pick" @pick-all="pickAll" @sort="sortBy" @changed="load" @goals-changed="loadGoals" @clear-filters="clearFilters" @backlog="emit('backlog')" />
          </div>

          <div v-if="open" class="item-side" data-test="deliverables-item-side">
            <DeliverablePane :key="open.id" :row="open" :api="api" :poll-ms="pollMs" :read-only="readOnly" :phone="phone"
              :goals="goals ?? []" @close="closePane" @card="openCard = $event" @open-team="emit('openTeam', $event)" @board="emit('board', $event)" @changed="goalChanged" @discuss="(id, d) => emit('discuss', id, d)" />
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
.title { margin: 0 0 12px; font-size: 22px; }
.filters { display: flex; gap: 8px; align-items: center; flex-wrap: wrap; margin: 0 0 10px; }
.filters select, .search { font: inherit; font-size: 13px; padding: 5px 8px; border: 1px solid var(--line); border-radius: 6px; }
.search { width: 260px; }
.grow { flex: 1; }
.link { border: 0; background: transparent; color: var(--accent); padding: 0; font-size: 12.5px; cursor: pointer; }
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
  .filters { gap: 6px; margin-bottom: 8px; }
  .filters select { flex: 1 1 40%; min-width: 0; max-width: 100%; } /* the two drop-downs share a row */
  .search { width: auto; flex: 1 1 100%; min-width: 0; }
  .filters select, .search, .link { min-height: 44px; box-sizing: border-box; }
  .work { padding: 8px; }
  .work-head select { min-height: 44px; box-sizing: border-box; }
  .split.withItem { grid-template-columns: minmax(0, 1fr); }
  .listwrap { overflow: visible; }
  .actions { flex-wrap: wrap; }
  .actions button { min-height: 44px; box-sizing: border-box; }
  .goal-chip { min-height: 44px; box-sizing: border-box; }
  .chip-x { min-width: 36px; min-height: 36px; }
}
</style>
