import { HOST_TASKS_UNREAD, hostRunLine, hostRunsCount, hostTaskNames, hostRunIdOf, hostTasksOf, runLabel, runNumber, type HostRunId, type HostTask } from '../shared/hostTasks';
import { runningWords } from '../shared/uiText';

/**
 * Restart to update and Quit can wait for the tasks running on this computer itself (a release build, say) to end.
 * The wait lives here in the app's main process, so closing the window does not drop it. It reads app.overview
 * every few seconds and does the restart or the quit once, as soon as no host task is listed. A read that fails, or
 * an overview saying the host tasks could not be read (hostTasks: null), keeps waiting: it never restarts or quits on
 * a guess. A request covered by another run (coveredBy) follows that run: it is listed until that run's result
 * reaches it, so the wait goes on with that run, and its line says which run covers it rather than that it is queued.
 */
export type WaitKind = 'restart' | 'quit';

/** What is pending: which action, and the tasks it waits for (their names, from the last read). */
export interface WaitState {
  /** The restart when one is pending (it quits the app too), else the quit, else null. */
  kind: WaitKind | null;
  /** A quit waits as well (beside a pending restart, it quits should the restart fail). */
  quit: boolean;
  tasks: string[];
  /** The last read said the host tasks could not be read: waiting until they can be and have ended. */
  tasksUnknown: boolean;
  /** Why the action failed once the tasks ended (a restart whose install failed), until it is read. */
  error: string | null;
}

/** The timer, so tests drive the wait without real time. */
export interface WaitClock {
  set(fn: () => void, ms: number): unknown;
  clear(handle: unknown): void;
}

const realClock: WaitClock = {
  set: (fn, ms) => setTimeout(fn, ms),
  clear: (h) => clearTimeout(h as ReturnType<typeof setTimeout>),
};

export const WAIT_READ_MS = 5000;

export class HostTaskWait {
  /** At most one action of each kind. A restart and a quit can both wait: the restart runs, the quit only if it fails. */
  private actions: Partial<Record<WaitKind, () => unknown>> = {};
  private tasks: string[] = [];
  private tasksUnknown = false;
  private error: string | null = null;
  private timer: unknown = null;
  /** Bumped by every start, by a cancel that ends the wait and when the actions run: a read for an older wait does nothing. */
  private generation = 0;

  constructor(
    private readonly read: () => Promise<unknown>,
    private readonly opts: { everyMs?: number; clock?: WaitClock; onChange?: (s: WaitState) => void } = {},
  ) {}

  private get clock(): WaitClock { return this.opts.clock ?? realClock; }

  private get kind(): WaitKind | null {
    return this.actions.restart ? 'restart' : this.actions.quit ? 'quit' : null;
  }

  state(): WaitState {
    return { kind: this.kind, quit: !!this.actions.quit, tasks: [...this.tasks], tasksUnknown: this.tasksUnknown, error: this.error };
  }

  /** The failure of the last action, once: the window shows it, then it is gone. */
  takeError(): string | null {
    const e = this.error;
    this.error = null;
    return e;
  }

  /**
   * Waits for the host tasks to end, then runs the action once. A pending wait of the same kind is replaced (the
   * person's latest answer counts); one of the other kind stays: a quit chosen while a restart waits keeps the
   * restart. tasks: what is known to run now (null: they could not be read), shown until the first read.
   */
  start(kind: WaitKind, action: () => unknown, tasks: HostTask[] | null = []): void {
    this.stopTimer();
    this.generation++;
    this.actions[kind] = action;
    this.tasks = tasks ? hostTaskNames(tasks) : [];
    this.tasksUnknown = tasks === null;
    this.error = null;
    this.changed();
    void this.tick(this.generation);
  }

  /** Stops waiting; the action never runs. Only the given kind, when one is given. True when a wait was stopped. */
  cancel(kind?: WaitKind): boolean {
    if (!this.kind || (kind && !this.actions[kind])) return false;
    if (kind) delete this.actions[kind];
    else this.actions = {};
    if (!this.kind) {
      this.stopTimer();
      this.generation++;
      this.tasks = [];
      this.tasksUnknown = false;
    }
    this.changed();
    return true;
  }

  private stopTimer(): void {
    if (this.timer !== null) this.clock.clear(this.timer);
    this.timer = null;
  }

  private changed(): void {
    this.opts.onChange?.(this.state());
  }

  private async tick(gen: number): Promise<void> {
    this.timer = null;
    let overview: unknown;
    try {
      overview = await this.read();
    } catch {
      overview = undefined;
    }
    if (gen !== this.generation || !this.kind) return; // cancelled or replaced meanwhile
    // No answer, or not an overview: keep waiting.
    if (!overview || typeof overview !== 'object') { this.next(gen); return; }
    const tasks = hostTasksOf(overview);
    if (tasks === null) {
      // The core could not read the host tasks: one may be running, so keep waiting.
      if (!this.tasksUnknown) { this.tasksUnknown = true; this.changed(); }
      this.next(gen);
      return;
    }
    if (tasks.length > 0) {
      const names = hostTaskNames(tasks);
      if (this.tasksUnknown || names.join('\n') !== this.tasks.join('\n')) { this.tasks = names; this.tasksUnknown = false; this.changed(); }
      this.next(gen);
      return;
    }
    const { restart, quit } = this.actions;
    this.generation++;
    this.actions = {};
    this.tasks = [];
    this.tasksUnknown = false;
    // The restart quits the app itself; a quit that waited beside it runs only when the restart failed.
    const ranOk = restart ? await this.run(restart) : false;
    if (quit && !ranOk) await this.run(quit);
    this.changed();
  }

  /** Runs an action, keeping its failure for the window. True when it did not throw. */
  private async run(action: () => unknown): Promise<boolean> {
    try {
      await action();
      return true;
    } catch (e) {
      this.error = e instanceof Error ? e.message : String(e);
      return false;
    }
  }

  private next(gen: number): void {
    this.timer = this.clock.set(() => void this.tick(gen), this.opts.everyMs ?? WAIT_READ_MS);
  }
}

/** What quitting would stop: agents and scripts running, and the host tasks (null: they could not be read). */
export interface WorkNow {
  running: number;
  scripts: number;
  tasks: HostTask[] | null;
}

/** The work an overview lists, or null when it is not an overview. */
export function workOf(overview: unknown): WorkNow | null {
  if (!overview || typeof overview !== 'object') return null;
  const slots: unknown = Reflect.get(overview, 'slots');
  if (!slots || typeof slots !== 'object') return null;
  const count = (key: string): number => {
    const v: unknown = Reflect.get(slots, key);
    return typeof v === 'number' && Number.isFinite(v) ? v : 0;
  };
  return { running: count('running'), scripts: count('scripts'), tasks: hostTasksOf(overview) };
}

export const FRESH_READ_MS = 2000;

/**
 * The work running now, read fresh before quitting: the overview if it answers within limitMs, else the last one the
 * poll saw.
 */
export async function freshWork(read: () => Promise<unknown>, last: WorkNow, limitMs = FRESH_READ_MS, clock: WaitClock = realClock): Promise<WorkNow> {
  let timer: unknown = null;
  const late = new Promise<null>((r) => { timer = clock.set(() => r(null), limitMs); });
  try {
    const fresh = await Promise.race([read().catch(() => null), late]);
    return workOf(fresh) ?? last;
  } finally {
    clock.clear(timer);
  }
}

/**
 * A quit that did not ask (macOS Cmd+Q and the app menu's Quit): 'ask' goes through the Quit question, which reads the
 * work fresh first; 'quit' goes on. Only an app quitting already, or one not ready yet, goes on without asking.
 */
export function beforeQuit(quitting: boolean, ready: boolean): 'quit' | 'ask' {
  return quitting || !ready ? 'quit' : 'ask';
}

/** The question before quitting (or restarting to update), or null when nothing would be stopped (go on at once). */
export interface QuitQuestion {
  message: string;
  detail: string;
  buttons: string[];
  defaultId: number;
  cancelId: number;
  /** What each button answers, by its index. */
  answers: QuitAnswer[];
  /** The host runs the question lists (the ones Stop them stops); empty when none or they could not be read. */
  runs: HostTask[];
}
/** wait: until the host runs finish; stop: stop each, then go on; now: go on (the runs are interrupted); keep: cancel. */
export type QuitAnswer = 'wait' | 'stop' | 'now' | 'keep';

const capital = (s: string): string => s.charAt(0).toUpperCase() + s.slice(1);

/**
 * Asks while agents or scripts run, or a host run is running or queued on this computer (even with no agent running),
 * or the host runs could not be read (tasks null: one may be running). Each host run gets its own line; the answers are
 * Wait until they finish (the default), Stop them and quit, and Cancel. kind 'restart' (restart to update) asks only
 * about host runs, in restart words; agents are asked about where the restart was chosen. now: for each run's elapsed
 * time.
 */
export function quitQuestion(running: number, scripts: number, tasks: HostTask[] | null, opts: { kind?: WaitKind; now?: number } = {}): QuitQuestion | null {
  const kind = opts.kind ?? 'quit';
  const now = opts.now ?? Date.now();
  const agents = kind === 'quit' && running > 0;
  if (!agents && tasks !== null && tasks.length === 0) return null;
  const agentsLine = agents ? `${runningWords(running, scripts)}. ` : '';
  if (tasks !== null && tasks.length === 0) {
    return {
      message: agentsLine.trim(), detail: 'Quitting stops them now; their runs are recorded as interrupted.',
      buttons: ['Quit', 'Keep running'], defaultId: 1, cancelId: 1, answers: ['now', 'keep'], runs: [],
    };
  }
  const agentsToo = agents ? ' (agents still working then are stopped)' : '';
  const goes = kind === 'restart' ? 'restarts to update' : 'quits';
  const verb = kind === 'restart' ? 'restart' : 'quit';
  if (tasks === null) {
    return {
      message: `${agentsLine}${HOST_TASKS_UNREAD}.`,
      detail: `${kind === 'restart' ? 'Restarting' : 'Quitting'} now stops ${agents ? 'them and ' : ''}any task running on this computer; the runs are recorded as interrupted.\n`
        + `Wait until they finish: Yawble ${goes} by itself once the host runs can be read and none is running or queued${agentsToo}.\n`
        + `Cancel: Yawble ${kind === 'restart' ? 'does not restart' : 'keeps running'}.`,
      buttons: ['Wait until they finish', `${capital(verb)} now`, 'Cancel'], defaultId: 0, cancelId: 2, answers: ['wait', 'now', 'keep'], runs: [],
    };
  }
  const them = tasks.length === 1 ? 'it' : 'them';
  return {
    message: `${agentsLine}${capital(hostRunsCount(tasks))} on this computer.`,
    detail: `${tasks.map((t) => hostRunLine(t, now, kind)).join('\n')}\n\n`
      + `Wait until they finish: Yawble ${goes} by itself when the last one ends${agentsToo}.\n`
      + `Stop them and ${verb}: Yawble stops ${them} (recorded as stopped), then ${goes}.\n`
      + `Cancel: Yawble and the runs keep going.`,
    buttons: ['Wait until they finish', `Stop them and ${verb}`, 'Cancel'], defaultId: 0, cancelId: 2, answers: ['wait', 'stop', 'keep'], runs: [...tasks],
  };
}

/** Which button of the question was pressed; an unknown one is Cancel. */
export function quitAnswer(q: QuitQuestion, response: number): QuitAnswer {
  return q.answers[response] ?? 'keep';
}

/** The core's answer to tasks.stop for one run, or why there was none. */
export interface StopResult {
  runId: HostRunId | null;
  task: string;
  stopped: boolean;
  text: string;
}

/** The core's tasks.stop waits up to 10 s for a running run's record: a little longer than that per run. */
export const STOP_ANSWER_MS = 12_000;

/**
 * Stop them and quit: asks the core to stop each listed run (tasks.stop { runId }), the queued ones first (newest first,
 * so none starts when the one ahead of it is stopped), then the running ones, one at a time. Each answer is waited for
 * at most limitMs; a failed call, a late one or an answer it cannot read is a run that did not stop, with why.
 */
export async function stopHostRuns(
  call: (method: string, params: Record<string, unknown>) => Promise<unknown>,
  runs: HostTask[],
  limitMs = STOP_ANSWER_MS,
  clock: WaitClock = realClock,
): Promise<StopResult[]> {
  const queued = runs.filter((t) => t.state === 'queued').sort((a, b) => runNumber(b.runId ?? 0) - runNumber(a.runId ?? 0));
  const order = [...queued, ...runs.filter((t) => t.state !== 'queued')];
  const out: StopResult[] = [];
  for (const t of order) {
    if (hostRunIdOf(t.runId) === null) { out.push({ runId: t.runId, task: t.task, stopped: false, text: 'its run number is not known' }); continue; }
    let timer: unknown = null;
    const late = new Promise<{ late: true }>((r) => { timer = clock.set(() => r({ late: true }), limitMs); });
    try {
      const answer = await Promise.race([call('tasks.stop', { runId: t.runId }).then((a) => ({ a }), (e: unknown) => ({ e })), late]);
      if ('late' in answer) out.push({ runId: t.runId, task: t.task, stopped: false, text: `no answer within ${Math.round(limitMs / 1000)} seconds` });
      else if ('e' in answer) out.push({ runId: t.runId, task: t.task, stopped: false, text: answer.e instanceof Error ? answer.e.message : String(answer.e) });
      else {
        const a = answer.a;
        const stopped = !!a && typeof a === 'object' ? Reflect.get(a, 'stopped') : undefined;
        const text: unknown = !!a && typeof a === 'object' ? Reflect.get(a, 'text') : undefined;
        if (typeof stopped !== 'boolean') out.push({ runId: t.runId, task: t.task, stopped: false, text: 'the answer could not be read' });
        else out.push({ runId: t.runId, task: t.task, stopped, text: typeof text === 'string' && text.trim() ? text.trim() : stopped ? 'stopped' : 'not stopped' });
      }
    } finally {
      clock.clear(timer);
    }
  }
  return out;
}

/**
 * The log line for one stop: "run 59 (test-ref) stopped: <text>"; one that did not stop says the app goes on anyway
 * because the person chose Stop them and quit (or restart).
 */
export function stopLogLine(r: StopResult, kind: WaitKind = 'quit'): string {
  if (r.stopped) return `run ${r.runId === null ? '?' : runLabel(r.runId)} (${r.task}) stopped: ${r.text}`;
  return `run ${r.runId === null ? '?' : runLabel(r.runId)} (${r.task}) did not stop: ${r.text}; ${kind === 'restart' ? 'restarting' : 'quitting'} anyway, as the person chose Stop them and ${kind}`;
}
