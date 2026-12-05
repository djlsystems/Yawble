import { describe, expect, it } from 'vitest';
import { beforeQuit, freshWork, HostTaskWait, quitAnswer, quitQuestion, type WaitClock, type WaitState } from '../../src/main/hostTaskWait';
import { hostTasksLogText, hostTasksOf, hostTasksRunning, whenTheyEnd, whenWaitEnds, type HostTask } from '../../src/shared/hostTasks';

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
    expect(w.state()).toEqual({ kind: 'restart', quit: false, tasks: ['release-mac'], tasksUnknown: false, error: null });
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

  it('a new start of the same kind replaces the pending one: only the latest action runs', async () => {
    const c = fakeClock();
    const r = reader([overview([task('a')]), overview([task('a')]), overview([])]);
    const ran: string[] = [];
    const w = new HostTaskWait(r.read, { clock: c.clock });
    w.start('quit', () => { ran.push('first'); });
    await settle();
    w.start('quit', () => { ran.push('latest'); });
    await settle();
    expect(c.pending()).toBe(1);
    await c.tick();
    expect(ran).toEqual(['latest']);
  });

  it('a quit wait chosen while a restart waits keeps the restart: the restart runs, the quit is not needed', async () => {
    const c = fakeClock();
    const r = reader([overview([task('a')]), overview([task('a')]), overview([])]);
    const ran: string[] = [];
    const w = new HostTaskWait(r.read, { clock: c.clock });
    w.start('restart', () => { ran.push('restart'); });
    await settle();
    w.start('quit', () => { ran.push('quit'); });
    await settle();
    expect(w.state()).toMatchObject({ kind: 'restart', quit: true });
    expect(c.pending()).toBe(1);
    await c.tick();
    expect(ran).toEqual(['restart']);
    expect(w.state()).toMatchObject({ kind: null, quit: false });
    expect(c.pending()).toBe(0);
  });

  it('a quit waiting beside a restart quits when the restart fails, and the failure is kept', async () => {
    const c = fakeClock();
    const ran: string[] = [];
    const w = new HostTaskWait(reader([overview([task('a')]), overview([])]).read, { clock: c.clock });
    w.start('restart', () => { ran.push('restart'); throw new Error('cannot install this update'); });
    await settle();
    expect(ran).toEqual([]);
    w.start('quit', () => { ran.push('quit'); }); // its read lists none: the restart runs, fails, and the quit follows
    await settle();
    expect(ran).toEqual(['restart', 'quit']);
    expect(w.takeError()).toBe('cannot install this update');
  });

  it('cancelling the restart leaves the quit waiting, and the other way round', async () => {
    const c = fakeClock();
    const ran: string[] = [];
    const w = new HostTaskWait(reader([overview([task('a')]), overview([task('a')]), overview([])]).read, { clock: c.clock });
    w.start('restart', () => { ran.push('restart'); });
    w.start('quit', () => { ran.push('quit'); });
    await settle();
    expect(w.cancel('restart')).toBe(true);
    expect(w.state()).toMatchObject({ kind: 'quit', quit: true, tasks: ['a'] });
    expect(c.pending()).toBe(1);
    await c.tick();
    await c.tick();
    expect(ran).toEqual(['quit']);

    const w2 = new HostTaskWait(reader([overview([task('a')])]).read, { clock: fakeClock().clock });
    w2.start('restart', () => {});
    w2.start('quit', () => {});
    await settle();
    expect(w2.cancel('quit')).toBe(true);
    expect(w2.state()).toMatchObject({ kind: 'restart', quit: false });
    expect(w2.cancel()).toBe(true);
    expect(w2.state().kind).toBeNull();
  });

  it('hostTasks null (the core could not read them) keeps waiting and says so; never runs the action', async () => {
    const c = fakeClock();
    const seen: WaitState[] = [];
    const r = reader([{ ...overview(), hostTasks: null }]);
    let runs = 0;
    const w = new HostTaskWait(r.read, { clock: c.clock, onChange: (s) => seen.push(s) });
    w.start('restart', () => { runs++; }, [task('release-mac')]);
    await settle();
    for (let i = 0; i < 5; i++) {
      expect(runs).toBe(0);
      expect(w.state()).toMatchObject({ kind: 'restart', tasksUnknown: true });
      expect(c.pending()).toBe(1);
      await c.tick();
    }
    expect(runs).toBe(0);
    expect(seen.filter((s) => s.tasksUnknown)).toHaveLength(1); // told once, not on every read
  });

  it('hostTasks null, then an empty list: the action runs once', async () => {
    const c = fakeClock();
    const r = reader([{ ...overview(), hostTasks: null }, { ...overview(), hostTasks: null }, overview([]), overview([])]);
    let runs = 0;
    const w = new HostTaskWait(r.read, { clock: c.clock });
    w.start('quit', () => { runs++; }, null);
    expect(w.state().tasksUnknown).toBe(true);
    await settle();
    await c.tick();
    expect(runs).toBe(0);
    await c.tick();
    expect(runs).toBe(1);
    expect(w.state()).toMatchObject({ kind: null, tasksUnknown: false });
    await c.tick();
    expect(runs).toBe(1);
    expect(r.reads.count).toBe(3);
  });

  it('hostTasks null, then a task listed: names the task, no longer unknown', async () => {
    const c = fakeClock();
    const w = new HostTaskWait(reader([{ ...overview(), hostTasks: null }, overview([task('release-mac')])]).read, { clock: c.clock });
    w.start('restart', () => {});
    await settle();
    expect(w.state()).toMatchObject({ tasks: [], tasksUnknown: true });
    await c.tick();
    expect(w.state()).toMatchObject({ kind: 'restart', tasks: ['release-mac'], tasksUnknown: false });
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
    expect(w.state()).toEqual({ kind: null, quit: false, tasks: [], tasksUnknown: false, error: 'cannot install this update: the bundle changed' });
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

  it('host tasks that could not be read (null) still ask, say so, and offer wait / now / keep', () => {
    const q = quitQuestion(0, 0, null)!;
    expect(q).not.toBeNull();
    expect(q.message).toBe('The tasks running on this computer could not be read, so one may be running.');
    expect(q.buttons).toEqual(['Wait, then quit', 'Quit now', 'Keep running']);
    expect(q.detail).toBe('Quitting now stops any task running on this computer; the runs are recorded as interrupted. '
      + 'Wait, then quit: Yawble quits by itself once the tasks can be read and none is running.');
    expect(q.defaultId).toBe(0);
    expect(q.cancelId).toBe(2);
    expect([0, 1, 2].map((r) => quitAnswer(q, r))).toEqual(['wait', 'now', 'keep']);
  });

  it('host tasks that could not be read, with agents working: both said', () => {
    const q = quitQuestion(2, 0, null)!;
    expect(q.message).toBe('2 agents running. The tasks running on this computer could not be read, so one may be running.');
    expect(q.detail).toContain('Quitting now stops them and any task running on this computer');
    expect(q.detail).toContain('none is running (agents still working then are stopped).');
  });
});

describe('a quit reads the work fresh', () => {
  const last = { running: 0, scripts: 0, tasks: [] };

  it('Cmd+Q and the app menu Quit go through the question (which reads fresh), unless already quitting or not ready', () => {
    expect(beforeQuit(false, true)).toBe('ask');
    expect(beforeQuit(true, true)).toBe('quit');
    expect(beforeQuit(false, false)).toBe('quit');
  });

  it('the fresh overview counts over the last poll: a task started since the last poll is asked about', async () => {
    const now = await freshWork(async () => ({ ...overview([task('release-mac')]), slots: { running: 1, limit: 4, queued: 0, scripts: 1 } }), last);
    expect(now.running).toBe(1);
    expect(now.scripts).toBe(1);
    expect(now.tasks?.map((t) => t.task)).toEqual(['release-mac']);
    expect(quitQuestion(now.running, now.scripts, now.tasks)?.buttons).toEqual(['Wait, then quit', 'Quit now', 'Keep running']);
  });

  it('a fresh overview whose host tasks could not be read gives null, and the question says so', async () => {
    const now = await freshWork(async () => ({ ...overview(), hostTasks: null }), last);
    expect(now.tasks).toBeNull();
    expect(quitQuestion(now.running, now.scripts, now.tasks)?.message).toContain('could not be read');
  });

  it('no answer within the limit, a failed read or no overview: the last poll', async () => {
    const c = fakeClock();
    const polled = { running: 2, scripts: 0, tasks: [task('release-linux')] };
    const slow = freshWork(() => new Promise(() => {}), polled, 2000, c.clock);
    await settle();
    expect(c.pending()).toBe(1);
    await c.tick();
    expect(await slow).toBe(polled);
    expect(await freshWork(async () => { throw new Error('the core is not running'); }, polled)).toBe(polled);
    expect(await freshWork(async () => 'garbage', polled)).toBe(polled);
    expect(await freshWork(async () => ({ teams: [] }), polled)).toBe(polled);
  });

  it('a fresh answer clears its timer', async () => {
    const c = fakeClock();
    await freshWork(async () => overview([]), last, 2000, c.clock);
    expect(c.pending()).toBe(0);
  });
});

describe('host tasks in app.overview', () => {
  it('an older core (no field), or one that sends something else: none', () => {
    expect(hostTasksOf(overview())).toEqual([]);
    expect(hostTasksOf(null)).toEqual([]);
    expect(hostTasksOf({ hostTasks: 'release-mac' })).toEqual([]);
    expect(hostTasksOf({ hostTasks: [null, 7, { team: 'Deploy' }, { task: '   ' }] })).toEqual([]);
    expect(hostTasksOf({ hostTasks: undefined })).toEqual([]);
  });

  it('hostTasks null: the core could not read them (unknown), not none', () => {
    expect(hostTasksOf({ ...overview(), hostTasks: null })).toBeNull();
    expect(hostTasksLogText(null)).toBe('the host tasks could not be read');
    expect(hostTasksLogText([])).toBe('none listed now');
    expect(whenWaitEnds(['release-mac'], false)).toBe('release-mac ends');
    expect(whenWaitEnds([], true)).toBe('the tasks running on this computer can be read and have ended');
  });

  it('keeps the entries with a task name, oldest first as sent; wrong types read as unknown', () => {
    const got = hostTasksOf({ hostTasks: [{ task: ' release-mac ', team: 5, teamId: 'x', runId: 9, startedAt: '2026-12-05T10:00:00Z', script: '' }, task('release-linux')] });
    expect(got?.map((t) => t.task)).toEqual(['release-mac', 'release-linux']);
    expect(got?.[0]).toMatchObject({ team: null, teamId: null, script: null, runId: 9 });
  });

  it('reads plainly', () => {
    expect(hostTasksRunning([])).toBe('');
    expect(hostTasksRunning([task('release-mac')])).toBe('release-mac (Deploy) is running on this computer');
    expect(hostTasksRunning([task('a'), task('b'), task('c', { team: null, script: 's' })])).toBe('a (Deploy), b (Deploy) and c (started by the script s) are running on this computer');
    expect(whenTheyEnd(['release-mac'])).toBe('release-mac ends');
    expect(whenTheyEnd([])).toBe('the host task ends');
  });
});
