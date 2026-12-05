import { hostTaskNames, hostTasksOf, hostTasksRunning, whenTheyEnd, type HostTask } from '../shared/hostTasks';
import { runningWords } from '../shared/uiText';

/**
 * Restart to update and Quit can wait for the tasks running on this computer itself (a release build, say) to end.
 * The wait lives here in the app's main process, so closing the window does not drop it. It reads app.overview
 * every few seconds and does the restart or the quit once, as soon as no host task is listed. A read that fails
 * keeps waiting: it never restarts or quits on a guess.
 */
export type WaitKind = 'restart' | 'quit';

/** What is pending: which action, and the tasks it waits for (their names, from the last read). */
export interface WaitState {
  kind: WaitKind | null;
  tasks: string[];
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
  private kind: WaitKind | null = null;
  private action: (() => unknown) | null = null;
  private tasks: string[] = [];
  private error: string | null = null;
  private timer: unknown = null;
  /** Bumped by every start and cancel: a read that comes back for an older wait does nothing. */
  private generation = 0;

  constructor(
    private readonly read: () => Promise<unknown>,
    private readonly opts: { everyMs?: number; clock?: WaitClock; onChange?: (s: WaitState) => void } = {},
  ) {}

  private get clock(): WaitClock { return this.opts.clock ?? realClock; }

  state(): WaitState {
    return { kind: this.kind, tasks: [...this.tasks], error: this.error };
  }

  /** The failure of the last action, once: the window shows it, then it is gone. */
  takeError(): string | null {
    const e = this.error;
    this.error = null;
    return e;
  }

  /**
   * Waits for the host tasks to end, then runs the action once. A wait already pending is replaced (the person's
   * latest answer counts). tasks: what is known to run now, shown until the first read.
   */
  start(kind: WaitKind, action: () => unknown, tasks: HostTask[] = []): void {
    this.stopTimer();
    this.generation++;
    this.kind = kind;
    this.action = action;
    this.tasks = hostTaskNames(tasks);
    this.error = null;
    this.changed();
    void this.tick(this.generation);
  }

  /** Stops waiting; the action never runs. Only the given kind, when one is given. True when a wait was stopped. */
  cancel(kind?: WaitKind): boolean {
    if (!this.kind || (kind && kind !== this.kind)) return false;
    this.stopTimer();
    this.generation++;
    this.kind = null;
    this.action = null;
    this.tasks = [];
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
    if (gen !== this.generation) return; // cancelled or replaced meanwhile
    // No answer, or not an overview: keep waiting.
    if (!overview || typeof overview !== 'object') { this.next(gen); return; }
    const tasks = hostTasksOf(overview);
    if (tasks.length > 0) {
      const names = hostTaskNames(tasks);
      if (names.join('\n') !== this.tasks.join('\n')) { this.tasks = names; this.changed(); }
      this.next(gen);
      return;
    }
    const action = this.action;
    this.generation++;
    this.kind = null;
    this.action = null;
    this.tasks = [];
    try {
      await action?.();
    } catch (e) {
      this.error = e instanceof Error ? e.message : String(e);
    }
    this.changed();
  }

  private next(gen: number): void {
    this.timer = this.clock.set(() => void this.tick(gen), this.opts.everyMs ?? WAIT_READ_MS);
  }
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

/** Asks while agents or scripts run, or a task runs on this computer itself (even with no agent running). */
export function quitQuestion(running: number, scripts: number, tasks: HostTask[]): QuitQuestion | null {
  if (running <= 0 && tasks.length === 0) return null;
  const lines: string[] = [];
  if (running > 0) lines.push(`${runningWords(running, scripts)}.`);
  if (tasks.length > 0) lines.push(`${hostTasksRunning(tasks)}.`);
  const message = lines.join(' ');
  if (tasks.length === 0) {
    return { message, detail: 'Quitting stops them now; their runs are recorded as interrupted.', buttons: ['Quit', 'Keep running'], defaultId: 1, cancelId: 1 };
  }
  const one = tasks.length === 1 && running <= 0;
  const detail = `${one ? 'Quitting now stops it; its run is recorded' : 'Quitting now stops them; their runs are recorded'} as interrupted. `
    + `Wait, then quit: Yawble quits by itself when ${whenTheyEnd(hostTaskNames(tasks))}${running > 0 ? ' (agents still working then are stopped)' : ''}.`;
  return { message, detail, buttons: ['Wait, then quit', 'Quit now', 'Keep running'], defaultId: 0, cancelId: 2 };
}

/** Which button of the question was pressed. */
export function quitAnswer(q: QuitQuestion, response: number): QuitAnswer {
  if (q.buttons.length === 3) return response === 0 ? 'wait' : response === 1 ? 'now' : 'keep';
  return response === 0 ? 'now' : 'keep';
}
