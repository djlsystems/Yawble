import { describe, expect, it } from 'vitest';
import { HostTaskWait, quitAnswer, quitQuestion, type WaitClock, type WaitState } from '../../src/main/hostTaskWait';
import { hostTasksOf, hostTasksRunning, whenTheyEnd, type HostTask } from '../../src/shared/hostTasks';

// Fakes only: a fake overview reader and a fake clock; nothing restarts, quits or runs.
const task = (name: string, extra: Partial<HostTask> = {}): HostTask => ({
  task: name, team: 'Deploy', teamId: 3, runId: 41, startedAt: '2026-12-05T10:00:00Z', script: null, ...extra,
});
const overview = (tasks?: HostTask[]) => ({ slots: { running: 0, limit: 4, queued: 0 }, teams: [], ...(tasks ? { hostTasks: tasks } : {}) });

/** A clock whose timers run only when the test says so. */
function fakeClock() {
  let timers: { fn: () => void; ms: number; id: number }[] = [];
  let id = 0;
  const clock: WaitClock = {
    set: (fn, ms) => { timers.push({ fn, ms, id: ++id }); return id; },
    clear: (h) => { timers = timers.filter((t) => t.id !== h); },
  };
  return {
    clock,
    pending: () => timers.length,
    /** Fires the timers due now, then lets the reads settle. */
    async tick() {
      const due = timers;
      timers = [];
      for (const t of due) t.fn();
      await settle();
    },
  };
}
const settle = () => new Promise((r) => setTimeout(r, 0));

/** A reader answering from a script of answers; the last repeats. An Error answer is a failed read. */
function reader(answers: unknown[]) {
  let i = 0;
  const reads = { count: 0 };
  const read = async () => {
    reads.count++;
    const a = answers[Math.min(i++, answers.length - 1)];
    if (a instanceof Error) throw a;
    return a;
  };
  return { read, reads };
}

describe('hostTaskWait', () => {
  it('runs the action once, only after the listed task ends', async () => {
    const c = fakeClock();
    const r = reader([overview([task('release-mac')]), overview([task('release-mac')]), overview([]), overview([])]);
    let runs = 0;
    const w = new HostTaskWait(r.read, { clock: c.clock, everyMs: 5000 });
    w.start('restart', () => { runs++; }, [task('release-mac')]);
    await settle();
    expect(runs).toBe(0);
    expect(w.state()).toEqual({ kind: 'restart', tasks: ['release-mac'], error: null });
    await c.tick();
    expect(runs).toBe(0);
    await c.tick(); // the overview lists none now
    expect(runs).toBe(1);
    expect(w.state().kind).toBeNull();
    expect(c.pending()).toBe(0);
    await c.tick();
    await c.tick();
    expect(runs).toBe(1);
    expect(r.reads.count).toBe(3);
  });

  it('a task that already ended runs the action at the first read', async () => {
    const c = fakeClock();
    let runs = 0;
    const w = new HostTaskWait(reader([overview([])]).read, { clock: c.clock });
    w.start('quit', () => { runs++; }, [task('release-linux')]);
    await settle();
    expect(runs).toBe(1);
  });

  it('cancel: the action never runs', async () => {
    const c = fakeClock();
    let runs = 0;
    const w = new HostTaskWait(reader([overview([task('release-mac')]), overview([])]).read, { clock: c.clock });
    w.start('restart', () => { runs++; });
    await settle();
    expect(w.cancel()).toBe(true);
    expect(w.state().kind).toBeNull();
    expect(c.pending()).toBe(0);
    await c.tick();
    expect(runs).toBe(0);
    expect(w.cancel()).toBe(false);
  });

  it('a cancel while a read is out: the answer that comes back does nothing', async () => {
    let answer: (v: unknown) => void = () => {};
    let runs = 0;
    const w = new HostTaskWait(() => new Promise((r) => { answer = r; }), { clock: fakeClock().clock });
    w.start('restart', () => { runs++; });
    w.cancel();
    answer(overview([]));
    await settle();
    expect(runs).toBe(0);
  });

  it('cancel of the other kind leaves the wait', async () => {
    const c = fakeClock();
    const w = new HostTaskWait(reader([overview([task('release-mac')])]).read, { clock: c.clock });
    w.start('restart', () => {});
    await settle();
    expect(w.cancel('quit')).toBe(false);
    expect(w.state().kind).toBe('restart');
  });

  it('a read that fails, or answers no overview, keeps waiting and never runs the action', async () => {
    const c = fakeClock();
    const r = reader([new Error('the core is not running'), null, 'garbage', overview([task('release-mac')]), overview([])]);
    let runs = 0;
    const w = new HostTaskWait(r.read, { clock: c.clock });
    w.start('restart', () => { runs++; }, [task('release-mac')]);
    await settle();
    for (let i = 0; i < 3; i++) {
      expect(runs).toBe(0);
      expect(w.state().kind).toBe('restart');
      await c.tick();
    }
    expect(runs).toBe(0);
    await c.tick();
    expect(runs).toBe(1);
  });

  it('an older core without hostTasks: nothing to wait for', async () => {
    let runs = 0;
    const w = new HostTaskWait(reader([overview()]).read, { clock: fakeClock().clock });
    w.start('quit', () => { runs++; });
    await settle();
    expect(runs).toBe(1);
  });

  it('a new start replaces the pending one: only the latest action runs', async () => {
    const c = fakeClock();
    const r = reader([overview([task('a')]), overview([task('a')]), overview([])]);
    const ran: string[] = [];
    const w = new HostTaskWait(r.read, { clock: c.clock });
    w.start('restart', () => { ran.push('restart'); });
    await settle();
    w.start('quit', () => { ran.push('quit'); });
    await settle();
    expect(c.pending()).toBe(1);
    await c.tick();
    expect(ran).toEqual(['quit']);
  });

  it('follows the task names, and tells each change', async () => {
    const c = fakeClock();
    const seen: WaitState[] = [];
    const r = reader([overview([task('release-mac'), task('release-linux')]), overview([task('release-linux')]), overview([])]);
    const w = new HostTaskWait(r.read, { clock: c.clock, onChange: (s) => seen.push(s) });
    w.start('restart', () => {}, [task('release-mac')]);
    await settle();
    expect(w.state().tasks).toEqual(['release-mac', 'release-linux']);
    await c.tick();
    expect(w.state().tasks).toEqual(['release-linux']);
    await c.tick();
    expect(seen.map((s) => s.kind)).toEqual(['restart', 'restart', 'restart', null]);
  });

  it('an action that fails after waiting leaves its error, told once', async () => {
    const w = new HostTaskWait(reader([overview([])]).read, { clock: fakeClock().clock });
    w.start('restart', async () => { throw new Error('cannot install this update: the bundle changed'); });
    await settle();
    expect(w.state()).toEqual({ kind: null, tasks: [], error: 'cannot install this update: the bundle changed' });
    expect(w.takeError()).toBe('cannot install this update: the bundle changed');
    expect(w.takeError()).toBeNull();
  });
});

describe('the quit question', () => {
  it('nothing running: no question', () => {
    expect(quitQuestion(0, 0, [])).toBeNull();
  });

  it('agents only: as before, Quit or Keep running', () => {
    const q = quitQuestion(2, 1, [])!;
    expect(q.message).toBe('1 agent, 1 script running.');
    expect(q.buttons).toEqual(['Quit', 'Keep running']);
    expect(q.detail).toBe('Quitting stops them now; their runs are recorded as interrupted.');
    expect(quitAnswer(q, 0)).toBe('now');
    expect(quitAnswer(q, 1)).toBe('keep');
  });

  it('only a host task (no agent running) still asks, names the task and team, and offers to wait', () => {
    const q = quitQuestion(0, 0, [task('release-mac')])!;
    expect(q).not.toBeNull();
    expect(q.message).toBe('release-mac (Deploy) is running on this computer.');
    expect(q.buttons).toEqual(['Wait, then quit', 'Quit now', 'Keep running']);
    expect(q.detail).toContain('Quitting now stops it');
    expect(q.detail).toContain('Yawble quits by itself when release-mac ends.');
    expect(q.cancelId).toBe(2);
    expect([0, 1, 2].map((r) => quitAnswer(q, r))).toEqual(['wait', 'now', 'keep']);
  });

  it('agents, scripts and host tasks together are all named', () => {
    const q = quitQuestion(3, 1, [task('release-mac', { script: 'release-watcher' }), task('release-linux', { team: null })])!;
    expect(q.message).toBe('2 agents, 1 script running. release-mac (Deploy, started by the script release-watcher) and release-linux are running on this computer.');
    expect(q.detail).toContain('when release-mac and release-linux end (agents still working then are stopped)');
  });
});

describe('host tasks in app.overview', () => {
  it('an older core (no field), or one that sends something else: none', () => {
    expect(hostTasksOf(overview())).toEqual([]);
    expect(hostTasksOf(null)).toEqual([]);
    expect(hostTasksOf({ hostTasks: 'release-mac' })).toEqual([]);
    expect(hostTasksOf({ hostTasks: [null, 7, { team: 'Deploy' }, { task: '   ' }] })).toEqual([]);
  });

  it('keeps the entries with a task name, oldest first as sent; wrong types read as unknown', () => {
    const got = hostTasksOf({ hostTasks: [{ task: ' release-mac ', team: 5, teamId: 'x', runId: 9, startedAt: '2026-12-05T10:00:00Z', script: '' }, task('release-linux')] });
    expect(got.map((t) => t.task)).toEqual(['release-mac', 'release-linux']);
    expect(got[0]).toMatchObject({ team: null, teamId: null, script: null, runId: 9 });
  });

  it('reads plainly', () => {
    expect(hostTasksRunning([])).toBe('');
    expect(hostTasksRunning([task('release-mac')])).toBe('release-mac (Deploy) is running on this computer');
    expect(hostTasksRunning([task('a'), task('b'), task('c', { team: null, script: 's' })])).toBe('a (Deploy), b (Deploy) and c (started by the script s) are running on this computer');
    expect(whenTheyEnd(['release-mac'])).toBe('release-mac ends');
    expect(whenTheyEnd([])).toBe('the host task ends');
  });
});
