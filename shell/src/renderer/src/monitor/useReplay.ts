import { computed, ref, shallowRef, type Ref, type ShallowRef } from 'vue';
import type { YawbleApi } from '../../../shared/ipc';
import type { MemberState } from '../faces/faces';
import { memberKey, MonitorModel, type ActivityRow, type FeedRow, type TeamSnapshot } from './model';
import type { MonitorScene } from './scene';
import { readStep, type StepRow } from './steps';
import { codeEventKey, readCodeEvents, type CodeEvent } from './codemap';
import {
  DefaultSpeed, DefaultWindowMinutes, inTimeOrder, MaxWindowMinutes, mergeByTime, ReplayClock, ReplayStates, timeOf, trimByTime, Windows,
} from './timeline';

/** A step or code event read live counts as happening now when it is this recent (an older one only joins the timeline). */
const FreshStepMs = 20_000;
const WindowKey = 'yawble.monitor.windowMinutes';

/** Applies rows, steps and code events to a model in the order they happened, without playing them (the start, a replay's past). */
export function catchUp(m: MonitorModel, rs: readonly FeedRow[], ss: readonly StepRow[], es: readonly CodeEvent[] = [], into?: ReplayStates) {
  for (const p of inTimeOrder(rs, ss, es)) {
    if ('row' in p) { m.apply(p.row, 0, false); into?.row(p.row); }
    else if ('step' in p) { m.applyStep(p.step, 0, false); into?.step(p.step); }
    else m.applyCode(p.event, 0, false);
  }
}

function readWindow(): number {
  try {
    const saved = Number(localStorage.getItem(WindowKey));
    return Windows.some((w) => w.minutes === saved) ? saved : DefaultWindowMinutes;
  } catch {
    return DefaultWindowMinutes;
  }
}

/**
 * The Monitor's timeline and its replay: the bus rows (monitor.messages), steps (monitor.steps) and code events
 * (monitor.codeEvents) it holds, how far back it shows, and the replay. Clicking the timeline replays from that moment
 * in a model of its own, its frames played by requestAnimationFrame, until it catches up or the person presses Live.
 */
export function useReplay(o: {
  api: YawbleApi; live: MonitorModel; teams: Ref<TeamSnapshot[]>; activity: ShallowRef<ActivityRow[]>; scene: () => MonitorScene | null;
}) {
  const { api, live, teams, activity } = o;
  /** The model the wall draws: the live one, or a replay's. */
  let model = live;
  const rows = shallowRef<FeedRow[]>([]);
  const steps = shallowRef<StepRow[]>([]);
  const events = shallowRef<CodeEvent[]>([]);
  let after = 0;
  let stepAfter = 0;
  let stepsOff = false;
  /** The code events already taken (the read is asked again from the newest one's time, so it overlaps). */
  const eventKeys = new Set<string>();
  let eventsSince = 0;
  /** How the code read is asked: for every team at once, per team, or not at all (a core without it). */
  let codeMode: 'all' | 'team' | 'off' = 'all';
  const windowMinutes = ref(readWindow());
  const now = ref(Date.now());
  const mode = ref<'live' | 'replay'>('live');
  const speed = ref<number>(DefaultSpeed);
  const playhead = ref<number | null>(null);
  let replay: ReplayClock | null = null;
  let replayStates: ReplayStates | null = null;
  let raf = 0;

  function setWindow(minutes: number) {
    windowMinutes.value = minutes;
    try { localStorage.setItem(WindowKey, String(minutes)); } catch { /* remembered while the page is open */ }
  }
  const windowFrom = computed(() => now.value - windowMinutes.value * 60_000);
  const replayClock = computed(() => (playhead.value === null ? '' : new Date(playhead.value).toLocaleTimeString()));

  /** Each member's state now, by its scene key, so an activity row's face wears the same ring as the member on the wall. */
  const memberStates = computed(() => {
    const states = new Map<string, MemberState>();
    for (const t of teams.value) for (const m of t.members) states.set(memberKey(t.name, m.name), m.state);
    return states;
  });
  /** A row's member state: the replay's state at the playhead in a replay, else the live one (idle if unknown). */
  function rowState(team: string, member: string): MemberState {
    const key = memberKey(team, member);
    if (replayStates && playhead.value !== null) return replayStates.of(key, playhead.value);
    return memberStates.value.get(key) ?? 'idle';
  }

  /** The bus feed: new rows animate live (not those read at the start), and all join the timeline. */
  async function feed(first: boolean): Promise<FeedRow[]> {
    const page = await (api.call('monitor.messages', { after, limit: first ? 500 : 200 }) as Promise<{ end: number; messages: FeedRow[] }>);
    after = Math.max(after, page.end);
    if (!first) for (const row of page.messages) live.apply(row, performance.now(), mode.value === 'live');
    if (page.messages.length) rows.value = mergeByTime([...rows.value], page.messages);
    return page.messages;
  }

  /**
   * The step feed: what the core has read from the runs' transcripts since the last call, every page of it at the
   * start (a day of runs takes a few). A fresh step animates live; any step joins the timeline. A core without the
   * feed (older) leaves the Monitor without steps and nothing else.
   */
  async function stepFeed(first: boolean): Promise<StepRow[]> {
    if (stepsOff) return [];
    const got: StepRow[] = [];
    try {
      for (let page = 0; page < (first ? 12 : 3); page++) {
        const res = await (api.call('monitor.steps', { after: stepAfter, sinceMinutes: MaxWindowMinutes, limit: 3000 }) as Promise<{ end: number; pending: boolean; steps: unknown[] }>);
        for (const raw of res.steps ?? []) { const s = readStep(raw); if (s) got.push(s); }
        stepAfter = Math.max(stepAfter, res.end ?? 0);
        if (!res.pending) break;
      }
    } catch {
      stepsOff = true;
      return got;
    }
    got.sort((a, b) => timeOf(a) - timeOf(b));
    if (!first) {
      const wall = Date.now();
      for (const s of got) live.applyStep(s, performance.now(), mode.value === 'live' && wall - timeOf(s) < FreshStepMs);
    }
    if (got.length) steps.value = mergeByTime([...steps.value], got);
    return got;
  }

  /**
   * The code feed: the commits, merges, landings and pushes since the newest one taken (from the start of the timeline
   * at first). A fresh one plays live; any joins the timeline and the map. The read is asked for all teams at once; if
   * that is refused it is asked per team, and if that is refused too (a core without it) the map keeps to the steps.
   */
  async function codeFeed(first: boolean): Promise<CodeEvent[]> {
    if (codeMode === 'off') return [];
    const since = new Date(first ? Date.now() - MaxWindowMinutes * 60_000 : eventsSince).toISOString();
    let got: CodeEvent[] = [];
    try {
      if (codeMode === 'all') {
        try { got = readCodeEvents(await api.call('monitor.codeEvents', { since })); }
        catch { codeMode = 'team'; }
      }
      if (codeMode === 'team')
        for (const t of teams.value) got.push(...readCodeEvents(await api.call('monitor.codeEvents', { team: t.name, since })));
    } catch {
      codeMode = 'off';
      return [];
    }
    const fresh = got.filter((e) => { const k = codeEventKey(e); if (eventKeys.has(k)) return false; eventKeys.add(k); return true; });
    fresh.sort((a, b) => timeOf(a) - timeOf(b));
    for (const e of fresh) eventsSince = Math.max(eventsSince, timeOf(e));
    if (!first) {
      const wall = Date.now();
      for (const e of fresh) live.applyCode(e, performance.now(), mode.value === 'live' && wall - timeOf(e) < FreshStepMs);
    }
    if (fresh.length) events.value = mergeByTime([...events.value], fresh);
    return fresh;
  }

  /** Drops what is older than the longest window (and past the caps), and gives a replay under way what came since. */
  function keepWindow(): void {
    const from = Date.now() - MaxWindowMinutes * 60_000;
    rows.value = trimByTime(rows.value, from, 4000);
    steps.value = trimByTime(steps.value, from, 30_000);
    events.value = trimByTime(events.value, from, 5000);
    if (eventKeys.size > 20_000) { eventKeys.clear(); for (const e of events.value) eventKeys.add(codeEventKey(e)); }
    replay?.extend(rows.value, steps.value, events.value);
  }

  /** Replays from `at` (ms): what happened before it is applied quietly, then the wall plays on from there. */
  function startReplay(at: number) {
    const wall = Date.now();
    if (wall - at < 3000) { goLive(); return; }
    const from = Math.max(at, wall - MaxWindowMinutes * 60_000);
    const m = new MonitorModel();
    m.reconcile(teams.value, performance.now());
    m.logNow = () => replay?.at ?? from;
    const st = new ReplayStates();
    // The half hour before the moment sets the states, the map (files idle two minutes have left it) and the activity list.
    const lead = from - 30 * 60_000;
    const before = (x: { at: string }) => timeOf(x) >= lead && timeOf(x) < from;
    catchUp(m, rows.value.filter(before), steps.value.filter(before), events.value.filter(before), st);
    m.effects.length = 0;
    replay = new ReplayClock(rows.value, steps.value, from, speed.value, undefined, events.value);
    replayStates = st;
    model = m;
    mode.value = 'replay';
    playhead.value = from;
    activity.value = [...m.activity];
    const scene = o.scene();
    if (scene) {
      scene.effects = [];
      scene.clearFiles();
      scene.model = m;
      scene.stateOf = (key) => st.of(key, replay?.at ?? Date.now());
    }
  }

  function goLive() {
    replay = null;
    replayStates = null;
    model = live;
    mode.value = 'live';
    playhead.value = null;
    activity.value = [...live.activity];
    const scene = o.scene();
    if (scene) {
      scene.effects = [];
      scene.clearFiles();
      scene.model = live;
      scene.stateOf = null;
    }
  }

  function setSpeed(value: number) {
    speed.value = value;
    if (replay) replay.speed = value;
  }

  let lastFrame = 0;
  let lastPublish = 0;
  /** Each frame of a replay: the rows and steps now due, played in order; live again once it reaches now. */
  function frame(t: number) {
    raf = requestAnimationFrame(frame);
    const dt = lastFrame ? Math.min(250, t - lastFrame) : 16;
    lastFrame = t;
    if (!replay || !replayStates) return;
    const wall = Date.now();
    const due = replay.step(dt, wall);
    for (const p of inTimeOrder(due.rows, due.steps, due.events)) {
      if ('row' in p) { model.apply(p.row, t, true); replayStates.row(p.row); }
      else if ('step' in p) { model.applyStep(p.step, t, true); replayStates.step(p.step); }
      else model.applyCode(p.event, t, true);
    }
    const scene = o.scene();
    if (scene) scene.effects.push(...model.effects.splice(0));
    else model.effects.length = 0;
    if (t - lastPublish > 200) {
      lastPublish = t;
      playhead.value = replay.at;
      activity.value = [...model.activity];
    }
    if (replay.at >= wall - 1000) goLive();
  }

  return {
    rows, steps, events, windowMinutes, now, mode, speed, playhead, windowFrom, replayClock,
    /** The model the wall draws now: the live one, or a replay's. */
    shownModel: () => model,
    setWindow, rowState, feed, stepFeed, codeFeed, keepWindow, startReplay, goLive, setSpeed,
    /** Starts the replay's frames (each does nothing while live). */
    startFrames: () => { if (typeof requestAnimationFrame === 'function') raf = requestAnimationFrame(frame); },
    stopFrames: () => cancelAnimationFrame(raf),
  };
}
