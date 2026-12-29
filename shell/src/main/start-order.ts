import { DataFolderInUseError } from './core-process';

// The order of a start. Electron's "ready" does not come while the computer has no display (a remote login whose only
// monitor exists while a client is connected), and Electron may then hold the whole main thread: no timer, no callback
// runs. So the lock, the core's process and the log lines about them happen synchronously while the main script runs,
// and everything that needs ready (dialogs, sessions, notifications, the tray, windows) waits for it.

/** How long ready may take before the shell log says why nothing shows. */
export const READY_LATE_MS = 30_000;

export interface StartParts {
  /** Asks for the single-instance lock; null for a run with its own data folder, which takes none. */
  takeLock: (() => boolean) | null;
  onSecondInstance(listener: () => void): void;
  quit(): void;
  /** Starts the core's process before it returns; onHolds: the core holds the data folder. */
  startCore(onHolds: () => void): Promise<unknown>;
  /** The core's process while it runs. */
  corePid(): number | null;
  whenReady(): Promise<unknown>;
  /** Everything set up once at ready, before a window opens. */
  prepare(): void;
  /** Another Yawble holds the data folder: the dialog, then quit. */
  refused(e: DataFolderInUseError): Promise<void>;
  startedInBackground(): boolean;
  showMain(): void;
  /** Writes to the shell log's file, synchronously. */
  log(text: string): void;
  /** An error: to standard error and the shell log. */
  report(text: string): void;
  platform: NodeJS.Platform;
  env: NodeJS.ProcessEnv;
}

export function startApp(p: StartParts): void {
  let prepared = false;
  let openAsked = false;
  if (p.takeLock) {
    if (!p.takeLock()) {
      p.log('single-instance lock: not won, another Yawble is open; this start ends');
      p.quit();
      return;
    }
    p.log('single-instance lock: won');
    p.onSecondInstance(() => {
      if (prepared) { p.showMain(); return; }
      openAsked = true;
      p.log('Yawble was opened again before Electron is ready: the window opens when it is');
    });
  } else p.log('single-instance lock: not asked for (this run has its own data folder)');

  let holds = (): void => {};
  const holdsDataFolder = new Promise<void>((resolve) => { holds = resolve; });
  const first = p.startCore(holds);
  first.catch((e: unknown) => p.report(message(e)));
  // A core that never says it holds the folder (an older one through YAWBLE_CORE_PATH) is waited for until READY or its exit.
  const outcome = Promise.race([holdsDataFolder.then(() => null), first.then(() => null, (e: unknown) => e)]);

  const began = performance.now();
  const seconds = (): string => ((performance.now() - began) / 1000).toFixed(1);
  p.log('waiting for Electron to be ready (it needs a display; the core does not wait for it)');
  const late = setTimeout(() => {
    const pid = p.corePid();
    p.log(`Electron is not ready after ${seconds()} s: no display to show a window on, most likely; `
      + `${pid === null ? 'the core does not run' : `the core runs (process ${pid})`}${displayText(p.platform, p.env)}`);
  }, READY_LATE_MS);
  p.whenReady().then(async () => {
    clearTimeout(late);
    p.log(`Electron is ready after ${seconds()} s`);
    p.prepare();
    prepared = true;
    const refused = await outcome;
    if (refused instanceof DataFolderInUseError) { await p.refused(refused); return; }
    if (!openAsked && p.startedInBackground()) { p.log('no window opened: started in the background'); return; }
    p.showMain();
    p.log('the window opened');
  }).catch((e: unknown) => { clearTimeout(late); p.report(`the start failed: ${message(e)}`); });
}

/** On Linux, whether the session's display variables reached this process. */
function displayText(platform: NodeJS.Platform, env: NodeJS.ProcessEnv): string {
  if (platform !== 'linux') return '';
  const set = (name: string): string => `${name} ${env[name] ? 'set' : 'not set'}`;
  return `; ${set('DISPLAY')}, ${set('WAYLAND_DISPLAY')}`;
}

function message(e: unknown): string {
  return e instanceof Error ? e.message : String(e);
}

export interface CoreParts<C, K> {
  /** Starts the core's process before it returns; resolves once the core reported READY. */
  launch(): Promise<C>;
  onExit(core: C, listener: (code: number | null) => void): void;
  whenReady(): Promise<unknown>;
  /** The connection to a running core, and what it feeds (windows, notifications): only called after ready. */
  attach(core: C): Promise<K>;
  /** The running core exited. */
  lost(): void;
  quitting(): boolean;
  /** After ready: every open window loads its page again. */
  reloadWindows(): void;
  /** Another Yawble took the data folder while ours was down. */
  refused(e: DataFolderInUseError): void;
  /** Writes to the shell log. */
  log(text: string): void;
  /** How often a first start that finds the data folder in use tries again, a second apart. */
  inUseTries: number;
}

/**
 * Keeps one core running. The core leaves on its own after ops.restore (the database file was replaced); it is started
 * again and the windows reload on the new one. A core that keeps dying (more than 3 times in a minute) is left stopped.
 */
export class CoreKeeper<C, K> {
  private readonly starts: number[] = [];
  private current: C | null = null;
  private attached: Promise<K> = Promise.reject(new Error('the core is not started'));

  constructor(private readonly p: CoreParts<C, K>) {
    this.attached.catch(() => {}); // replaced at start; never an unhandled rejection
  }

  /** The connection to the newest core. */
  client(): Promise<K> { return this.attached; }

  /** The first start. The core's process is started before this returns. */
  start(): Promise<K> {
    this.starts.push(Date.now());
    return this.run(this.p.inUseTries);
  }

  private run(tries: number): Promise<K> {
    const mine = this.open(tries);
    mine.catch(() => {});
    this.attached = mine;
    return mine;
  }

  private async open(tries: number): Promise<K> {
    const core = await this.launch(tries);
    this.current = core;
    this.p.onExit(core, (code) => {
      if (this.current === core) this.current = null;
      this.p.log(`the core exited (${code})`);
      this.p.lost();
      if (!this.p.quitting()) void this.restart();
    });
    await this.p.whenReady();
    if (this.current !== core) throw new Error('the core exited before Electron was ready');
    return this.p.attach(core);
  }

  /**
   * A shell that was ended by force leaves a core that takes a moment to stop and still holds the data folder, so a
   * refused first start tries again before it says that another Yawble is running.
   */
  private async launch(tries: number): Promise<C> {
    for (let left = tries; ; left--) {
      try {
        return await this.p.launch();
      } catch (e) {
        if (!(e instanceof DataFolderInUseError) || left <= 0 || this.p.quitting()) throw e;
        if (left === tries) this.p.log(`${e.message}; trying again for ${tries} s`);
        await new Promise((r) => setTimeout(r, 1000));
        if (this.p.quitting()) throw e;
      }
    }
  }

  private async restart(): Promise<void> {
    const now = Date.now();
    while (this.starts.length > 0 && now - this.starts[0]! > 60_000) this.starts.shift();
    if (this.starts.length >= 3) {
      this.p.log('the core keeps exiting; not starting it again');
      return;
    }
    this.starts.push(now);
    this.p.log('starting the core again');
    const mine = this.run(0);
    try {
      await mine;
      this.p.reloadWindows();
    } catch (e) {
      if (this.attached !== mine) return; // this core exited too, and a newer start took over
      // Another Yawble took the data folder while ours was down: say so and quit, never a window on a core that is not there.
      if (e instanceof DataFolderInUseError) { this.p.refused(e); return; }
      this.p.log(`the core did not start again: ${message(e)}`);
      // Reload anyway: each page's first call then fails with the core's reason (its "fatal:" lines), which it shows.
      await this.p.whenReady();
      this.p.reloadWindows();
    }
  }
}
