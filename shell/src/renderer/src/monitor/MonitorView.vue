<script setup lang="ts">
import type { TeamUid, Ident } from '../../../shared/coreTypes';
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { cardText, headerText, headline, loadUsageHolds, usageHolds } from '../usageHolds';
import { noteChangeEvents, OVERVIEW_CHANGED, setIfChanged, TEAMS_CHANGED, usePoll } from '../usePoll';
import { deliverableTime, MONITOR_READ_WEB, type DeliverableItem, type DeliverableSummary } from '../../../shared/coreTypes';
import type { YawbleApi } from '../../../shared/ipc';
import { openDeliverablesPage, deliverableItems } from '../deliverables/page';
import { FOLDER_ASKS_CHANGED } from '../folderAsks';
import { resolveApi } from '../api';
import { readReadWebGroup } from '../readWeb';
import { MonitorModel, spaced, teamKey, type ActivityRow, type NeedYouItem, type TeamSnapshot } from './model';
import { openCommit } from '../commitView';
import { MonitorScene, type SceneHover } from './scene';
import { stateColor } from './palette';
import { DefaultDensity, isDefaultLayout, readDensity, readLayout, writeDensity, writeLayout, type Density, type LayoutSettings } from './layout';
import { MonitorSound, readSound, writeSound } from './sound';
import Timeline from './Timeline.vue';
import LoadingNote from '../components/LoadingNote.vue';
import { heavyLine } from '../heavyLease';
import { useNarrow } from '../narrowScreen';
import { MaxWindowMinutes, Speeds, timeOf, Windows } from './timeline';
import { entryTime, deliverableLabel, deliverableLook, DeliverablesShown } from './deliverables';
import { catchUp, useReplay } from './useReplay';
import { readYouAsks, useYouPlacement } from './youNode';
import { membersReader } from './readMembers';
import YouTip from './YouTip.vue';
import HoverTip from './HoverTip.vue';
import MonitorLegend from './MonitorLegend.vue';
import ActivityList from './ActivityList.vue';
import MonitorSettings from './MonitorSettings.vue';
import HostRunChips from '../components/HostRunChips.vue';
import { hostTasksOf, type HostTask } from '../../../shared/hostTasks';
import { byMemory, createRunUsagePoll, heavyRuns, RunUsageShown, usageKey, usageLine, type RunUsage } from './runUsage';

/**
 * The Monitor: every team and its members live on one dark wall (scene.ts), with the counts, the legend, the timeline
 * and the activity list. Snapshots are polled; the bus feed (monitor.messages), the step feed (monitor.steps) and the
 * code events (monitor.codeEvents) bring what happens between them. Clicking the timeline replays from that moment in
 * a model of its own (useReplay.ts), until it catches up or the person presses Live. A click on a hub focuses that
 * team; a click on the You node opens Needs you; the cog holds the density, the forces and (on a phone) the sound.
 */
const props = defineProps<{ api?: YawbleApi; pollMs?: number }>();
const emit = defineEmits<{
  openTeam: [teamId: TeamUid]; openTerminal: [teamId: TeamUid, memberId: number];
  /** The You node was clicked: the app opens what needs the person (the Board's Needs You). */
  openNeedsYou: [];
}>();
const api = resolveApi(props.api);

const canvas = ref<HTMLCanvasElement | null>(null);
const live = new MonitorModel();
let scene: MonitorScene | null = null;
const teams = shallowRef<TeamSnapshot[]>([]);
const activity = shallowRef<ActivityRow[]>([]);
// The timeline (rows, steps, code events), how far back it shows, and the replay.
const {
  rows, steps, events, windowMinutes, now, mode, speed, playhead, windowFrom, replayClock, shownModel,
  setWindow, rowState, feed, stepFeed, codeFeed, keepWindow, startReplay, goLive, setSpeed, startFrames, stopFrames,
} = useReplay({ api, live, teams, activity, scene: () => scene });
// The legend along the bottom of the wall: collapsed by default (a "Legend" toggle), the choice remembered.
const legendOpen = ref((() => { try { return localStorage.getItem('yawble.monitor.legend') === 'open'; } catch { return false; } })());
function toggleLegend() {
  legendOpen.value = !legendOpen.value;
  try { localStorage.setItem('yawble.monitor.legend', legendOpen.value ? 'open' : 'collapsed'); } catch { /* not kept */ }
}
// The camera: Auto fit (fits everything, except for 12 s after the person moves the wall) or Pinned (the zoom and
// position stay where the person left them; Fit fits once and stays pinned). The choice is remembered.
const pinned = ref((() => { try { return localStorage.getItem('yawble.monitor.camera') === 'pinned'; } catch { return false; } })());
function setPinned(on: boolean): void {
  pinned.value = on;
  scene?.setPinned(on);
  try { localStorage.setItem('yawble.monitor.camera', on ? 'pinned' : 'auto'); } catch { /* not kept */ }
}
// The layout forces (the cog beside Pinned, MonitorSettings): multipliers on the wall's forces, applied as they
// change and remembered in this app's storage.
const layout = ref<LayoutSettings>(readLayout());
const layoutOpen = ref(false);
const layoutChanged = computed(() => !isDefaultLayout(layout.value));
function setLayout(next: LayoutSettings): void {
  layout.value = next;
  scene?.setLayout(layout.value);
  writeLayout(layout.value);
}
/** Fit: everything, once; from Auto fit it pins the camera there. */
function fitOnce(): void {
  if (!pinned.value) setPinned(true);
  scene?.fit();
}
/** What the view asks of the scene beyond the camera, each optional: without it the control does nothing on the wall (the view's state is kept). */
interface SceneExtras {
  setFocus?: (teamId: string | number | null) => void;
  setDensity?: (level: Density) => void;
  hitYouNode?: (x: number, y: number) => boolean;
}
const extras = (): SceneExtras | null => scene as unknown as SceneExtras | null;

// Focus: a click on a team zooms the wall to it and dims the rest; Esc, a click on the empty wall or the chip's ×
// leaves. Not kept: the Monitor opens on everything.
const focus = ref<{ id: string | number; name: string } | null>(null);
function setFocus(team: { id: string | number; name: string } | null): void {
  if ((focus.value?.id ?? null) === (team?.id ?? null)) return;
  focus.value = team ? { id: team.id, name: team.name } : null;
  try { extras()?.setFocus?.(team ? team.id : null); } catch { /* the scene could not; the view stays as it was */ }
}
function leaveFocus(): void { setFocus(null); }
/** A pick from the wall: a team's hub focuses that team (a member or a file leaves the focus as it is). */
function onScenePick(key: string | null): void {
  pickSeq++;
  if (key === null || key.startsWith('you')) return;
  picked.value = key;
  if (!key.startsWith('t:')) return;
  const t = teams.value.find((x) => `t:${x.name.toLowerCase()}` === key);
  if (t) setFocus(t);
}
function onKey(e: KeyboardEvent): void {
  if (e.key !== 'Escape' || e.defaultPrevented || !focus.value) return;
  const el = e.target as HTMLElement | null;
  if (el && (el.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName))) return;
  leaveFocus();
}

// A plain click on the wall (pressed and let go within ClickSlopPx, one pointer, and the scene took no pick in
// between): on the You node it opens Needs you; anywhere else empty it leaves the focus.
const ClickSlopPx = 5;
let pickSeq = 0;
let press: { x: number; y: number; seq: number; id: number } | null = null;
let pointersDown = 0;
function canvasPoint(e: PointerEvent): [number, number] {
  const b = canvas.value!.getBoundingClientRect();
  return [e.clientX - b.left, e.clientY - b.top];
}
/** Runs in the capture phase, so before the scene's own pointerdown (which may pick). */
function onWallDown(e: PointerEvent): void {
  if (e.target !== canvas.value) return;
  pointersDown++;
  press = pointersDown === 1 ? { x: e.clientX, y: e.clientY, seq: pickSeq, id: e.pointerId } : null;
}
/** Runs after the scene's pointerup. */
function onWallUp(e: PointerEvent): void {
  if (e.target !== canvas.value) return;
  pointersDown = Math.max(0, pointersDown - 1);
  const p = press;
  press = null;
  if (!p || p.id !== e.pointerId || Math.hypot(e.clientX - p.x, e.clientY - p.y) >= ClickSlopPx) return;
  const [x, y] = canvasPoint(e);
  let you: boolean;
  try { you = extras()?.hitYouNode?.(x, y) === true; } catch { you = false; }
  // On a phone (no hover) a tap shows what is in it first; its button opens Needs you. A desktop click opens it.
  if (you) {
    if (phone.value) { publishCounts(); youOpen.value = !youOpen.value; }
    else emit('openNeedsYou');
    return;
  }
  youOpen.value = false;
  // A click on a commit dot opens its Commit view.
  const h = hover.value;
  if (h?.kind === 'commit' && h.sha && h.team) { openCommit(h.team, h.sha); return; }
  if (p.seq === pickSeq) leaveFocus();
}
function onWallCancel(): void { pointersDown = Math.max(0, pointersDown - 1); press = null; }

// Density: how much of what happens moves on the wall (calm / normal / lively), kept. Reduced motion stands at any.
const density = ref<Density>(readDensity());
function setDensity(level: Density): void {
  density.value = level;
  try { extras()?.setDensity?.(level); } catch { /* the scene could not */ }
  writeDensity(level);
}

// Sound: a quiet tone per kind of event (sound.ts), off unless turned on; kept. Live only, never in a replay.
const sound = new MonitorSound();
const soundOn = ref(readSound());
sound.on = soundOn.value;
function toggleSound(): void {
  soundOn.value = !soundOn.value;
  sound.on = soundOn.value;
  if (soundOn.value) sound.unlock();
  writeSound(soundOn.value);
}

/** A phone: the wall fills the screen, the activity starts collapsed (ActivityList), the controls sit in one compact row. */
const phone = useNarrow();
// The deliverable nodes' labels go by the window being phone-wide, not by the wall's canvas.
watch(phone, (on) => scene?.setPhone?.(on));
const counts = ref({ running: 0, waiting: 0, needYou: 0, members: 0, perMinute: 0 });
/**
 * What waits for the person: the live model's need-you list, the same one the You node counts, so the header's
 * "N need you" is always its length. Published with the counts.
 */
const needYou = shallowRef<NeedYouItem[]>([]);
function publishCounts(): void {
  needYou.value = live.needYouItems();
  counts.value = { ...live.counts(), needYou: needYou.value.length, perMinute: live.perMinute(performance.now()) };
}
/** The heavy-work lease line under the counts (null: hidden, the lease is free and nobody waits). */
const heavy = ref<string | null>(null);
/** The host runs going now, read with the same overview as the counts. */
const hostRuns = shallowRef<HostTask[]>([]);
const hover = ref<SceneHover | null>(null);
// Each running member's run: its processes and memory (runs.processes), read every 5 s while the Monitor shows and
// someone runs; listed under the counts (most memory first, the heavy ones marked) and on a member's hover panel.
const runUsage = shallowRef<RunUsage[]>([]);
const usageRuns = computed(() => byMemory(runUsage.value));
const usageHeavy = computed(() => heavyRuns(runUsage.value));
const usageOf = computed(() => new Map(runUsage.value.map((r) => [usageKey(r.team, r.member), r])));
const hoverUsage = computed(() => {
  const h = hover.value;
  const u = h?.kind === 'member' && h.team ? usageOf.value.get(usageKey(h.team, h.name)) : undefined;
  return u ? { line: usageLine(u), heavy: usageHeavy.value.has(u.runId) } : null;
});
const usagePoll = createRunUsagePoll(api, (runs) => { runUsage.value = runs; }, () => live.counts().running > 0);
// A deliverable node's panel names the backlog item it came from. Looked up (deliverables.list) when a deliverable
// is first hovered, once per deliverable; an older core without deliverables.list names none.
const itemOf = shallowRef(new Map<number, DeliverableItem | null>());
const hoverItem = computed(() => (hover.value?.kind === 'deliverable' && hover.value.deliverable ? itemOf.value.get(hover.value.deliverable.id) ?? null : null));
watch(() => (hover.value?.kind === 'deliverable' ? hover.value.deliverable?.id ?? null : null), async (id) => {
  if (id == null || itemOf.value.has(id)) return;
  itemOf.value = new Map(itemOf.value).set(id, null);
  const got = await deliverableItems(api, { q: `#${id}`, limit: 20 });
  if (got?.items.has(id)) itemOf.value = new Map(itemOf.value).set(id, got.items.get(id)!);
});
// The You node's breakdown (YouTip): shown while it is hovered (a desktop) or after a tap on it (a phone, until the next tap).
const youOpen = ref(false);
const youShown = computed(() => youOpen.value || hover.value?.kind === 'you');
const { measureWall, youTipStyle } = useYouPlacement(canvas, () => scene);
watch(youShown, (shown) => { if (shown) measureWall(); }, { flush: 'sync' });
// The legend opening or closing, and a phone's controls row coming or going, move what the node keeps clear of.
watch([legendOpen, phone], () => { void nextTick(measureWall); });
let wallObserver: ResizeObserver | null = null;
function openNeedsYouFromTip(): void {
  youOpen.value = false;
  emit('openNeedsYou');
}
const picked = ref<string | null>(null);
const clock = ref('');
const error = ref<string | null>(null);
const loaded = ref(false);
let clockTimer: ReturnType<typeof setInterval> | null = null;
let gone = false;
let busy = false;

/** A team's deliverables are fetched again after this long even when the bus brings it nothing. */
const DeliverablePollMs = 5000;
const deliverablesAt = new Map<number, number>();
/** The deliverables the wall shows, per team, for the list read aloud (and the tests): the canvas draws the same. */
const deliverableRows = shallowRef<{ teamId: TeamUid; team: string; list: DeliverableSummary[] }[]>([]);

const waitHead = computed(() => headline(usageHolds.value));
const readMembers = membersReader(api);
// Whether an agent may be writing steps or commits now: a run or an interactive session holds a slot. True until the
// first read, and when the core does not say.
let agentsBusy = true;
async function snapshot() {
  const overview = await api.call('app.overview');
  noteChangeEvents(api, overview);
  agentsBusy = typeof overview.slots?.running !== 'number' || overview.slots.running > 0;
  heavy.value = heavyLine(overview.heavy);
  const runs = hostTasksOf(overview); // null: the core could not read them, so the chips stay as they were
  if (runs && JSON.stringify(runs) !== JSON.stringify(hostRuns.value)) hostRuns.value = runs;
  const next: TeamSnapshot[] = await readMembers(overview.teams);
  live.reconcile(next, performance.now());
  setIfChanged(teams, next); // the same teams and members again draw nothing
  await loadUsageHolds(api);
  scene?.setUsageHolds(usageHolds.value);
  scene?.setTeams(teams.value);
  // A focused team that is gone (deleted, archived) leaves the focus.
  if (focus.value && !next.some((t) => t.id === focus.value!.id)) leaveFocus();
}

/**
 * The deliverables of each team the bus brought something (`news`, team names in lower case), or not fetched for
 * DeliverablePollMs, or all at the start. A team whose call fails keeps what it showed.
 */
async function deliverableFeed(first: boolean, news: Set<string>): Promise<void> {
  const wall = Date.now();
  const due = teams.value.filter((t) => first || news.has(t.name.toLowerCase()) || wall - (deliverablesAt.get(t.id) ?? -Infinity) >= DeliverablePollMs);
  await Promise.all(due.map(async (t) => {
    try {
      const list = await api.call('bus.deliverables', { teamId: t.id, limit: DeliverablesShown });
      deliverablesAt.set(t.id, Date.now());
      live.setDeliverables(t.name, Array.isArray(list) ? list : []);
    } catch { deliverablesAt.set(t.id, Date.now()); }
  }));
  deliverableRows.value = teams.value
    .map((t) => ({ teamId: t.id, team: t.name, list: live.deliverables.get(teamKey(t.name)) ?? [] }))
    .filter((r) => r.list.length);
}

/** The panel's header opens the Deliverables page at the team's deliverables; a row (a deliverable node) at that deliverable. */
function openDeliverable(teamId: TeamUid, deliverable?: Ident) {
  openDeliverablesPage(deliverable !== undefined ? { teamId, deliverable } : { teamId });
}

/**
 * Read the web (monitor.readWeb): each run's requests to each host as ONE activity line, its counts updated in place,
 * never a line per request. Live activity only. Read at the start, while a member runs and once after the last run
 * ends (nothing reads at rest), beside the tick, never holding it. A core without it (older) leaves the Monitor
 * without these lines.
 */
let readWebOff = false;
let readWebBusy = false;
let readWebWasRunning = false;
function readWebFeed(first: boolean): void {
  const running = live.counts().running > 0;
  if (readWebOff || readWebBusy || !(first || running || readWebWasRunning)) return;
  readWebWasRunning = running;
  readWebBusy = true;
  void (async () => {
    try {
      const res = await api.call(MONITOR_READ_WEB, { sinceMinutes: MaxWindowMinutes });
      let grew = false;
      for (const raw of res?.groups ?? []) { const g = readReadWebGroup(raw); if (g && live.applyReadWeb(g)) grew = true; }
      if (grew && shownModel() === live) activity.value = [...live.activity];
    } catch { readWebOff = true; } finally { readWebBusy = false; }
  })();
}

/**
 * The network, tool and folder asks waiting for the person (readYouAsks), read at the start, on network.asksChanged /
 * tools.asksChanged / folder.asksChanged and on a poll, handed to the live model's setAsks, which counts them on the
 * You node and flies a new one to it. Those waiting at the start do not fly.
 */
const AsksPollMs = 5000;
let asksLoading = false;
let asksAgain = false;
let asksFirst = true;
async function loadAsks(): Promise<void> {
  if (asksLoading) { asksAgain = true; return; }
  asksLoading = true;
  try {
    do {
      asksAgain = false;
      const asks = await readYouAsks(api);
      const setAsks = (live as Partial<Pick<MonitorModel, 'setAsks'>>).setAsks;
      if (typeof setAsks !== 'function') return;
      const before = live.effects.length;
      setAsks.call(live, asks, performance.now());
      // Those already waiting when the Monitor opens are counted, not flown in.
      if (asksFirst) live.effects.length = before;
      asksFirst = false;
      if (!asksAgain && mode.value === 'live') publishCounts();
    } while (asksAgain);
  } finally { asksLoading = false; }
}
let offAsks: (() => void) | null = null;

async function tick(first = false) {
  if (busy) return;
  busy = true;
  let ok = true;
  try {
    await snapshot();
    const fr = await feed(first);
    const fs = await stepFeed(first);
    const fe = await codeFeed(first);
    await deliverableFeed(first, new Set(fr.map((r) => r.team.toLowerCase())));
    if (first) catchUp(live, [...fr].sort((a, b) => timeOf(a) - timeOf(b)), fs, fe);
    readWebFeed(first);
    // The need-you items new since the last look fly to the You node and sound, once each; those there when the
    // Monitor opens are counted, not flown.
    live.syncNeedYou(performance.now(), !first);
    keepWindow();
    if (mode.value === 'live') {
      const fx = live.effects.splice(0);
      sound.hear(fx);
      scene?.effects.push(...fx);
    } else live.effects.length = 0;
    if (shownModel() === live) activity.value = [...live.activity];
    error.value = null;
  } catch (e) {
    error.value = e instanceof Error ? e.message : String(e);
    ok = false;
  } finally {
    busy = false;
    loaded.value = true;
    publishCounts();
  }
  return ok; // false slows the poll down
}
// The mount reads first (tick(true), then the asks); both polls start after that.
// From a core that sends change events the wall reads when the bus moves or something app.overview counts changes (a
// new ask among them: its read here plays the ask flying to the You node), and every 15 s beside that. While an agent
// runs it keeps its interval: steps and commits are told of by no event.
const wallPoll = usePoll(() => tick(), props.pollMs ?? 1200,
  { autoStart: false, immediate: false, on: { api, events: [TEAMS_CHANGED, OVERVIEW_CHANGED], fastWhile: () => agentsBusy } });
// The asks' poll, as Needs you polls them: every 5 s from a core that sends no change events; on overview.changed
// (an ask raised, closed or counted again, by any path) and every 15 s beside it from one that sends them.
const asksPoll = usePoll(() => loadAsks(), AsksPollMs, { autoStart: false, immediate: false, on: { api, events: [OVERVIEW_CHANGED] } });

function pick(key: string | null) {
  picked.value = key;
  scene?.setPicked(key);
}

onMounted(async () => {
  if (canvas.value?.getContext('2d')) {
    scene = new MonitorScene(canvas.value);
    scene.model = live;
    scene.setPinned(pinned.value);
    scene.setPhone?.(phone.value); // a test's stub scene may have none
    if (layoutChanged.value) scene.setLayout(layout.value);
    scene.onHover = (h) => { hover.value = h; };
    scene.onPick = onScenePick;
    scene.onOpenDeliverable = (team, id) => {
      pickSeq++;
      const t = teams.value.find((x) => x.name.toLowerCase() === team.toLowerCase());
      if (t) openDeliverable(t.id, id);
    };
    if (density.value !== DefaultDensity) setDensity(density.value);
  }
  window.addEventListener('keydown', onKey);
  measureWall();
  if (canvas.value && typeof ResizeObserver === 'function') {
    wallObserver = new ResizeObserver(() => measureWall());
    wallObserver.observe(canvas.value);
    const controls = canvas.value.parentElement?.querySelector(':scope > .controls');
    if (controls) wallObserver.observe(controls);
  }
  await tick(true);
  offAsks = api.onEvent?.((e) => { if (e.event === 'network.asksChanged' || e.event === 'tools.asksChanged' || e.event === FOLDER_ASKS_CHANGED) void loadAsks(); }) ?? null;
  await loadAsks();
  if (gone) return;
  wallPoll.start();
  asksPoll.start();
  usagePoll.start();
  clockTimer = setInterval(() => { clock.value = new Date().toLocaleTimeString(); now.value = Date.now(); }, 1000);
  clock.value = new Date().toLocaleTimeString();
  startFrames();
});
onBeforeUnmount(() => {
  gone = true;
  usagePoll.stop();
  if (clockTimer) clearInterval(clockTimer);
  offAsks?.();
  stopFrames();
  window.removeEventListener('keydown', onKey);
  wallObserver?.disconnect();
  sound.destroy();
  scene?.destroy();
});
</script>

<template>
  <div class="monitor" :class="{ phone }" data-test="monitor">
    <div class="main">
      <div class="stage" @pointerdown.capture="onWallDown" @pointerup="onWallUp" @pointercancel="onWallCancel">
        <canvas ref="canvas" class="wall" :class="{ focused: !!focus }" data-test="monitor-canvas"></canvas>
        <div class="hud">
          <div v-if="mode === 'live'" class="title"><span class="live" />LIVE <span class="clock">{{ clock }}</span></div>
          <div v-else class="title replay" data-test="monitor-replaying"><span class="rec" />REPLAY {{ speed }}× <span class="clock">{{ replayClock }}</span></div>
          <div class="figures" data-test="monitor-counts">
            <span><b :style="{ color: stateColor('running') }">{{ counts.running }}</b> running</span>
            <span><b :style="{ color: stateColor('waiting') }">{{ counts.waiting }}</b> waiting</span>
            <span><b :style="{ color: stateColor('decision') }">{{ counts.needYou }}</b> need you</span>
            <span><b>{{ counts.perMinute }}</b> events/min</span>
          </div>
          <div class="sub">{{ teams.length }} team{{ teams.length === 1 ? '' : 's' }} · {{ counts.members }} member{{ counts.members === 1 ? '' : 's' }}<template v-if="mode === 'replay'"> · the counts are now; the wall is the replay</template></div>
          <!-- The usage-limit wait, in the words of the team header; the canvas draws it on each member, this is its text alternative. -->
          <div v-if="mode === 'live' && waitHead" class="usage-wait" role="status" data-test="monitor-usage-wait">
            <span class="wait-head" data-test="monitor-usage-wait-text">{{ headerText(waitHead) }}</span>
            <ul class="sr-only" aria-label="Members waiting for a usage limit" data-test="monitor-usage-wait-members">
              <li v-for="h in usageHolds" :key="h.key + h.failedSeq">{{ h.member }}: {{ cardText(h) }}</li>
            </ul>
          </div>
          <div v-if="heavy" class="heavy" data-test="monitor-heavy" title="The heavy-work lease: a full test suite, build or image build runs a few at a time">{{ heavy }}</div>
          <!-- The host runs going now (every team's), each a chip that opens its live view. -->
          <div v-if="hostRuns.length" class="host-runs-line" data-test="monitor-host-runs"><HostRunChips :runs="hostRuns" with-team /></div>
          <!-- Each running member's run on this computer: its processes and memory, most memory first. -->
          <ul v-if="usageRuns.length" class="usage" aria-label="Processes and memory of each run" data-test="monitor-run-usage">
            <li v-for="u in usageRuns.slice(0, RunUsageShown)" :key="u.runId" :class="{ 'heavy-run': usageHeavy.has(u.runId) }"
              data-test="monitor-run-usage-row" :data-heavy="usageHeavy.has(u.runId) ? 'true' : undefined"
              :title="usageHeavy.has(u.runId) ? 'Heavy: 2 GB or more, or the most memory of the runs now' : undefined">
              <span class="who">{{ spaced(u.member) }} · {{ u.team }}</span> <span class="what">{{ usageLine(u) }}</span><b v-if="usageHeavy.has(u.runId)" class="mark"> heavy</b>
            </li>
            <li v-if="usageRuns.length > RunUsageShown" class="more" data-test="monitor-run-usage-more">+{{ usageRuns.length - RunUsageShown }} more</li>
          </ul>
          <div v-if="focus" class="focus-chip" data-test="monitor-focus">
            <span class="focus-name">Focused on <b>{{ focus.name }}</b></span>
            <button class="ctl" type="button" data-test="monitor-focus-leave" :title="phone ? 'Show every team' : 'Show every team (Esc, or click the empty wall)'"
              aria-label="Show every team" @click="leaveFocus">×</button>
          </div>
        </div>
        <div class="controls">
          <div class="seg" role="group" aria-label="Camera" data-test="monitor-camera">
            <button class="ctl" :class="{ on: !pinned }" :aria-pressed="!pinned" data-test="monitor-autofit"
              title="Auto fit: the wall keeps everything in view, except for 12 s after you pan or zoom" @click="setPinned(false)">Auto fit</button>
            <button class="ctl" data-test="monitor-fit" title="Fit everything once, then stay pinned (or double-click the wall)" @click="fitOnce">Fit</button>
            <button class="ctl" :class="{ on: pinned }" :aria-pressed="pinned" data-test="monitor-pin"
              title="Pinned: the zoom and position stay where you put them" @click="setPinned(true)">Pinned</button>
          </div>
          <button class="ctl cog" :class="{ on: layoutOpen, changed: layoutChanged }" type="button" data-test="monitor-layout-toggle"
            :aria-expanded="layoutOpen" aria-controls="monitor-layout" aria-label="Monitor settings"
            :title="layoutChanged ? 'Monitor settings: activity and network forces (forces changed from the defaults)' : 'Monitor settings: activity and network forces'" @click="layoutOpen = !layoutOpen">
            <svg viewBox="0 0 16 16" aria-hidden="true">
              <path d="M8 5.6a2.4 2.4 0 1 0 0 4.8 2.4 2.4 0 0 0 0-4.8z" fill="none" stroke="currentColor" stroke-width="1.3" />
              <path d="M6.9 1.5h2.2l.35 1.7 1.15.5 1.45-.95 1.55 1.55-.95 1.45.5 1.15 1.7.35v2.2l-1.7.35-.5 1.15.95 1.45-1.55 1.55-1.45-.95-1.15.5-.35 1.7H6.9l-.35-1.7-1.15-.5-1.45.95-1.55-1.55.95-1.45-.5-1.15-1.7-.35V6.9l1.7-.35.5-1.15-.95-1.45L3.95 2.4l1.45.95 1.15-.5z"
                fill="none" stroke="currentColor" stroke-width="1.2" stroke-linejoin="round" />
            </svg>
          </button>
          <template v-if="!phone">
            <button class="ctl sound" :class="{ on: soundOn }" type="button" data-test="monitor-sound" :aria-pressed="soundOn"
              :aria-label="soundOn ? 'Sound on' : 'Sound off'" :title="soundOn ? 'Sound on: a quiet tone for needs you, failures, handbacks, commits and merges' : 'Sound off'"
              @click="toggleSound">
              <svg viewBox="0 0 16 16" aria-hidden="true">
                <path d="M2.5 6h2.5l3.5-3v10l-3.5-3H2.5z" fill="currentColor" />
                <path v-if="soundOn" d="M10.6 5.4a3.6 3.6 0 0 1 0 5.2M12.4 3.6a6.2 6.2 0 0 1 0 8.8" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
                <path v-else d="M10.5 6l4 4M14.5 6l-4 4" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linecap="round" />
              </svg>
            </button>
          </template>
          <button v-if="phone" class="ctl legend-toggle" :class="{ open: legendOpen }" type="button" data-test="monitor-legend-toggle"
            :aria-expanded="legendOpen" :title="legendOpen ? 'Hide the legend' : 'Show the legend'" @click="toggleLegend">{{ legendOpen ? 'Legend ▾' : 'Legend ▸' }}</button>
        </div>
        <MonitorSettings v-if="layoutOpen" :layout="layout" :density="density" :sound-on="soundOn" :phone="phone"
          @layout="setLayout" @density="setDensity" @toggle-sound="toggleSound" @close="layoutOpen = false" />
        <button v-if="!phone" class="ctl legend-toggle" :class="{ open: legendOpen }" type="button" data-test="monitor-legend-toggle"
          :aria-expanded="legendOpen" :title="legendOpen ? 'Hide the legend' : 'Show the legend'" @click="toggleLegend">{{ legendOpen ? 'Legend ▾' : 'Legend ▸' }}</button>
        <MonitorLegend v-if="legendOpen" :live="mode === 'live'" />
        <ul v-if="mode === 'live' && deliverableRows.length" class="sr-only" aria-label="Deliverables" data-test="monitor-deliverables">
          <template v-for="r in deliverableRows" :key="r.teamId">
            <li>
              <button type="button" data-test="monitor-deliverables-team" @click="openDeliverable(r.teamId)">{{ r.team }}: deliverables, last updated first</button>
            </li>
            <li v-for="w in r.list" :key="w.id">
              <button type="button" data-test="monitor-deliverable" :data-id="w.id" @click="openDeliverable(r.teamId, w.id)">
                {{ r.team }}: {{ deliverableLabel(w) }} · {{ deliverableLook(w).label }} · {{ w.state === 'open' ? 'last entry' : 'ended' }} {{ entryTime(deliverableTime(w)) }}
              </button>
            </li>
          </template>
        </ul>
        <YouTip v-if="youShown" :items="needYou" :open="youOpen" :place="youTipStyle" @open-needs-you="openNeedsYouFromTip" />
        <HoverTip v-if="hover && hover.kind !== 'you'" :hover="hover" :item="hoverItem" :usage="hoverUsage" />
        <div v-if="!loaded" class="empty" data-test="monitor-loading"><LoadingNote text="Loading the Monitor (teams, deliverables and the last hour)…" /></div>
        <div v-if="loaded && !error && !teams.length" class="empty">No teams yet. Create one from Teams, and its members appear here as they work.</div>
        <div v-if="error" class="empty err">{{ error }}</div>
      </div>

      <div class="timebar" data-test="monitor-timebar">
        <div class="bar-controls">
          <span class="group" role="group" aria-label="How far back">
            <button v-for="w in Windows" :key="w.minutes" class="seg" :class="{ on: windowMinutes === w.minutes }" :data-test="`monitor-window-${w.label}`" @click="setWindow(w.minutes)">{{ w.label }}</button>
          </span>
          <template v-if="mode === 'replay'">
            <span class="group" role="group" aria-label="Replay speed">
              <button v-for="s in Speeds" :key="s" class="seg" :class="{ on: speed === s }" @click="setSpeed(s)">{{ s }}×</button>
            </span>
            <button class="ctl live-btn" data-test="monitor-live" @click="goLive">● Back to live</button>
          </template>
          <span v-else class="hint">click or drag the timeline to replay from a moment</span>
        </div>
        <Timeline :from="windowFrom" :to="now" :rows="rows" :steps="steps" :events="events" :playhead="playhead" :live="mode === 'live'" @seek="startReplay" />
      </div>
    </div>

    <ActivityList :teams="teams" :activity="activity" :picked="picked" :loaded="loaded" :replaying="mode === 'replay'" :playhead="playhead" :row-state="rowState"
      @unpick="pick(null)" @open-team="(id) => emit('openTeam', id)" @open-terminal="(teamId, memberId) => emit('openTerminal', teamId, memberId)" />
  </div>
</template>

<style scoped>
.monitor { display: flex; height: 100%; min-height: 0; background: #070b14; color: #e2e8f0; }
.main { flex: 1; min-width: 0; display: flex; flex-direction: column; }
.stage { position: relative; flex: 1; min-height: 0; }
.wall { position: absolute; inset: 0; width: 100%; height: 100%; display: block; touch-action: none; }
.hud { position: absolute; left: 0; right: 0; top: 0; padding: 12px 16px 26px; pointer-events: none;
  background: linear-gradient(rgba(7, 11, 20, .92), rgba(7, 11, 20, 0)); }
.title { font-size: 11px; letter-spacing: .14em; font-weight: 700; display: flex; align-items: center; gap: 8px; }
.title.replay { color: #fcd34d; }
.live { width: 9px; height: 9px; border-radius: 50%; background: #f43f5e; box-shadow: 0 0 8px #f43f5e; animation: blink 1.4s ease-in-out infinite; }
.rec { width: 0; height: 0; border-left: 9px solid #fcd34d; border-top: 5px solid transparent; border-bottom: 5px solid transparent; }
.clock { font-family: ui-monospace, Consolas, monospace; letter-spacing: 0; color: #94a3b8; font-weight: 500; }
.figures { display: flex; gap: 18px; margin-top: 6px; font-size: 12px; color: #94a3b8; }
.figures b { font-size: 20px; color: #e2e8f0; margin-right: 4px; font-variant-numeric: tabular-nums; }
.sub { font-size: 11px; color: #64748b; margin-top: 2px; }
.usage-wait { font-size: 11px; margin-top: 2px; max-width: 520px; overflow-wrap: anywhere; }
.wait-head { color: var(--state-decision); font-weight: 600; filter: brightness(1.5); }
.heavy { font-size: 11px; color: #cbd5e1; margin-top: 2px; max-width: 520px; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.controls { position: absolute; top: 12px; right: 12px; display: flex; flex-wrap: wrap; justify-content: flex-end; gap: 6px; max-width: calc(100% - 24px); }
/* The speaker beside the density: lit when on. */
.sound { display: inline-flex; align-items: center; padding: 3px 6px; color: #94a3b8; }
.sound svg { width: 15px; height: 15px; }
.sound.on { color: #e0f2fe; border-color: #38bdf8; background: rgba(56, 189, 248, .18); }
/* The focused team's chip under the counts: its × shows every team again. */
.host-runs-line { pointer-events: auto; margin-top: 4px; max-width: 520px; }
/* Each run's processes and memory: one short line per running member; a heavy run in the theme's warning amber. */
.usage { list-style: none; margin: 4px 0 0; padding: 0; max-width: 520px; font-size: 11px; color: #cbd5e1; }
.usage li { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; font-variant-numeric: tabular-nums; }
.usage .who { color: #94a3b8; }
.usage li.heavy-run .what, .usage .mark { color: var(--warn-chip); }
.usage .mark { font-weight: 700; }
.usage .more { color: #64748b; }
/* The host-run chips in the wall's light ink. */
.host-runs-line :deep(.host-run) { color: #e2e8f0; border-color: rgba(226, 232, 240, .35); background: rgba(15, 23, 42, .55); }
.focus-chip { pointer-events: auto; display: inline-flex; align-items: center; gap: 8px; margin-top: 6px; max-width: 100%;
  background: rgba(56, 189, 248, .12); border: 1px solid #38bdf8; border-radius: 999px; padding: 2px 4px 2px 10px; font-size: 12px; color: #e0f2fe; }
.focus-name { white-space: nowrap; overflow: hidden; text-overflow: ellipsis; min-width: 0; }
.focus-chip .ctl { border-radius: 999px; padding: 0 8px; }
.ctl { background: rgba(12, 19, 34, .85); color: #e2e8f0; border: 1px solid #1e293b; border-radius: 6px; padding: 3px 10px; font-size: 12px; }
.ctl:hover:not(:disabled) { border-color: #38bdf8; }
/* Auto fit | Fit | Pinned: one joined control; the camera's mode is lit. */
.seg { display: flex; }
.seg .ctl { border-radius: 0; margin-left: -1px; }
.seg .ctl:first-child { border-radius: 6px 0 0 6px; margin-left: 0; }
.seg .ctl:last-child { border-radius: 0 6px 6px 0; }
.seg .ctl:hover { position: relative; }
.seg .ctl.on { background: rgba(56, 189, 248, .18); border-color: #38bdf8; color: #e0f2fe; position: relative; }
/* The cog beside Pinned (it opens MonitorSettings under the controls). */
.cog { display: inline-flex; align-items: center; padding: 3px 6px; color: #94a3b8; }
.cog svg { width: 15px; height: 15px; }
.cog:hover, .cog.on { color: #e0f2fe; }
.cog.changed { color: #7dd3fc; }
.legend-toggle { position: absolute; left: 12px; bottom: 8px; z-index: 2; font-size: 11px; padding: 2px 8px; }
.sr-only { position: absolute; width: 1px; height: 1px; padding: 0; margin: -1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; border: 0; }
.dim { color: #94a3b8; }
.empty { position: absolute; inset: 0; display: grid; place-items: center; color: #94a3b8; padding: 24px; text-align: center; pointer-events: none; }
.err { color: #fb7185; }
.timebar { flex: none; border-top: 1px solid #1e293b; background: #0a1020; padding: 6px 14px 4px; }
.bar-controls { display: flex; align-items: center; gap: 10px; margin-bottom: 4px; font-size: 11px; color: #64748b; }
.group { display: inline-flex; border: 1px solid #1e293b; border-radius: 6px; overflow: hidden; }
.seg { background: transparent; color: #94a3b8; border: 0; padding: 2px 8px; font-size: 11px; }
.seg + .seg { border-left: 1px solid #1e293b; }
.seg.on { background: #1e293b; color: #e2e8f0; }
.seg:hover:not(.on) { color: #e2e8f0; }
.live-btn { color: #fda4af; padding: 2px 10px; font-size: 11px; }
.hint { opacity: .8; }
@keyframes blink { 50% { opacity: .25; } }
@media (prefers-reduced-motion: reduce) { .live { animation: none; } }
@media (max-width: 900px) { .monitor { flex-direction: column; } }
/* A phone: the wall takes the screen, the HUD is compact, the camera, forces cog and legend controls are one row
   of 44 px buttons under it (the forces panel opens above that row); the legend (MonitorLegend) scrolls inside the
   wall and the activity (ActivityList) is a 44 px bar. Still dark. */
@media (max-width: 759.98px) {
  .hud { padding: 8px 10px 18px; }
  .figures { gap: 10px; flex-wrap: wrap; }
  .figures b { font-size: 16px; }
  .heavy { max-width: 100%; }
  .usage-wait { max-width: 100%; }
  .usage { max-width: 100%; }
  .controls { top: auto; bottom: 8px; left: 8px; right: 8px; justify-content: space-between; z-index: 2; }
  .controls .ctl { min-height: 44px; padding: 0 12px; font-size: 12px; }
  .controls .legend-toggle { position: static; }
  .controls .cog { min-width: 44px; justify-content: center; }
  .controls .cog svg { width: 20px; height: 20px; }
  .focus-chip .ctl { min-height: 44px; min-width: 44px; }
  .timebar { padding: 6px 8px 4px; }
  .bar-controls { flex-wrap: wrap; }
  .bar-controls .hint { display: none; }
  .bar-controls .seg { min-height: 44px; min-width: 44px; }
  .live-btn { min-height: 44px; }
}
</style>
