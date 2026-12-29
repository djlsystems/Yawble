import { mkdtempSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { afterAll, afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { DataFolderInUseError, startCore } from '../../src/main/core-process';
import { CoreKeeper, READY_LATE_MS, startApp, type StartParts } from '../../src/main/start-order';

// The order of a start, with a fake Electron and a fake core: no process, no window.
interface FakeCore { pid: number; exit: (code: number) => void }

function fixture(o: { lock?: boolean | null; background?: boolean; env?: NodeJS.ProcessEnv; inUseTries?: number } = {}) {
  const events: string[] = [];
  const log: string[] = [];
  const launches: { ready: () => FakeCore; holds: () => void; fail: (e: Error) => void }[] = [];
  let ready = false;
  let setReady = (): void => {};
  const whenReady = new Promise<void>((r) => { setReady = () => { ready = true; events.push('ready'); r(); }; });
  let secondInstance = (): void => {};
  let onHolds = (): void => {};
  let pid: number | null = null;
  let quitting = false;
  /** What Electron refuses before ready. */
  const needsReady = (what: string): void => { if (!ready) throw new Error(`${what} before ready`); events.push(what); };

  const keeper = new CoreKeeper<FakeCore, string>({
    launch: () => new Promise((resolve, reject) => {
      const mine = 100 + launches.length;
      pid = mine;
      events.push(`core ${mine}`);
      launches.push({
        ready: () => { const c: FakeCore = { pid: mine, exit: () => {} }; resolve(c); return c; },
        holds: () => onHolds(),
        fail: (e) => { pid = null; reject(e); },
      });
    }),
    onExit: (c, listener) => { c.exit = (code) => { pid = null; listener(code); }; },
    whenReady: () => whenReady,
    attach: (c) => { needsReady(`attach ${c.pid}`); return Promise.resolve(`client ${c.pid}`); },
    lost: () => events.push('lost'),
    quitting: () => quitting,
    reloadWindows: () => needsReady('reload'),
    refused: () => { void whenReady.then(() => needsReady('dialog')); },
    log: (t) => log.push(t),
    inUseTries: o.inUseTries ?? 0,
  });
  const parts: StartParts = {
    takeLock: o.lock === null ? null : () => { events.push('lock'); return o.lock ?? true; },
    onSecondInstance: (l) => { secondInstance = l; },
    quit: () => { quitting = true; events.push('quit'); },
    startCore: (holds) => { onHolds = holds; return keeper.start(); },
    corePid: () => pid,
    whenReady: () => whenReady,
    prepare: () => needsReady('prepare'),
    refused: () => { needsReady('dialog'); quitting = true; events.push('quit'); return Promise.resolve(); },
    startedInBackground: () => { needsReady('background?'); return o.background ?? false; },
    showMain: () => needsReady('window'),
    log: (t) => log.push(t),
    report: (t) => log.push(t),
    platform: 'linux',
    env: o.env ?? {},
  };
  return { events, log, launches, parts, keeper, setReady: () => setReady(), secondInstance: () => secondInstance(), pid: () => pid };
}

const settle = () => vi.advanceTimersByTimeAsync(0);
const rejected: unknown[] = [];
const onRejected = (e: unknown): void => { rejected.push(e); };

describe('the order of a start', () => {
  beforeEach(() => { rejected.length = 0; vi.useFakeTimers(); process.on('unhandledRejection', onRejected); });
  afterEach(async () => {
    vi.useRealTimers();
    await new Promise((r) => setImmediate(r));
    process.off('unhandledRejection', onRejected);
    expect(rejected).toEqual([]);
  });

  it('starts the core and writes the log lines before it returns, also when nothing runs afterwards', () => {
    const f = fixture();
    startApp(f.parts);
    // No await: with the main thread held by Electron nothing after this line would run.
    expect(f.events).toEqual(['lock', 'core 100']);
    expect(f.log).toEqual([
      'single-instance lock: won',
      'waiting for Electron to be ready (it needs a display; the core does not wait for it)',
    ]);
  });

  it('ready never comes: the core runs, no window, and one line says why after the set time', async () => {
    const f = fixture({ env: { WAYLAND_DISPLAY: 'wayland-0' } });
    startApp(f.parts);
    f.launches[0]!.holds();
    f.launches[0]!.ready();
    await vi.advanceTimersByTimeAsync(READY_LATE_MS - 1);
    expect(f.log.filter((l) => l.includes('not ready after'))).toEqual([]);
    await vi.advanceTimersByTimeAsync(READY_LATE_MS * 10);
    const late = f.log.filter((l) => l.includes('not ready after'));
    expect(late).toHaveLength(1);
    expect(late[0]).toContain('no display');
    expect(late[0]).toContain('the core runs (process 100)');
    expect(late[0]).toContain('DISPLAY not set, WAYLAND_DISPLAY set');
    expect(f.events).toEqual(['lock', 'core 100']);
  });

  it('ready comes late: one core, set up before the one window', async () => {
    const f = fixture();
    startApp(f.parts);
    f.launches[0]!.holds();
    f.launches[0]!.ready();
    await vi.advanceTimersByTimeAsync(READY_LATE_MS * 3);
    f.setReady();
    await settle();
    expect(f.events.filter((e) => e.startsWith('core'))).toEqual(['core 100']);
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    expect(f.events.indexOf('prepare')).toBeLessThan(f.events.indexOf('window'));
    expect(f.log.some((l) => /^Electron is ready after \d+\.\d s$/.test(l))).toBe(true);
    expect(f.log.at(-1)).toBe('the window opened');
    await expect(f.keeper.client()).resolves.toBe('client 100');
  });

  it('ready comes at once: no window before the core holds the data folder, and no late line', async () => {
    const f = fixture({ lock: null });
    startApp(f.parts);
    f.setReady();
    await settle();
    expect(f.events).toEqual(['core 100', 'ready', 'prepare']);
    f.launches[0]!.holds();
    await settle();
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(READY_LATE_MS * 2);
    expect(f.log.some((l) => l.includes('not ready after'))).toBe(false);
  });

  it('started in the background: no window, and the log says so', async () => {
    const f = fixture({ background: true });
    startApp(f.parts);
    f.launches[0]!.holds();
    f.setReady();
    await settle();
    expect(f.events).not.toContain('window');
    expect(f.log.at(-1)).toBe('no window opened: started in the background');
  });

  it('the lock is not won: no core, the start ends', async () => {
    const f = fixture({ lock: false });
    startApp(f.parts);
    f.setReady();
    await settle();
    expect(f.events).toEqual(['lock', 'quit', 'ready']);
    expect(f.log).toHaveLength(1);
    expect(f.log[0]).toContain('not won');
  });

  it('the data folder is in use before ready: logged at once, the dialog only after ready, then quit', async () => {
    const f = fixture({ lock: null });
    startApp(f.parts);
    f.launches[0]!.fail(new DataFolderInUseError('another Yawble is using this data folder (pid 7)'));
    await settle();
    expect(f.log).toContain('another Yawble is using this data folder (pid 7)');
    expect(f.events).toEqual(['core 100']);
    f.setReady();
    await settle();
    expect(f.events).toEqual(['core 100', 'ready', 'prepare', 'dialog', 'quit']);
  });

  it('the core exits before ready: it is started again, and nothing that needs ready is touched', async () => {
    const f = fixture();
    startApp(f.parts);
    f.launches[0]!.holds();
    const c = f.launches[0]!.ready();
    await settle();
    c.exit(1);
    await settle();
    f.launches[1]!.ready();
    await settle();
    expect(f.events).toEqual(['lock', 'core 100', 'lost', 'core 101']);
    f.setReady();
    await settle();
    expect(f.events).not.toContain('attach 100'); // the core that is gone is never connected to
    expect(f.events.filter((e) => e === 'attach 101')).toHaveLength(1);
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    await expect(f.keeper.client()).resolves.toBe('client 101');
  });

  it('a core that keeps exiting before ready is left stopped, and the window still opens', async () => {
    const f = fixture();
    startApp(f.parts);
    f.launches[0]!.holds();
    for (let i = 0; i < 3; i++) {
      const c = f.launches[i]!.ready();
      await settle();
      c.exit(1);
      await settle();
    }
    expect(f.launches).toHaveLength(3);
    expect(f.log).toContain('the core keeps exiting; not starting it again');
    f.setReady();
    await settle();
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    await expect(f.keeper.client()).rejects.toThrow('exited before Electron was ready');
  });

  it.each([false, true])('opened again before ready (background switch: %s): remembered, one window after ready', async (background) => {
    const f = fixture({ background });
    startApp(f.parts);
    f.launches[0]!.holds();
    f.secondInstance();
    await settle();
    expect(f.events).not.toContain('window');
    expect(f.log.at(-1)).toContain('opened again before Electron is ready');
    f.setReady();
    await settle();
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    f.secondInstance(); // after ready: the open window comes forward at once
    expect(f.events.filter((e) => e === 'window')).toHaveLength(2);
  });

  it('a core of a shell ended by force still holds the folder: the start tries again, one core at a time', async () => {
    const f = fixture({ inUseTries: 10 });
    startApp(f.parts);
    f.setReady();
    for (let i = 0; i < 2; i++) {
      f.launches[i]!.fail(new DataFolderInUseError('another Yawble is using this data folder (pid 7)'));
      await settle();
      expect(f.launches).toHaveLength(i + 1); // not before the wait is over
      await vi.advanceTimersByTimeAsync(1000);
      expect(f.launches).toHaveLength(i + 2);
    }
    f.launches[2]!.holds();
    f.launches[2]!.ready();
    await settle();
    expect(f.events).not.toContain('dialog');
    expect(f.events.filter((e) => e === 'window')).toHaveLength(1);
    expect(f.log.filter((l) => l.includes('trying again'))).toHaveLength(1);
  });

  it('the folder stays in use: the tries end and the dialog comes', async () => {
    const f = fixture({ inUseTries: 2 });
    startApp(f.parts);
    f.setReady();
    for (let i = 0; i < 3; i++) {
      f.launches[i]!.fail(new DataFolderInUseError('another Yawble is using this data folder (pid 7)'));
      await vi.advanceTimersByTimeAsync(1000);
    }
    expect(f.launches).toHaveLength(3);
    expect(f.events.filter((e) => e === 'dialog')).toHaveLength(1);
    expect(f.events).not.toContain('window');
  });

  it('a restart that finds the folder taken before ready waits with its dialog', async () => {
    const f = fixture();
    startApp(f.parts);
    f.launches[0]!.holds();
    const c = f.launches[0]!.ready();
    await settle();
    c.exit(0);
    await settle();
    f.launches[1]!.fail(new DataFolderInUseError('another Yawble is using this data folder (pid 7)'));
    await settle();
    expect(f.events).not.toContain('dialog');
    f.setReady();
    await settle();
    expect(f.events.filter((e) => e === 'dialog')).toHaveLength(1);
  });
});

describe('startCore while the main thread is held', () => {
  const dataDir = mkdtempSync(path.join(os.tmpdir(), 'yawble-start-order-'));
  afterAll(() => rmSync(dataDir, { recursive: true, force: true }));
  const fake = (code: string) => ({ command: process.execPath, args: ['-e', code, '--'] });

  it('an overdue READY timer does not reject a core whose READY line waits to be read', async () => {
    let pid: number | undefined;
    const starting = startCore(
      fake(`console.log('YAWBLE-STARTING'); console.log('YAWBLE-READY held-address'); process.stdin.on('end', () => process.exit(0)); process.stdin.resume();`),
      { dataDir, timeoutMs: 500, onSpawned: (c) => { pid = c.pid; } },
    );
    expect(pid).toBeGreaterThan(0); // spawned before startCore returned
    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 4000); // no timer and no pipe read, as when Electron holds the thread
    const core = await starting;
    expect(core.address).toBe('held-address');
    core.child.stdin!.end();
    await new Promise((r) => core.child.once('exit', r));
  }, 30_000);

  it('a core that never says READY is still rejected', async () => {
    let end = (): void => {};
    const starting = startCore(fake('process.stdin.on(\'end\', () => process.exit(0)); process.stdin.resume();'),
      { dataDir, timeoutMs: 200, onSpawned: (c) => { end = () => { c.stdin!.end(); }; } });
    await expect(starting).rejects.toThrow('did not report READY in time');
    end();
  }, 30_000);
});
