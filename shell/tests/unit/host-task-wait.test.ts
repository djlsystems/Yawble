import { describe, expect, it } from 'vitest';
import { beforeQuit, freshWork, HostTaskWait, quitAnswer, quitQuestion, stopHostRuns, stopLogLine, type WaitClock, type WaitState } from '../../src/main/hostTaskWait';
import { elapsedWords, hostRunLine, hostRunsCount, hostTasksLogText, hostTasksOf, hostTasksRunning, whenTheyEnd, whenWaitEnds, type HostTask } from '../../src/shared/hostTasks';

// Fakes only: a fake overview reader, a fake core client and a fake clock; nothing restarts, quits, stops or runs.
const task = (name: string, extra: Partial<HostTask> = {}): HostTask => ({
  task: name, team: 'Deploy', teamId: 3, runId: 41, startedAt: '2026-12-05T10:00:00Z', script: null,
  state: 'running', values: null, requestedBy: null, waitsFor: null, ...extra,
});
/** 10:06 on the day the tasks above started at 10:00. */
const NOW = Date.parse('2026-12-05T10:06:30Z');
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

  it('one running host run (no agent running): its own line, and Wait until they finish / Stop them and quit / Cancel', () => {
    const q = quitQuestion(0, 0, [task('test-ref', { runId: 59, team: 'Yawble Ops' })], { now: NOW })!;
    expect(q.message).toBe('1 host run is running on this computer.');
    expect(q.detail).toBe('Run #59, Yawble Ops, test-ref, running 6m: quitting stops it\n\n'
      + 'Wait until they finish: Yawble quits by itself when the last one ends.\n'
      + 'Stop them and quit: Yawble stops it (recorded as stopped), then quits.\n'
      + 'Cancel: Yawble and the runs keep going.');
    expect(q.buttons).toEqual(['Wait until they finish', 'Stop them and quit', 'Cancel']);
    expect(q.defaultId).toBe(0);
    expect(q.cancelId).toBe(2);
    expect([0, 1, 2, 7].map((r) => quitAnswer(q, r))).toEqual(['wait', 'stop', 'keep', 'keep']);
    expect(q.runs.map((t) => t.runId)).toEqual([59]);
  });

  it('a running and a queued run, with agents and values: each on its own line, all named', () => {
    const runs = [
      task('test-ref', { runId: 58, team: 'Yawble Ops', startedAt: '2026-12-05T08:55:00Z', values: { commit: '1a2b3c4d5e6f7a8b9c0d' } }),
      task('test-ref', { runId: 59, team: 'Yawble Ops', state: 'queued', waitsFor: 58 }),
    ];
    const q = quitQuestion(3, 1, runs, { now: NOW })!;
    expect(q.message).toBe('2 agents, 1 script running. 1 host run is running and 1 is queued on this computer.');
    expect(q.detail).toBe('Run #58, Yawble Ops, test-ref (commit 1a2b3c4d5e6f7a8…), running 1h 11m: quitting stops it\n'
      + 'Run #59, Yawble Ops, test-ref, queued behind #58: quitting cancels it\n\n'
      + 'Wait until they finish: Yawble quits by itself when the last one ends (agents still working then are stopped).\n'
      + 'Stop them and quit: Yawble stops them (recorded as stopped), then quits.\n'
      + 'Cancel: Yawble and the runs keep going.');
    expect(q.runs.map((t) => t.runId)).toEqual([58, 59]);
  });

  it('host runs that could not be read (null) still ask, say so, and offer Wait / Quit now / Cancel', () => {
    const q = quitQuestion(0, 0, null)!;
    expect(q.message).toBe('The tasks running on this computer could not be read, so one may be running.');
    expect(q.detail).toBe('Quitting now stops any task running on this computer; the runs are recorded as interrupted.\n'
      + 'Wait until they finish: Yawble quits by itself once the host runs can be read and none is running or queued.\n'
      + 'Cancel: Yawble keeps running.');
    expect(q.buttons).toEqual(['Wait until they finish', 'Quit now', 'Cancel']);
    expect(q.defaultId).toBe(0);
    expect(q.cancelId).toBe(2);
    expect([0, 1, 2].map((r) => quitAnswer(q, r))).toEqual(['wait', 'now', 'keep']);
    expect(q.runs).toEqual([]);
  });

  it('host runs that could not be read, with agents working: both said', () => {
    const q = quitQuestion(2, 0, null)!;
    expect(q.message).toBe('2 agents running. The tasks running on this computer could not be read, so one may be running.');
    expect(q.detail).toContain('Quitting now stops them and any task running on this computer');
    expect(q.detail).toContain('none is running or queued (agents still working then are stopped).');
  });

  it('restart to update: the same question in restart words; agents alone do not ask (the banner asked)', () => {
    const q = quitQuestion(2, 0, [task('test-ref', { runId: 59, team: 'Yawble Ops' })], { kind: 'restart', now: NOW })!;
    expect(q.message).toBe('1 host run is running on this computer.');
    expect(q.detail).toBe('Run #59, Yawble Ops, test-ref, running 6m: restarting stops it\n\n'
      + 'Wait until they finish: Yawble restarts to update by itself when the last one ends.\n'
      + 'Stop them and restart: Yawble stops it (recorded as stopped), then restarts to update.\n'
      + 'Cancel: Yawble and the runs keep going.');
    expect(q.buttons).toEqual(['Wait until they finish', 'Stop them and restart', 'Cancel']);
    expect(q.defaultId).toBe(0); // waits by default
    expect(quitQuestion(2, 1, [], { kind: 'restart' })).toBeNull();
    const unread = quitQuestion(0, 0, null, { kind: 'restart' })!;
    expect(unread.buttons).toEqual(['Wait until they finish', 'Restart now', 'Cancel']);
    expect(unread.detail).toContain('Restarting now stops any task');
    expect(unread.detail).toContain('Cancel: Yawble does not restart.');
  });
});

describe('Stop them and quit', () => {
  const runs = [
    task('test-ref', { runId: 58 }),
    task('test-ref', { runId: 59, state: 'queued', waitsFor: 58 }),
    task('build', { runId: 60, state: 'queued', waitsFor: 59 }),
  ];

  it('calls tasks.stop for each listed run, queued ones first (newest first), and reports each answer', async () => {
    const calls: unknown[] = [];
    const got = await stopHostRuns(async (method, params) => {
      calls.push([method, params]);
      return { stopped: true, text: `run ${String(params.runId)} stopped` };
    }, runs);
    expect(calls).toEqual([['tasks.stop', { runId: 60 }], ['tasks.stop', { runId: 59 }], ['tasks.stop', { runId: 58 }]]);
    expect(got).toEqual([
      { runId: 60, task: 'build', stopped: true, text: 'run 60 stopped' },
      { runId: 59, task: 'test-ref', stopped: true, text: 'run 59 stopped' },
      { runId: 58, task: 'test-ref', stopped: true, text: 'run 58 stopped' },
    ]);
    expect(stopLogLine(got[2])).toBe('run #58 (test-ref) stopped: run 58 stopped');
  });

  it('a refused, failed, unreadable or late stop is reported and the others still go; the log says it quits anyway', async () => {
    const c = fakeClock();
    const four = [task('a', { runId: 1 }), task('b', { runId: 2 }), task('c', { runId: 3 }), task('d', { runId: 4 }), task('e', { runId: 0 })];
    const answers: Record<number, () => Promise<unknown>> = {
      1: async () => ({ stopped: false, text: 'it had already ended' }),
      2: async () => { throw new Error('the core is not running'); },
      3: async () => 'garbage',
      4: () => new Promise(() => {}),
    };
    const done = stopHostRuns((_m, p) => answers[p.runId as number](), four, 5000, c.clock);
    for (let i = 0; i < 5; i++) await settle();
    expect(c.pending()).toBe(1); // run 4 waits for its answer
    await c.tick();
    const got = await done;
    expect(got.map((r) => [r.runId, r.stopped, r.text])).toEqual([
      [1, false, 'it had already ended'],
      [2, false, 'the core is not running'],
      [3, false, 'the answer could not be read'],
      [4, false, 'no answer within 5 seconds'],
      [0, false, 'its run number is not known'],
    ]);
    expect(c.pending()).toBe(0);
    expect(stopLogLine(got[0])).toBe('run #1 (a) did not stop: it had already ended; quitting anyway, as the person chose Stop them and quit');
    expect(stopLogLine(got[1], 'restart')).toBe('run #2 (b) did not stop: the core is not running; restarting anyway, as the person chose Stop them and restart');
  });

  it('waits longer than the core does for a stop (10 s) before calling it late', async () => {
    const c = fakeClock();
    let ms = 0;
    const clock: WaitClock = { set: (fn, t) => { ms = t; return c.clock.set(fn, t); }, clear: c.clock.clear };
    const done = stopHostRuns(() => new Promise(() => {}), [task('a', { runId: 1 })], undefined, clock);
    await settle();
    expect(ms).toBe(12_000);
    await c.tick();
    expect((await done)[0].text).toBe('no answer within 12 seconds');
  });

  it('no runs: no call', async () => {
    let calls = 0;
    expect(await stopHostRuns(async () => { calls++; return {}; }, [])).toEqual([]);
    expect(calls).toBe(0);
  });
});

describe('what each answer does (the quit flow with fakes)', () => {
  /** The quit flow as index.ts runs it, with a fake core, a fake app and the answer given. */
  async function quitFlow(answer: number, overviews: unknown[]) {
    const c = fakeClock();
    const f = { c, log: [] as string[], stops: [] as number[], quits: 0, wait: new HostTaskWait(reader(overviews).read, { clock: c.clock }) };
    const tasks = hostTasksOf(overviews[0]);
    const q = quitQuestion(0, 0, tasks, { now: NOW })!;
    const quit = () => { f.quits++; };
    const a = quitAnswer(q, answer);
    if (a === 'stop') {
      for (const s of await stopHostRuns(async (_m, p) => { f.stops.push(p.runId as number); return { stopped: true, text: 'stopped' }; }, q.runs, 5000, c.clock)) f.log.push(stopLogLine(s));
    }
    if (a === 'keep') return f;
    if (a === 'wait') { f.wait.start('quit', quit, tasks); await settle(); return f; }
    quit();
    return f;
  }

  it('Wait until they finish quits when the last one ends (queued too), not before', async () => {
    const both = { ...overview(), hostTasks: [task('test-ref', { runId: 58 }), task('test-ref', { runId: 59, state: 'queued', waitsFor: 58 })] };
    const last = { ...overview(), hostTasks: [task('test-ref', { runId: 59 })] };
    const f = await quitFlow(0, [both, both, last, overview([])]);
    expect(f.quits).toBe(0);
    await f.c.tick();
    await f.c.tick();
    expect(f.quits).toBe(0); // run 59 still going
    await f.c.tick();
    expect(f.quits).toBe(1);
    expect(f.stops).toEqual([]);
  });

  it('Stop them and quit stops each listed run, then quits', async () => {
    const f = await quitFlow(1, [{ ...overview(), hostTasks: [task('test-ref', { runId: 58 }), task('test-ref', { runId: 59, state: 'queued' })] }]);
    expect(f.stops).toEqual([59, 58]);
    expect(f.log).toEqual(['run #59 (test-ref) stopped: stopped', 'run #58 (test-ref) stopped: stopped']);
    expect(f.quits).toBe(1);
  });

  it('Cancel leaves the app and the runs going: no stop, no quit, no wait', async () => {
    const f = await quitFlow(2, [overview([task('test-ref', { runId: 58 })])]);
    expect(f.stops).toEqual([]);
    expect(f.quits).toBe(0);
    expect(f.wait.state().kind).toBeNull();
    expect(f.c.pending()).toBe(0);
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
    expect(quitQuestion(now.running, now.scripts, now.tasks)?.buttons).toEqual(['Wait until they finish', 'Stop them and quit', 'Cancel']);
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
    const got = hostTasksOf({ hostTasks: [{ task: ' release-mac ', team: 5, teamId: true, runId: 9, startedAt: '2026-12-05T10:00:00Z', script: '' }, task('release-linux')] });
    expect(got?.map((t) => t.task)).toEqual(['release-mac', 'release-linux']);
    expect(got?.[0]).toMatchObject({ team: null, teamId: null, script: null, runId: 9 });
  });

  it('reads state, values, requestedBy and waitsFor; an older core: running, no values', () => {
    const [old, queued, odd] = hostTasksOf({ hostTasks: [
      { task: 'release-mac', runId: 9, startedAt: '2026-12-05T10:00:00Z' },
      { task: 'test-ref', runId: 59, state: 'queued', values: { commit: '1a2b3c4', n: 3, bad: {} }, requestedBy: ' Manager ', waitsFor: 58 },
      { task: 'x', runId: 60, state: 'stopping', values: [1], waitsFor: 58, requestedBy: 7 },
    ] })!;
    expect(old).toMatchObject({ state: 'running', values: null, requestedBy: null, waitsFor: null });
    expect(queued).toMatchObject({ state: 'queued', values: { commit: '1a2b3c4', n: '3' }, requestedBy: 'Manager', waitsFor: 58 });
    expect(odd).toMatchObject({ state: 'running', values: null, requestedBy: null, waitsFor: null }); // waitsFor only for a queued run
    const w = (v: unknown) => hostTasksOf({ hostTasks: [{ task: 't', state: 'queued', waitsFor: v }] })![0].waitsFor;
    expect([w({ runId: 58 }), w('58'), w(0), w(-1), w(1.5), w('x'), w(null)]).toEqual([58, '58', null, null, null, 'x', null]);
    expect(hostTasksOf({ hostTasks: [{ task: 't', values: {} }] })![0].values).toBeNull();
  });

  it('elapsed words and the run line edge cases', () => {
    const at = '2026-12-05T10:00:00Z';
    const t0 = Date.parse(at);
    expect(elapsedWords(at, t0 + 30_000)).toBe('under a minute');
    expect(elapsedWords(at, t0 - 30_000)).toBe('under a minute'); // a clock a little behind
    expect(elapsedWords(at, t0 - 120_000)).toBe('');
    expect(elapsedWords(at, t0 + 59 * 60_000)).toBe('59m');
    expect(elapsedWords(at, t0 + 120 * 60_000)).toBe('2h');
    expect(elapsedWords('', t0)).toBe('');
    expect(elapsedWords('not a date', t0)).toBe('');
    expect(hostRunLine(task('t', { runId: null, team: null, startedAt: '' }), NOW)).toBe('A run, t, running: quitting stops it');
    expect(hostRunLine(task('t', { state: 'queued' }), NOW, 'restart')).toBe('Run #41, Deploy, t, queued: restarting cancels it');
    expect(hostRunsCount([task('a', { state: 'queued' }), task('b', { state: 'queued' })])).toBe('2 host runs are queued');
    expect(hostRunsCount([task('a'), task('b')])).toBe('2 host runs are running');
    expect(hostTasksRunning([task('a', { state: 'queued' })])).toBe('a (Deploy) is queued on this computer');
    expect(hostTasksRunning([task('a'), task('b', { state: 'queued' })])).toBe('a (Deploy) and b (Deploy, queued) are running or queued on this computer');
  });

  it('reads plainly', () => {
    expect(hostTasksRunning([])).toBe('');
    expect(hostTasksRunning([task('release-mac')])).toBe('release-mac (Deploy) is running on this computer');
    expect(hostTasksRunning([task('a'), task('b'), task('c', { team: null, script: 's' })])).toBe('a (Deploy), b (Deploy) and c (started by the script s) are running on this computer');
    expect(whenTheyEnd(['release-mac'])).toBe('release-mac ends');
    expect(whenTheyEnd([])).toBe('the host task ends');
  });
});

// A request folded into another run (the core's coveredBy {runId, relation, commit, coveringCommit}): read from the
// overview, said as following run N (never as queued behind it), and waited for with that run.
describe('a host run covered by another run', () => {
  const Older = '1111111aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
  const Newer = '2222222bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
  const ancestor = { runId: 59, relation: 'ancestor' as const, commit: Older, coveringCommit: Newer };

  it('hostTasksOf reads coveredBy, both relations; a covered entry is never running nor queued behind a run', () => {
    const got = hostTasksOf({ hostTasks: [
      { task: 't', runId: 60, state: 'queued', waitsFor: 59, coveredBy: ancestor },
      { task: 't', runId: 61, state: 'running', coveredBy: { runId: 59, relation: 'same', commit: null, coveringCommit: null } },
    ] })!;
    expect(got[0].coveredBy).toEqual(ancestor);
    expect(got[0].waitsFor).toBeNull();
    expect(got[1].coveredBy).toEqual({ runId: 59, relation: 'same', commit: null, coveringCommit: null });
    expect(got[1].state).toBe('queued');
  });

  it('coveredBy null, absent or not one: the entry reads exactly as before', () => {
    const plain = { task: 't', runId: 60, state: 'queued', waitsFor: 59 };
    const before = hostTasksOf({ hostTasks: [plain] })!;
    expect(before[0]).not.toHaveProperty('coveredBy');
    for (const coveredBy of [null, 'run 59', { runId: 0, relation: 'same' }, { runId: 59, relation: 'other' }, { runId: [], relation: 'same' }]) {
      expect(hostTasksOf({ hostTasks: [{ ...plain, coveredBy }] })).toEqual(before);
    }
  });

  it('says which run covers it in the quit question, counted apart from the queue', () => {
    const fold = task('t', { runId: 60, state: 'queued', coveredBy: ancestor });
    expect(hostRunLine(fold, NOW)).toBe('Run #60, Deploy, t, covered by #59, so it ends with that run: quitting cancels it');
    expect(hostRunsCount([task('a', { runId: 59 }), fold])).toBe('1 host run is running and 1 is covered by another run');
    expect(hostRunsCount([task('a', { runId: 59 }), task('b', { state: 'queued' }), fold])).toBe('1 host run is running, 1 is queued and 1 is covered by another run');
    expect(hostRunsCount([fold])).toBe('1 host run is covered by another run');
    expect(hostTasksRunning([task('a'), fold])).toBe('a (Deploy) and t (Deploy, covered by #59) are running or queued on this computer');
    const q = quitQuestion(0, 0, [task('a', { runId: 59 }), fold], { now: NOW })!;
    expect(q.message).toBe('1 host run is running and 1 is covered by another run on this computer.');
  });

  it('the wait follows the covering run: it goes on while the covered request is listed, and ends once both are gone', async () => {
    const fold = task('t', { runId: 60, state: 'queued', coveredBy: ancestor });
    const { read } = reader([overview([task('a', { runId: 59 }), fold]), overview([fold]), overview([])]);
    const c = fakeClock();
    let quits = 0;
    const wait = new HostTaskWait(read, { clock: c.clock });
    wait.start('quit', () => { quits++; }, [task('a', { runId: 59 }), fold]);
    await settle();
    expect(quits).toBe(0);
    await c.tick();
    expect(quits).toBe(0);
    expect(wait.state().tasks).toEqual(['t']);
    await c.tick();
    expect(quits).toBe(1);
  });

  it('Stop them and quit cancels a covered request before the running runs', async () => {
    const asked: number[] = [];
    const call = async (_m: string, p: Record<string, unknown>) => { asked.push(p.runId as number); return { stopped: true, text: 'ok' }; };
    await stopHostRuns(call, [task('a', { runId: 59 }), task('t', { runId: 60, state: 'queued', coveredBy: ancestor })]);
    expect(asked).toEqual([60, 59]);
  });
});
