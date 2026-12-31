<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import HostRunChips from '../components/HostRunChips.vue';
import { hostTasksOf, type HostTask } from '../../../shared/hostTasks';
import { usePoll } from '../usePoll';
import type { BoardCard, BoardClearFilter, BoardList, ConnectionAttention } from '../../../shared/coreTypes';
import { confirmDialog, confirmState, type ConfirmState } from '../confirm';
import type { YawbleApi } from '../../../shared/ipc';
import { errorText, resolveApi } from '../api';
import { displayName } from '../faces/faces';
import BoardCardItem from './BoardCardItem.vue';
import CardPanel from './CardPanel.vue';
import { inLane } from './cards';
import { ClearedPage, DonePage, listBoard, listCleared, listClearedUpTo } from './boardPages';
import LoadingNote from '../components/LoadingNote.vue';
import BusyLabel from '../components/BusyLabel.vue';
import NetworkAsks from '../components/NetworkAsks.vue';
import ToolAsks from '../components/ToolAsks.vue';
import FolderAsks from '../components/FolderAsks.vue';
import ProgramAsks from '../components/ProgramAsks.vue';
import DeliverableExpiryAsks from '../components/DeliverableExpiryAsks.vue';
import NeedsYouEntries from '../components/NeedsYouEntries.vue';
import RunLimitDialog from '../components/RunLimitDialog.vue';
import { useBusy } from '../busy';
import { useNarrow, useSwipe } from '../narrowScreen';
import { openDeliverablesPage } from '../deliverables/page';

/**
 * THE BOARD: every team's cards in four lanes - To Do, In Progress, Needs You, Done - newest change first in each.
 * A card is one member's piece of a deliverable (or a piece the Manager planned and has not given out yet). Filters by
 * team and member, a search box over what is shown, the backlog, and a card's panel on the right.
 * Done shows its newest cards with "Show more"; its number (header, phone tab, the top right total) is every finished
 * card the filters match, listed or not. Done's Clear asks once and clears all of those from the board; nothing is
 * deleted, "Show cleared" lists them dimmed with Restore, in pages with a search, and a cleared card moved out of Done
 * shows again by itself. An older core (no doneMark) clears only the Done cards shown, without asking.
 */
const props = defineProps<{ api?: YawbleApi; pollMs?: number; teamId?: string | null; cardId?: string | null; lane?: string | null }>();
const emit = defineEmits<{ openTeam: [teamId: string]; backlog: []; connections: []; cardShown: []; laneShown: [] }>();
const api = resolveApi(props.api);

const board = ref<BoardList | null>(null);
const error = ref<string | null>(null);
const team = ref<string>('');
const member = ref<string>('');
const search = ref('');
const openCard = ref<number | string | null>(null);
// A card alert opens the board with its card open; the page then forgets the request.
watch(() => props.cardId, (id) => { if (id != null) { openCard.value = id; emit('cardShown'); } }, { immediate: true });
const panel = ref<InstanceType<typeof CardPanel> | null>(null);
const poll = usePoll(() => Promise.all([load(), loadReconnect(), loadLimit()]), props.pollMs ?? 2000, { autoStart: false, immediate: false });

/**
 * Member names seen on cards, as team and name. A core that narrows Done to the member or search filter sends fewer
 * names then, so what an unfiltered answer showed is kept: the member list never shrinks because of a filter.
 */
const known = shallowRef<{ team: string; member: string }[]>([]);
function remember(cards: BoardCard[], ofTeam: string, narrowed: boolean) {
  // An unfiltered answer replaces what is known for the teams it covers; a narrowed one only adds.
  const kept = narrowed ? known.value : known.value.filter((k) => ofTeam && k.team !== ofTeam);
  const all = new Map(kept.map((k) => [`${k.team}\n${k.member}`, k]));
  for (const c of cards) if (c.member) all.set(`${c.team}\n${c.member}`, { team: c.team, member: c.member });
  known.value = [...all.values()];
}
const members = computed(() => {
  const set = new Set<string>();
  for (const k of known.value) if (!team.value || k.team === team.value) set.add(k.member);
  // A member whose host run goes may be filtered to as well (its run shows in In Progress).
  for (const r of hostRuns.value) if (r.member && (!team.value || r.team === team.value)) set.add(r.member);
  if (member.value) set.add(member.value);
  return [...set].sort();
});
function matches(c: BoardCard): boolean {
  const q = search.value.trim().toLowerCase();
  return (!team.value || c.team === team.value) && (!member.value || c.member === member.value)
    && (!q || `${c.title} ${c.body} ${c.item ?? ''} ${c.member ?? ''} ${c.team}`.toLowerCase().includes(q));
}

/** A core that sends doneMark narrows Done itself, counts what matches and can clear it all. */
const marks = computed(() => board.value?.doneMark !== undefined);
/** The team the answer on screen was asked for (the answer does not say it). */
const boardTeam = ref('');
/** Such a core's Done cards and total are those of the filters now set. */
const doneCurrent = computed(() => {
  const f = board.value?.doneFilter;
  return marks.value && !!f && boardTeam.value === team.value
    && (f.member ?? '').toLowerCase() === member.value.toLowerCase() && (f.q ?? '') === search.value.trim();
});
/** The answer on screen is for other filters: its counts are not these filters' and Done cannot be cleared yet. */
const donePending = computed(() => marks.value && !doneCurrent.value);
// The page does not filter Done again once the core has: its search reads more than the page holds.
const shown = computed(() => (board.value?.cards ?? []).filter((c) => (c.lane === 'done' && doneCurrent.value) || matches(c)));
const shownDone = computed(() => inLane(shown.value, 'done'));

/** The core's total is that of the cards these filters mean (an older core's ignores the member and search filters). */
const totalFits = computed(() => (marks.value ? doneCurrent.value
  : !member.value && !search.value.trim() && boardTeam.value === team.value));
/** Done's number: the core's total when it fits, else the cards listed (older core); null while it is not known. */
const doneNumber = computed<number | null>(() => {
  if (donePending.value) return null;
  const total = board.value?.doneTotal;
  return total != null && totalFits.value ? total : shownDone.value.length;
});
const fmt = (n: number) => n.toLocaleString('en-US');
/** Said above the Done cards when they are not all of what Done's number, or its filters, mean. */
const doneNote = computed(() => {
  const b = board.value;
  if (!b || b.doneTotal == null || donePending.value) return '';
  const listed = shownDone.value.length;
  if (!totalFits.value) return b.doneMore ? 'Counts only the loaded cards.' : '';
  return b.doneTotal > listed ? `Showing the newest ${fmt(listed)} of ${fmt(b.doneTotal)}` : '';
});
const filtered = computed(() => !!(team.value || member.value || search.value.trim()));

const cardsWord = (n: number) => `${fmt(n)} finished card${n === 1 ? '' : 's'}`;
const clearShown = computed(() => (marks.value ? (board.value?.doneTotal ?? 0) > 0 : shownDone.value.length > 0));
const clearTitle = computed(() => {
  if (!marks.value) return `Hide the ${shownDone.value.length} card${shownDone.value.length === 1 ? '' : 's'} shown in Done from the board; nothing is deleted`;
  const n = doneNumber.value;
  if (n === null) return 'Done is still loading for these filters';
  return `Clear ${filtered.value ? 'the' : 'all'} ${cardsWord(n)}${filtered.value ? ' matching the filters' : ''} from the board; nothing is deleted`;
});

/**
 * Done shows its newest cards; "Show more" raises the cap by a page, kept across polls while the view is open.
 */
const doneLimit = ref(DonePage);
const doneMore = computed(() => !!board.value?.doneMore);
const doneMoreTitle = computed(() => {
  const total = board.value?.doneTotal;
  const n = inLane(board.value?.cards ?? [], 'done').length;
  return total != null ? `Showing the newest ${fmt(n)} of ${fmt(total)} done cards; show ${DonePage} more` : `Show ${DonePage} more done cards`;
});
function showMoreDone() { doneLimit.value += DonePage; void load(); }

/**
 * Cleared Done cards (hidden from the board, not deleted). The poll reads only their count (for the team filter);
 * the list itself is read in pages, newest first, when Show cleared opens, its search changes, "Show more" is pressed
 * or the board changes - never on every poll.
 */
const showCleared = ref(false);
const cleared = ref<BoardCard[]>([]);
const clearedNext = ref<string | null>(null);
const clearedQ = ref('');
const clearedLoading = ref(false);
const clearedCount = computed(() => board.value?.clearedCount ?? 0);
const clearedLabel = computed(() => `${showCleared.value ? 'Hide' : 'Show'} cleared (${fmt(clearedCount.value)})`);
/** Each read of the cleared list gets a number; an answer that is not the latest one is dropped. */
let clearedRead = 0;
/**
 * Reads the cleared list again: from page one (a new search or team), or as many as it shows now (after the board
 * changed, so pages already read stay), or the next page after what it shows (more).
 */
async function loadCleared(how: 'first' | 'refresh' | 'more') {
  if (!showCleared.value) return;
  const read = ++clearedRead;
  const before = how === 'more' ? clearedNext.value ?? undefined : undefined;
  if (how === 'more' && (before === undefined || clearedLoading.value)) return; // a read under way decides what comes next
  clearedLoading.value = true;
  const current = () => read === clearedRead && showCleared.value;
  try {
    const params = { team: team.value || undefined, q: clearedQ.value.trim() || undefined };
    // A refresh reads page after page (the core caps each) until the list is as long as it was.
    const page = how === 'refresh'
      ? await listClearedUpTo(api, params, Math.max(ClearedPage, cleared.value.length), current)
      : await listCleared(api, { ...params, limit: ClearedPage, before });
    if (!page || !current()) return;
    cleared.value = how === 'more' ? [...cleared.value, ...page.cards.filter((c) => !cleared.value.some((o) => o.id === c.id))] : page.cards;
    clearedNext.value = page.next;
    error.value = null;
  } catch (e) {
    if (read === clearedRead) error.value = errorText(e);
  } finally {
    if (read === clearedRead) clearedLoading.value = false;
  }
}
function toggleCleared() {
  showCleared.value = !showCleared.value;
  clearedRead++; // an answer still on its way is for the list as it was
  clearedLoading.value = false;
  cleared.value = [];
  clearedNext.value = null;
  clearedQ.value = '';
  if (showCleared.value) void loadCleared('first');
}
/** The search box sends its words to the core once typing pauses, and the list starts again from page one. */
const ClearedSearchMs = 300;
let searchTimer: ReturnType<typeof setTimeout> | null = null;
function onClearedSearch() {
  if (searchTimer) clearTimeout(searchTimer);
  searchTimer = setTimeout(() => { searchTimer = null; void loadCleared('first'); }, ClearedSearchMs);
}
/** The board's search as sent to the core for Done: once typing pauses. */
const sentQ = ref('');
let doneSearchTimer: ReturnType<typeof setTimeout> | null = null;
function stopDoneSearch() { if (doneSearchTimer) clearTimeout(doneSearchTimer); doneSearchTimer = null; }
watch(search, (s) => {
  stopDoneSearch();
  if (s.trim() === sentQ.value) return;
  doneSearchTimer = setTimeout(() => { doneSearchTimer = null; sentQ.value = search.value.trim(); }, ClearedSearchMs);
});
watch([team, member, sentQ], () => { void load(); });
watch(team, () => { void loadCleared('first'); });
// The last cleared card restored (here or elsewhere): nothing is left to list, so the list closes.
watch(clearedCount, (n) => { if (n === 0 && showCleared.value) toggleCleared(); });

// Clear (Done) and Restore await the core: held with a spinner until it answers.
const work = useBusy();
/** After an action: the core's board.changed reloads the view; without events (an older bridge) reload here. */
function afterAction() { if (!api.onEvent) boardChanged(); }
/** The board changed (a clear, a restore, a card moved): the board and, when it is open, the cleared list. */
function boardChanged() { void load(); void loadCleared('refresh'); }
function clearDone() {
  if (marks.value) void askClearAll();
  else void work.run('clear', doClearDone);
}
/** The question of "Clear" while it is open; leaving the view takes it away unless its action goes. */
let asked: ConfirmState | null = null;
/**
 * A core with doneMark: asks once, then clears every finished card the filters match, listed or not. The number, the
 * filters and the mark are those of the moment the question opens, so a card that arrives meanwhile stays.
 */
async function askClearAll() {
  const b = board.value;
  const n = doneNumber.value;
  if (!b?.doneMark || !n) return;
  const filter: BoardClearFilter = {
    team: team.value || undefined, member: member.value || undefined, q: search.value.trim() || undefined, upTo: b.doneMark,
  };
  const only = filtered.value ? ' Only the cards matching the filters are cleared.' : '';
  const answer = confirmDialog({
    message: `Clear ${cardsWord(n)} from the board?${only} Nothing is deleted; Show cleared lists ${n === 1 ? 'it' : 'them'}.`,
    okLabel: 'Clear', busyLabel: 'Clearing…',
    run: async () => { await api.call('board.clearDone', { filter }); afterAction(); },
  });
  asked = confirmState.value;
  await answer;
}
/** An older core: the Done cards on screen, by id. */
async function doClearDone() {
  // Exactly the Done cards on screen: never ones the filters hide, nor ones that arrived since the last load.
  const ids = shownDone.value.map((c) => c.id);
  if (!ids.length) return;
  try {
    await api.call('board.clearDone', { ids });
    afterAction();
  } catch (e) { error.value = errorText(e); }
}
const restore = (id: number) => work.run(`restore-${id}`, () => doRestore(id));
async function doRestore(id: number) {
  try {
    await api.call('board.restore', { id });
    afterAction();
  } catch (e) { error.value = errorText(e); }
}

/** One board.list at a time: a call asked for while one runs (the poll, an event) becomes one more call after it. */
let loading: Promise<void> | null = null;
let again = false;
function load(): Promise<void> {
  if (loading) { again = true; return loading; }
  loading = (async () => {
    do {
      again = false;
      try {
        const askedTeam = team.value;
        const narrow = { member: member.value, q: sentQ.value };
        const list = await listBoard(api, {
          team: askedTeam || undefined, doneLimit: doneLimit.value > DonePage ? doneLimit.value : undefined,
          doneMember: narrow.member || undefined, doneQ: narrow.q || undefined,
        });
        // An older core may still send cleared cards with the rest: they never show on the board.
        board.value = { ...list, cards: list.cards.filter((c) => !c.clearedAt) };
        boardTeam.value = askedTeam;
        remember(board.value.cards, askedTeam, list.doneMark !== undefined && !!(narrow.member || narrow.q));
        error.value = null;
        if (props.teamId != null && team.value === '' && !loadedOnce) team.value = board.value.teams.find((t) => t.id === props.teamId)?.name ?? '';
        loadedOnce = true;
      } catch (e) { error.value = errorText(e); }
    } while (again);
  })().finally(() => { loading = null; });
  return loading;
}
let loadedOnce = false;

/** Connections a service refused: they need the person, so they sit in Needs You (on the computer only; a remote view has none). */
const reconnect = ref<ConnectionAttention[]>([]);
async function loadReconnect() {
  if (api.remote) return;
  try { reconnect.value = await api.call('integrations.connectionAttention', {}); }
  catch { reconnect.value = []; } // an older core: nothing to show
}
let off: (() => void) | null = null;
/** Network asks shown in Needs You (NetworkAsks loads and answers them; the lane's count adds them). */
const networkAsks = ref(0);
/** Tool asks shown in Needs You (ToolAsks loads and answers them; the lane's count adds them). */
const toolAsks = ref(0);
/** Folder asks shown in Needs You (FolderAsks loads and answers them; the lane's count adds them). */
const folderAsks = ref(0);
/** Requests to run a program on this computer shown in Needs You (ProgramAsks loads and answers them; the lane's count adds them). */
const programAsks = ref(0);
/** Deliverables that wait on the person and will expire within a day, shown in Needs You with Extend. */
const expiryAsks = ref(0);
/** Stalled and blocked-on-the-person deliverables shown in Needs You (NeedsYouEntries loads and answers them). */
const entryAsks = ref(0);

function clear() { stopDoneSearch(); team.value = ''; member.value = ''; search.value = ''; sentQ.value = ''; }
/** The Deliverables page, filtered to the team the board shows (all teams when it shows every team). */
function openDeliverables() { openDeliverablesPage({ teamId: board.value?.teams.find((t) => t.name === team.value)?.id ?? null }); }

/** The global run limit, shown with In Progress's count ("3 of 8"); its number opens a small dialog to change it. */
const runLimit = ref<number | null>(null);
const editLimit = ref(false);
/** The host runs going now (read with the run limit): In Progress shows those of the team and member filtered to. */
const hostRuns = shallowRef<HostTask[]>([]);
async function loadLimit() {
  try {
    const o = await api.call('app.overview');
    runLimit.value = o.slots.limit;
    const runs = hostTasksOf(o); // null: the core could not read them; the chips stay as they were
    if (runs && JSON.stringify(runs) !== JSON.stringify(hostRuns.value)) hostRuns.value = runs;
  } catch { /* keeps what it showed */ }
}
const shownRuns = computed(() => hostRuns.value.filter((r) => (!team.value || r.team === team.value) && (!member.value || r.member === member.value)));

/** A lane's count: its cards shown, and in Needs You what else needs the person. */
const laneCount = (id: string) => inLane(shown.value, id).length + (id === 'blocked' ? reconnect.value.length + networkAsks.value + toolAsks.value + folderAsks.value + programAsks.value + expiryAsks.value + entryAsks.value : 0);
/** A lane's count as written: Done's is its number (doneNumber), "…" while that is not known. */
function countText(id: string): string {
  if (id !== 'done') return String(laneCount(id));
  return doneNumber.value === null ? '…' : fmt(doneNumber.value);
}
/** The top right: the other lanes' cards shown and Done's number. */
const allCount = computed(() => (doneNumber.value === null ? null : shown.value.filter((c) => c.lane !== 'done').length + doneNumber.value));

// A phone: one lane at a time, chosen with the lane tabs (each with its count) or by swiping left or right.
// The other lanes stay mounted (hidden), so Needs You's asks keep counting.
const phone = useNarrow();
const lane = ref<string>(props.lane ?? 'todo');
// Sent to a lane (the bell's Needs You row, the Monitor's "Open Needs you"): a phone shows it at once.
// The request is handed back at once, so asking for the same lane again (after a swipe away) is a new request.
watch(() => props.lane, (id) => { if (id) { lane.value = id; emit('laneShown'); } }, { immediate: true });
const laneIds = computed(() => board.value?.lanes.map((l) => l.id as string) ?? []);
const activeLane = computed(() => (laneIds.value.includes(lane.value) ? lane.value : laneIds.value[0] ?? 'todo'));
function stepLane(direction: -1 | 1) {
  const ids = laneIds.value;
  const at = ids.indexOf(activeLane.value);
  const to = at - direction; // a swipe to the left (-1) shows the next lane
  if (at >= 0 && to >= 0 && to < ids.length) lane.value = ids[to]!;
}
const swipe = useSwipe(stepLane);

onMounted(() => {
  void load();
  void loadReconnect();
  void loadLimit();
  off = api.onEvent?.((e) => {
    if (e.event === 'connections.changed') void loadReconnect();
    else if (e.event === 'board.changed') boardChanged(); // cleared or restored (here or in another view)
  }) ?? null;
  poll.start();
});
onBeforeUnmount(() => {
  off?.();
  if (searchTimer) clearTimeout(searchTimer);
  stopDoneSearch();
  if (asked && confirmState.value === asked && !asked.busy) asked.resolve(false);
});
</script>

<template>
  <div class="board-place" :class="{ phone, 'card-open': openCard !== null }" data-test="board">
    <div class="board-main">
      <h2 class="page-title">Kanban board</h2>
      <div class="filters">
        <select v-model="team" data-test="board-team" @change="member = ''"><option value="">All teams</option><option v-for="t in board?.teams ?? []" :key="t.id" :value="t.name">{{ t.name }}</option></select>
        <select v-model="member" data-test="board-member"><option value="">Everyone</option><option v-for="m in members" :key="m" :value="m">{{ displayName(m) }}</option></select>
        <input v-model="search" type="search" placeholder="Search cards" data-test="board-search" />
        <button v-if="filtered" class="link" data-test="board-clear" @click="clear">Clear</button>
        <span class="grow" />
        <span class="muted small" data-test="board-count">{{ allCount === null ? '…' : fmt(allCount) }} card{{ allCount === 1 ? '' : 's' }}</span>
        <button data-test="board-backlog" @click="emit('backlog')">Backlog</button>
        <button data-test="board-deliverables" :title="team ? `${team}'s deliverables` : 'Every team\'s deliverables'" @click="openDeliverables">Deliverables</button>
      </div>
      <p v-if="error" class="error" data-test="board-error">{{ error }}</p>
      <LoadingNote v-if="!board && !error" text="Loading the board…" />
      <nav v-if="board && phone" class="lane-tabs" role="tablist" aria-label="Lanes" data-test="lane-tabs">
        <button v-for="l in board.lanes" :key="l.id" type="button" role="tab" class="lane-tab" :class="[`lane-${l.id}`, { on: activeLane === l.id }]"
          :aria-selected="activeLane === l.id" :data-test="`lane-tab-${l.id}`" @click="lane = l.id">
          <span class="lname">{{ l.label }}</span><span class="count" data-test="lane-tab-count">{{ countText(l.id) }}</span>
        </button>
      </nav>
      <div v-if="board" class="lanes" data-test="board-lanes" @pointerdown="phone && swipe.down($event)" @pointerup="phone && swipe.up($event)" @pointercancel="swipe.cancel()">
        <section v-for="l in board.lanes" v-show="!phone || activeLane === l.id" :key="l.id" class="lane" :class="`lane-${l.id}`" :data-test="`lane-${l.id}`">
          <header><span class="lname">{{ l.label }}</span>
            <span v-if="l.id === 'in-progress' && runLimit !== null" class="count" data-test="lane-in-progress-count"
              :title="`${laneCount(l.id)} in progress; the global run limit is ${runLimit}`">{{ laneCount(l.id) }} of <button type="button" class="link limit-link"
                data-test="run-limit-link" title="Change the global run limit" @click="editLimit = true">{{ runLimit }}</button></span>
            <span v-else class="count">{{ countText(l.id) }}</span>
            <button v-if="l.id === 'done' && clearShown" class="link small clear-done" data-test="board-clear-done"
              :title="clearTitle" :disabled="work.is('clear') || donePending" :aria-busy="work.is('clear')" @click="clearDone"><BusyLabel :busy="work.is('clear')" text="Clearing…">Clear</BusyLabel></button></header>
          <p v-if="l.id === 'done' && doneNote" class="done-note" data-test="board-done-note">{{ doneNote }}</p>
          <div v-if="l.id === 'blocked' && reconnect.length" class="cards reconnect">
            <button v-for="c in reconnect" :key="c.id" class="reconnect-card" :data-test="`needs-reconnect-${c.id}`" @click="emit('connections')">
              <b>The connection {{ c.name }} needs reconnecting</b>
              <span v-if="c.reason" class="small muted">{{ c.reason }}</span>
              <span class="small">{{ c.where }}</span>
            </button>
          </div>
          <!-- In Progress: the host runs going now (running or queued), each opening its live view. -->
          <div v-if="l.id === 'in-progress' && shownRuns.length" class="host-runs-box" data-test="board-host-runs">
            <span class="small muted">Host runs on this computer</span>
            <HostRunChips :runs="shownRuns" :with-team="!team" />
          </div>
          <ProgramAsks v-if="l.id === 'blocked' && api" class="cards reconnect" :api="api" :poll-ms="pollMs" :team="team" :member="member" @count="programAsks = $event" />
          <NetworkAsks v-if="l.id === 'blocked'" class="cards reconnect" :api="api" :poll-ms="pollMs" :team="team" :member="member" @count="networkAsks = $event" />
          <ToolAsks v-if="l.id === 'blocked'" class="cards reconnect" :api="api" :poll-ms="pollMs" :team="team" :member="member" @count="toolAsks = $event" />
          <FolderAsks v-if="l.id === 'blocked'" class="cards reconnect" :api="api" :poll-ms="pollMs" :team="team" :member="member" @count="folderAsks = $event" />
          <DeliverableExpiryAsks v-if="l.id === 'blocked'" class="cards reconnect" :api="api" :cards="board.cards" :team="team" @count="expiryAsks = $event" />
          <NeedsYouEntries v-if="l.id === 'blocked'" class="cards reconnect" :api="api" :poll-ms="pollMs" :team="team" @count="entryAsks = $event" />
          <TransitionGroup tag="div" name="card" class="cards">
            <BoardCardItem v-for="c in inLane(shown, l.id)" :key="c.id" :card="c" :selected="openCard === c.id" @open="openCard = c.id" />
          </TransitionGroup>
          <p v-if="!inLane(shown, l.id).length && !(l.id === 'blocked' && (reconnect.length || networkAsks || toolAsks || folderAsks || programAsks || expiryAsks || entryAsks))" class="none">{{ l.id === 'blocked' ? 'Nothing needs you.' : l.id === 'done' && donePending ? 'Loading…' : 'No cards.' }}</p>
          <button v-if="l.id === 'done' && doneMore" type="button" class="link small show-more" data-test="board-done-more"
            :title="doneMoreTitle" @click="showMoreDone">Show more</button>
          <template v-if="l.id === 'done' && clearedCount > 0">
            <button type="button" class="link small show-cleared" data-test="board-show-cleared" :aria-expanded="showCleared" @click="toggleCleared">{{ clearedLabel }}</button>
            <div v-if="showCleared" class="cleared-box" data-test="board-cleared">
              <input v-model="clearedQ" type="search" class="cleared-search" placeholder="Search cleared cards" aria-label="Search cleared cards"
                data-test="board-cleared-search" @input="onClearedSearch" />
              <div class="cards cleared">
                <div v-for="c in cleared" :key="c.id" class="cleared-card" :data-test="`cleared-card-${c.id}`">
                  <BoardCardItem :card="c" :selected="openCard === c.id" @open="openCard = c.id" />
                  <button type="button" class="link small" :data-test="`board-restore-${c.id}`" title="Show this card on the board again"
                    :disabled="work.is(`restore-${c.id}`)" :aria-busy="work.is(`restore-${c.id}`)" @click="restore(c.id)"><BusyLabel :busy="work.is(`restore-${c.id}`)" text="Restoring…">Restore</BusyLabel></button>
                </div>
              </div>
              <LoadingNote v-if="clearedLoading && !cleared.length" text="Loading cleared cards…" />
              <p v-else-if="!clearedLoading && !cleared.length" class="none" data-test="board-cleared-none">{{ clearedQ.trim() ? 'No cleared cards match.' : 'No cleared cards.' }}</p>
              <button v-if="clearedNext !== null" type="button" class="link small show-more" data-test="board-cleared-more"
                :disabled="clearedLoading" :aria-busy="clearedLoading" @click="loadCleared('more')"><BusyLabel :busy="clearedLoading" text="Loading…">Show more</BusyLabel></button>
            </div>
          </template>
        </section>
      </div>
      <p v-if="board && !board.cards.length && !member && !search.trim() && !donePending" class="hint muted" data-test="board-empty">
        Cards appear here as your teams work: one per member per piece of work. Put work in the Backlog and dispatch it to a
        team, or tell a team's Manager what you want, and its Manager plans the cards.
      </p>
    </div>
    <RunLimitDialog v-if="editLimit" :api="api" @close="editLimit = false" @changed="runLimit = $event" />
    <CardPanel v-if="openCard !== null && board" ref="panel" :id="openCard" :lanes="board.lanes" :api="api"
      @close="openCard = null" @changed="load" @open-team="emit('openTeam', $event)" />
  </div>
</template>

<style scoped>
.board-place { display: flex; height: 100%; min-height: 0; }
.board-main { flex: 1; min-width: 0; display: flex; flex-direction: column; padding: 4px 20px 16px; overflow: hidden; }
.filters { display: flex; gap: 8px; align-items: center; padding: 6px 0 12px; flex-wrap: wrap; }
.filters select, .filters input { font: inherit; font-size: 13px; padding: 5px 8px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.filters input { width: 220px; }
.link { border: 0; background: transparent; color: var(--accent); }
.grow { flex: 1; }
.lanes { flex: 1; min-height: 0; display: grid; grid-template-columns: repeat(4, minmax(170px, 1fr)); gap: 12px; overflow-x: auto; }
.lane { display: flex; flex-direction: column; min-height: 0; background: var(--side); border: 1px solid var(--line-soft); border-radius: 12px; }
.lane header { display: flex; align-items: center; gap: 8px; padding: 10px 12px 8px; }
.lname { font-weight: 700; font-size: 13px; }
.limit-link { font-size: inherit; padding: 0; min-height: 0; text-decoration: underline; }
.count { font-size: 12px; color: var(--muted); background: var(--surface); border: 1px solid var(--line); border-radius: 10px; padding: 0 7px; }
.lane-blocked .lname { color: var(--warn-edge); }
.cards { display: flex; flex-direction: column; gap: 8px; padding: 0 10px 10px; overflow-y: auto; }
.none { color: var(--muted); font-size: 12.5px; padding: 0 12px 12px; margin: 0; }
.done-note { flex: none; color: var(--muted); font-size: 12px; padding: 0 12px 6px; margin: 0; }
.clear-done { margin-left: auto; padding: 0 2px; color: var(--muted); }
.clear-done:hover { color: var(--accent); }
.show-cleared { align-self: flex-start; padding: 0 12px 10px; color: var(--muted); }
.show-cleared:hover { color: var(--accent); }
.show-more { align-self: flex-start; padding: 0 12px 10px; }
.cleared-box { display: flex; flex-direction: column; min-height: 0; }
.cleared-search { font: inherit; font-size: 12.5px; margin: 0 10px 8px; padding: 4px 8px; border: 1px solid var(--line); border-radius: 8px; background: var(--surface); }
.cleared-card { display: flex; flex-direction: column; align-items: flex-end; gap: 2px; }
.cleared-card > :first-child { opacity: .55; align-self: stretch; }
.cleared-card > :first-child:hover { opacity: .85; }
.reconnect { overflow: visible; }
.host-runs-box { display: flex; flex-direction: column; gap: 4px; padding: 0 10px 10px; }
.reconnect-card { display: flex; flex-direction: column; gap: 3px; text-align: left; font: inherit; font-size: 12.5px; padding: 8px 10px; border: 1px solid var(--warn-edge-soft); border-left: 3px solid var(--warn-edge); border-radius: 10px; background: var(--surface); cursor: pointer; }
.hint { max-width: 640px; font-size: 13px; }
.muted { color: var(--muted); }
.small { font-size: 12px; }
.error { color: var(--bad); }
.card-move { transition: transform .35s ease; }
.card-enter-from, .card-leave-to { opacity: 0; transform: translateY(6px); }
.card-enter-active, .card-leave-active { transition: all .25s ease; }
.card-leave-active { position: absolute; }
@media (prefers-reduced-motion: reduce) { .card-move, .card-enter-active, .card-leave-active { transition: none; } }
.page-title { margin: 0 0 8px; font-size: 22px; }
.lane-tabs { display: none; }
/* A phone: one column, one lane at a time under the lane tabs (swiped left or right), the card's panel over
   the whole board, tap targets 44 px. */
@media (max-width: 759.98px) {
  .board-main { padding: 4px 10px 10px; }
  .filters { gap: 6px; }
  .filters select, .filters input { min-height: 44px; box-sizing: border-box; }
  .filters input { width: auto; flex: 1 1 100%; order: -1; }
  .filters button { min-height: 44px; }
  .lane-tabs { display: flex; gap: 4px; overflow-x: auto; padding: 0 0 8px; flex: none; }
  .lane-tab { flex: 1 0 auto; display: inline-flex; align-items: center; justify-content: center; gap: 6px; min-height: 44px; padding: 0 10px;
    border: 1px solid var(--line); border-radius: 10px; background: var(--surface); font-size: 13px; }
  .lane-tab.on { border-color: var(--accent); background: color-mix(in srgb, var(--accent) 10%, var(--surface)); }
  .lane-tab.lane-blocked .lname { color: var(--warn-edge); }
  .lanes { display: flex; flex-direction: column; overflow: hidden; touch-action: pan-y; }
  .lane { flex: 1 1 0; }
  .lane header { display: none; }
  .lane-done header { display: flex; justify-content: flex-end; padding: 6px 12px 0; }
  .lane-done header .lname, .lane-done header .count { display: none; }
  .cards { padding-top: 10px; }
  .clear-done, .show-cleared, .show-more, .cleared-card .link, .cleared-search { min-height: 44px; box-sizing: border-box; }
  .board-place.card-open > .board-main { display: none; }
}
</style>
