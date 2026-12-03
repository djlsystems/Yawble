import { getCurrentInstance, onBeforeUnmount, onMounted, toRaw } from 'vue';

/**
 * One way to ask the core again and again. A poll runs its function at once and then every interval, never two at a
 * time, rests while the page is hidden, and stops with the component that made it. While its runs fail (the function
 * throws, rejects or answers false) the wait doubles, up to MAX_BACKOFF_MS; the first run that works restores the
 * interval. An interval longer than MAX_BACKOFF_MS is never stretched.
 *
 * A poll can follow the core's "read again" events (PollOptions.on). While the core is not known to send them, it is
 * the poll above and nothing else. Once it is known (sendsChangeEvents), the poll runs when one of its events arrives
 * and otherwise only every slowMs: a missed event shows that much later, never not at all. A poll that also reads
 * what no event tells of says when (fastWhile), and keeps its interval for that time. Its runs stay as far
 * apart as its interval, so a burst of events asks no more often than the timer did: an event runs it at once when
 * no run started since the last tick, else at the next tick. Everything else holds: one run at a time, none on a
 * hidden page, one at once when the page shows again, the back-off while runs fail.
 */
export const MAX_BACKOFF_MS = 10_000;

/** How often a poll that follows events still asks on its own, unless it names another time. */
export const SLOW_POLL_MS = 15_000;

/** The events a core that sends them publishes (Ui/ChangeEvents.cs): the bus moved; something else app.overview counts changed. */
export const TEAMS_CHANGED = 'teams.changed';
export const OVERVIEW_CHANGED = 'overview.changed';
/** A remote view's socket is open again (remoteApi.ts): events may have been missed while it was closed. */
export const RECONNECTED = 'remote.connected';

interface EventApi {
  onEvent?: (listener: (event: { event: string; data: unknown }) => void) => () => void;
}

// Whether the core behind an API sends the change events, as its last app.overview said (changeEvents: true). Never
// guessed from a version: a core that does not say so is polled as fast as ever. Kept by the API object itself
// (toRaw): a component that got the API as a prop may hold it wrapped.
const sends = new WeakMap<object, boolean>();

/** Notes what an app.overview answer says about the core behind this API: whether it sends the change events. */
export function noteChangeEvents(api: object, overview: unknown): void {
  sends.set(toRaw(api), (overview as { changeEvents?: unknown } | null | undefined)?.changeEvents === true);
}

/** Whether the core behind this API is known to send the change events. */
export function sendsChangeEvents(api: object): boolean {
  return sends.get(toRaw(api)) === true;
}

/**
 * Puts a poll's answer into what the screen draws from, unless it says what is there already (the same JSON text): a
 * page whose data did not change is not drawn again. True when the answer was put in.
 */
export function setIfChanged<T>(target: { value: T }, next: T): boolean {
  if (JSON.stringify(target.value) === JSON.stringify(next)) return false;
  target.value = next;
  return true;
}

/** The events a poll follows. */
export interface PollEvents {
  /** The API the events come from (its onEvent), the one app.overview was read through. */
  api: EventApi;
  /** The names of the events that mean "read again". */
  events: readonly string[];
  /** How often the poll still runs with no event, once the core is known to send them. Default SLOW_POLL_MS. */
  slowMs?: number;
  /**
   * True while the screen shows something no event tells of (the steps of an agent that is running): the poll then
   * keeps its interval, as if the core sent no events.
   */
  fastWhile?: () => boolean;
}

export interface PollOptions {
  /** Run at once on start (the default). False: the first run is one interval after the start. */
  immediate?: boolean;
  /** usePoll only. Start when the component mounts (the default). False: the component calls start() itself. */
  autoStart?: boolean;
  /** Follow the core's change events: see the head of this file. */
  on?: PollEvents;
}

export interface Poll {
  /** Starts the poll. A second start of a running poll does nothing. */
  start(): void;
  /** Stops it: no more runs, no timer, no listener. A run that is out finishes, and its result is ignored here. */
  stop(): void;
  /** True between start and stop. */
  readonly running: boolean;
}

type PollFn = () => unknown;

const pageHidden = () => typeof document !== 'undefined' && document.hidden === true;

/** A poll with no component: the caller starts and stops it. */
export function createPoll(fn: PollFn, intervalMs: number | (() => number), options: PollOptions = {}): Poll {
  let timer: ReturnType<typeof setInterval> | null = null;
  let running = false;
  let inFlight = false;
  let failures = 0;
  // Ticks still to skip before the next run: the back-off, counted in intervals.
  let skip = 0;
  let every = 0;
  // Following events: an event arrived that no run has started after; ticks since the last run started; whether a
  // run started since the last tick; the events' listener.
  const on = options.on;
  let wanted = false;
  let quietTicks = 0;
  let ranThisTick = false;
  let off: (() => void) | null = null;
  // Only an API that takes a listener can tell of a change.
  const followsEvents = () => off !== null && sendsChangeEvents(on!.api) && on!.fastWhile?.() !== true;

  const run = async () => {
    if (!running || inFlight) return;
    wanted = false;
    quietTicks = 0;
    ranThisTick = true;
    inFlight = true;
    let ok: boolean;
    try { ok = (await fn()) !== false; } catch { ok = false; }
    inFlight = false;
    if (!running) return;
    if (ok) { failures = 0; skip = 0; return; }
    failures++;
    // After n failures in a row the wait is interval * 2^n, capped; an interval over the cap waits its own length.
    const wait = Math.min(every * 2 ** Math.min(failures, 20), Math.max(MAX_BACKOFF_MS, every));
    skip = Math.max(0, Math.ceil(wait / every) - 1);
  };

  const tick = () => {
    ranThisTick = false;
    if (skip > 0) { skip--; return; }
    if (followsEvents() && !wanted) {
      // Nothing changed that the core told of: only the slow poll's own turn runs.
      quietTicks++;
      if (quietTicks * every < (on!.slowMs ?? SLOW_POLL_MS)) return;
    }
    void run();
  };
  const onEvent = (e: { event: string }) => {
    if (!running || !followsEvents() || (e.event !== RECONNECTED && !on!.events.includes(e.event))) return;
    wanted = true;
    // A hidden page asks when it shows again; a failing poll at its back-off's next turn; a busy one at the next tick.
    if (pageHidden() || failures > 0 || ranThisTick) return;
    void run();
  };
  const arm = () => { if (timer === null) timer = setInterval(tick, every); };
  const disarm = () => { if (timer !== null) { clearInterval(timer); timer = null; } };

  const onVisibility = () => {
    if (!running) return;
    if (pageHidden()) { disarm(); return; }
    // Back on screen: what it shows may be old, so ask now, whatever the back-off said, and tick on from here.
    skip = 0;
    disarm();
    arm();
    void run();
  };

  return {
    start() {
      if (running) return;
      running = true;
      failures = 0;
      skip = 0;
      every = Math.max(1, typeof intervalMs === 'function' ? intervalMs() : intervalMs);
      wanted = false;
      quietTicks = 0;
      ranThisTick = false;
      if (typeof document !== 'undefined') document.addEventListener('visibilitychange', onVisibility);
      off = on?.api.onEvent?.(onEvent) ?? null;
      if (options.immediate !== false) void run();
      if (!pageHidden()) arm();
    },
    stop() {
      if (!running) return;
      running = false;
      disarm();
      off?.();
      off = null;
      if (typeof document !== 'undefined') document.removeEventListener('visibilitychange', onVisibility);
    },
    get running() { return running; },
  };
}

/** A poll that belongs to the component being set up: it starts when the component mounts and stops when it unmounts. */
export function usePoll(fn: PollFn, intervalMs: number | (() => number), options: PollOptions = {}): Poll {
  const poll = createPoll(fn, intervalMs, options);
  if (getCurrentInstance()) {
    if (options.autoStart !== false) onMounted(() => poll.start());
    onBeforeUnmount(() => poll.stop());
  }
  return poll;
}
