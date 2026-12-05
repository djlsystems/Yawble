import { HOST_TASKS_UNREAD, hostTaskNames, hostTasksOf, hostTasksRunning, whenTheyEnd, type HostTask } from '../shared/hostTasks';
import { runningWords } from '../shared/uiText';

/**
 * Restart to update and Quit can wait for the tasks running on this computer itself (a release build, say) to end.
 * The wait lives here in the app's main process, so closing the window does not drop it. It reads app.overview
 * every few seconds and does the restart or the quit once, as soon as no host task is listed. A read that fails, or
 * an overview saying the host tasks could not be read (hostTasks: null), keeps waiting: it never restarts or quits on
 * a guess.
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

/** The question before quitting, or null when nothing would be stopped (quit at once). */
export interface QuitQuestion {
  message: string;
  detail: string;
  buttons: string[];
  defaultId: number;
  cancelId: number;
}
export type QuitAnswer = 'wait' | 'now' | 'keep';

/**
 * Asks while agents or scripts run, or a task runs on this computer itself (even with no agent running), or the host
 * tasks could not be read (tasks null: one may be running).
 */
export function quitQuestion(running: number, scripts: number, tasks: HostTask[] | null): QuitQuestion | null {
  if (running <= 0 && tasks !== null && tasks.length === 0) return null;
  const lines: string[] = [];
  if (running > 0) lines.push(`${runningWords(running, scripts)}.`);
  if (tasks === null) lines.push(`${HOST_TASKS_UNREAD}.`);
  else if (tasks.length > 0) lines.push(`${hostTasksRunning(tasks)}.`);
  const message = lines.join(' ');
  if (tasks !== null && tasks.length === 0) {
    return { message, detail: 'Quitting stops them now; their runs are recorded as interrupted.', buttons: ['Quit', 'Keep running'], defaultId: 1, cancelId: 1 };
  }
  const agentsToo = running > 0 ? ' (agents still working then are stopped)' : '';
  const detail = tasks === null
    ? `Quitting now stops ${running > 0 ? 'them and ' : ''}any task running on this computer; the runs are recorded as interrupted. `
      + `Wait, then quit: Yawble quits by itself once the tasks can be read and none is running${agentsToo}.`
    : `${tasks.length === 1 && running <= 0 ? 'Quitting now stops it; its run is recorded' : 'Quitting now stops them; their runs are recorded'} as interrupted. `
      + `Wait, then quit: Yawble quits by itself when ${whenTheyEnd(hostTaskNames(tasks))}${agentsToo}.`;
  return { message, detail, buttons: ['Wait, then quit', 'Quit now', 'Keep running'], defaultId: 0, cancelId: 2 };
}

/** Which button of the question was pressed. */
export function quitAnswer(q: QuitQuestion, response: number): QuitAnswer {
  if (q.buttons.length === 3) return response === 0 ? 'wait' : response === 1 ? 'now' : 'keep';
  return response === 0 ? 'now' : 'keep';
}
