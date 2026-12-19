// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { YawbleApi } from '../../src/shared/ipc';
import {
  byMemory, createRunUsagePoll, formatMemory, heavyRuns, readRunProcesses, RunUsagePollMs, usageLine, type RunUsage,
} from '../../src/renderer/src/monitor/runUsage';
import HoverTip from '../../src/renderer/src/monitor/HoverTip.vue';

// Each running member's processes and memory on the Monitor (runs.processes, mocked: no core). The wall is a fake scene.
vi.mock('../../src/renderer/src/monitor/scene', async (orig) => {
  const real = await orig<typeof import('../../src/renderer/src/monitor/scene')>();
  class FakeScene {
    model: unknown; onHover?: unknown; onPick?: unknown; onOpenDeliverable?: unknown; effects: unknown[] = [];
    setPinned() {} setLayout() {} setTeams() {} setPicked() {} destroy() {} fit() {} clearFiles() {}
  }
  return { ...real, MonitorScene: FakeScene };
});
const { default: MonitorView } = await import('../../src/renderer/src/monitor/MonitorView.vue');

// The core's run ids are numbers: one per member name here, the same each time it is asked for.
const ids = new Map<string, number>();
const idOf = (member: string) => ids.get(member) ?? (ids.set(member, 7000 + ids.size), ids.get(member)!);
const run = (member: string, memoryMb: number, processes = 3, team = 'payments'): RunUsage =>
  ({ teamId: 'tm-1', team, member, runId: idOf(member), processes, memoryMb });
const answer = (runs: RunUsage[]) => ({ at: '2026-12-06T18:00:00Z', runs });

describe('formatting', () => {
  it('memory reads MB under 1 GB, GB with one decimal from there, whole GB from 10 GB', () => {
    expect(formatMemory(0)).toBe('0 MB');
    expect(formatMemory(640.4)).toBe('640 MB');
    expect(formatMemory(1023)).toBe('1023 MB');
    expect(formatMemory(1024)).toBe('1.0 GB');
    expect(formatMemory(1229)).toBe('1.2 GB');
    expect(formatMemory(2048)).toBe('2.0 GB');
    expect(formatMemory(12.4 * 1024)).toBe('12 GB');
    expect(formatMemory(-5)).toBe('0 MB');
    expect(formatMemory(Number.NaN)).toBe('0 MB');
  });

  it('a line says the processes (one: "process") and the memory', () => {
    expect(usageLine({ processes: 7, memoryMb: 1229 })).toBe('7 processes · 1.2 GB');
    expect(usageLine({ processes: 1, memoryMb: 80 })).toBe('1 process · 80 MB');
    expect(usageLine({ processes: 0, memoryMb: 0 })).toBe('0 processes · 0 MB');
  });
});

describe('reading the answer', () => {
  it('keeps each well-formed run and drops the rest; a non-answer is null', () => {
    const got = readRunProcesses({ at: 'x', runs: [
      run('DeveloperMarlo', 900, 4), { team: 'payments', member: 'X', processes: -1, memoryMb: 5 }, { team: 'payments', member: 'Y', processes: 2 },
      null, 'text', { team: 'payments', member: 'Z', processes: 2.6, memoryMb: 10 },
    ] });
    expect(got?.map((r) => [r.member, r.processes, r.memoryMb])).toEqual([['DeveloperMarlo', 4, 900], ['Z', 3, 10]]);
    expect(got?.[1]!.runId).toBe('payments/Z'); // no runId: one from the team and member
    expect(readRunProcesses(null)).toBeNull();
    expect(readRunProcesses({ runs: 'no' })).toBeNull();
    expect(readRunProcesses([])).toBeNull();
    expect(readRunProcesses({ at: 'x', runs: [] })).toEqual([]);
  });

  it('keeps the run id as the core sends it (a number); null, missing or not a number: the team/member key', () => {
    const got = readRunProcesses({ at: 'x', runs: [
      { teamId: 'tm-4', team: 'payments', member: 'A', runId: 812, processes: 2, memoryMb: 10 },
      { teamId: '', team: 'concierge', member: 'Concierge', runId: null, processes: 1, memoryMb: 5 },
      { team: 'payments', member: 'B', processes: 1, memoryMb: 5 },
      { teamId: 'tm-4', team: 'payments', member: 'C', runId: '813', processes: 1, memoryMb: 5 },
      { teamId: 'tm-4', team: 'payments', member: 'D', runId: Number.NaN, processes: 1, memoryMb: 5 },
    ] });
    expect(got?.map((r) => r.runId)).toEqual([812, 'concierge/Concierge', 'payments/B', 'payments/C', 'payments/D']);
    expect(got?.map((r) => r.teamId)).toEqual(['tm-4', '', '', 'tm-4', 'tm-4']); // empty: not a team's run, or none sent
  });

  it('reads with runs.processes by its name and no parameters', async () => {
    const calls: unknown[][] = [];
    const api = { call: async (...args: unknown[]) => { calls.push(args); return answer([]); } } as unknown as YawbleApi;
    const p = createRunUsagePoll(api, () => {}, () => true);
    p.start();
    await flushPromises();
    p.stop();
    expect(calls).toEqual([['runs.processes']]);
  });
});

describe('the heavy mark', () => {
  it('marks a run at or over 2 GB, and the top run when several run', () => {
    expect([...heavyRuns([run('a', 2047)])]).toEqual([]); // alone and under 2 GB
    expect([...heavyRuns([run('a', 2048)])]).toEqual([idOf('a')]);
    expect([...heavyRuns([run('a', 300), run('b', 900), run('c', 100)])]).toEqual([idOf('b')]);
    expect(new Set(heavyRuns([run('a', 3000), run('b', 2500), run('c', 100)]))).toEqual(new Set([idOf('a'), idOf('b')]));
    expect([...heavyRuns([run('a', 500), run('b', 500)])]).toEqual([]); // a tie has no top
    expect([...heavyRuns([run('a', 0), run('b', 0)])]).toEqual([]);
    expect([...heavyRuns([])]).toEqual([]);
  });

  it('lists the most memory first', () => {
    expect(byMemory([run('a', 1), run('b', 9), run('c', 5)]).map((r) => r.member)).toEqual(['b', 'c', 'a']);
  });
});

describe('the poll', () => {
  beforeEach(() => { vi.useFakeTimers(); });
  afterEach(() => { vi.useRealTimers(); Object.defineProperty(document, 'hidden', { configurable: true, get: () => false }); });

  function fake(answers: (() => unknown)[]) {
    const calls: string[] = [];
    let i = 0;
    const api = { call: async (m: string) => { calls.push(m); const a = answers[Math.min(i++, answers.length - 1)]!; return a(); } } as unknown as YawbleApi;
    return { api, calls };
  }

  it('reads every 5 s while someone runs, and nothing while nobody does', async () => {
    const { api, calls } = fake([() => answer([run('a', 100)])]);
    let active = true;
    const shown: RunUsage[][] = [];
    const p = createRunUsagePoll(api, (r) => shown.push(r), () => active);
    p.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(calls).toHaveLength(1);
    expect(shown.at(-1)!.map((r) => r.member)).toEqual(['a']);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 2);
    expect(calls).toHaveLength(3);
    active = false;
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 3);
    expect(calls).toHaveLength(3);
    expect(shown.at(-1)).toEqual([]); // nobody runs: nothing shown
    p.stop();
  });

  it('a failed read keeps the last values for one cycle, then hides them', async () => {
    const { api } = fake([() => answer([run('a', 100)]), () => { throw new Error('core down'); }, () => { throw new Error('core down'); }]);
    let last: RunUsage[] | null = null;
    const p = createRunUsagePoll(api, (r) => { last = r; }, () => true);
    p.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(last!.map((r) => r.member)).toEqual(['a']);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(last!.map((r) => r.member)).toEqual(['a']); // one failure: kept
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(last).toEqual([]); // two in a row: hidden
    p.stop();
  });

  it('an answer that is not one counts as a failed read', async () => {
    const { api } = fake([() => answer([run('a', 100)]), () => 'nonsense']);
    let last: RunUsage[] | null = null;
    const p = createRunUsagePoll(api, (r) => { last = r; }, () => true);
    p.start();
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(last!).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(last).toEqual([]);
    p.stop();
  });

  it('stops while the page is hidden, reads again when it shows, and stops for good on stop()', async () => {
    const { api, calls } = fake([() => answer([run('a', 100)])]);
    const p = createRunUsagePoll(api, () => {}, () => true);
    p.start();
    await vi.advanceTimersByTimeAsync(0);
    expect(calls).toHaveLength(1);
    Object.defineProperty(document, 'hidden', { configurable: true, get: () => true });
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 4);
    expect(calls).toHaveLength(1);
    Object.defineProperty(document, 'hidden', { configurable: true, get: () => false });
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(0);
    expect(calls).toHaveLength(2);
    p.stop();
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 4);
    expect(calls).toHaveLength(2);
  });
});

describe('on the Monitor', () => {
  const card = (id: number, name: string, state: string) => ({
    member: { id, teamId: 'tm1', team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
    state, queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: state === 'running' ? `r-${name}` : null,
    runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
  });
  let states: Record<string, string>;
  let processes: () => unknown;
  let calls: string[];
  function api(): YawbleApi {
    return {
      call: async (method: string) => {
        calls.push(method);
        switch (method) {
          case 'app.overview': return { slots: { running: 1, limit: 8, queued: 0 }, teams: [{ id: 'tm1', name: 'payments', repoPath: null, members: 3, running: 1, queued: 0 }] } as any;
          case 'monitor.snapshot': return [{ id: 'tm1', name: 'payments', members: Object.entries(states).map(([n, s], i) => card(i + 1, n, s)) }] as any;
          case 'monitor.messages': return { end: 0, messages: [] } as any;
          case 'monitor.steps': return { end: 0, pending: false, steps: [] } as any;
          case 'runs.processes': return processes() as any;
          default: return [] as any;
        }
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
  }
  const mounted: VueWrapper[] = [];
  async function view() {
    const w = mount(MonitorView, { props: { api: api(), pollMs: 600_000 }, attachTo: document.body });
    mounted.push(w);
    for (let i = 0; i < 8; i++) { await flushPromises(); await vi.advanceTimersByTimeAsync(0); }
    return w;
  }
  const rows = (w: VueWrapper) => w.findAll('[data-test=monitor-run-usage-row]');
  const reads = () => calls.filter((c) => c === 'runs.processes').length;

  beforeEach(() => {
    localStorage.clear(); document.body.innerHTML = '';
    HTMLCanvasElement.prototype.getContext = (() => ({})) as any;
    vi.useFakeTimers();
    calls = [];
    states = { DeveloperMarlo: 'running', TesterWren: 'running', DeveloperSamantha: 'idle' };
    processes = () => answer([run('DeveloperMarlo', 2600, 7), run('TesterWren', 900, 3)]);
  });
  afterEach(() => { for (const w of mounted.splice(0)) w.unmount(); vi.useRealTimers(); });

  it('shows each running member\'s processes and memory, most memory first, the heavy one marked', async () => {
    const w = await view();
    const r = rows(w);
    expect(r.map((x) => x.text())).toEqual([
      'Developer Marlo · payments 7 processes · 2.5 GB heavy',
      'Tester Wren · payments 3 processes · 900 MB',
    ]);
    expect(r[0]!.attributes('data-heavy')).toBe('true');
    expect(r[0]!.classes()).toContain('heavy-run');
    expect(r[1]!.attributes('data-heavy')).toBeUndefined();
  });

  it('a member missing from the answer shows nothing; a failed read keeps the values one cycle, then hides them', async () => {
    processes = () => answer([run('TesterWren', 900, 3)]);
    const w = await view();
    expect(rows(w).map((x) => x.text())).toEqual(['Tester Wren · payments 3 processes · 900 MB']);
    processes = () => { throw new Error('core down'); };
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(rows(w)).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs);
    expect(w.find('[data-test=monitor-run-usage]').exists()).toBe(false);
  });

  it('polls every 5 s while open, and stops when the Monitor closes', async () => {
    const w = await view();
    const first = reads();
    expect(first).toBe(1);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 3);
    expect(reads()).toBe(first + 3);
    w.unmount();
    mounted.splice(0);
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 4);
    expect(reads()).toBe(first + 3);
  });

  it('with nobody running it reads nothing and lists nothing', async () => {
    states = { DeveloperMarlo: 'idle', TesterWren: 'idle' };
    const w = await view();
    await vi.advanceTimersByTimeAsync(RunUsagePollMs * 3);
    expect(reads()).toBe(0);
    expect(w.find('[data-test=monitor-run-usage]').exists()).toBe(false);
  });

  it('lists at most six runs and counts the rest', async () => {
    processes = () => answer(['a', 'b', 'c', 'd', 'e', 'f', 'g', 'h'].map((m, i) => run(m, 100 + i)));
    const w = await view();
    expect(rows(w)).toHaveLength(6);
    expect(w.get('[data-test=monitor-run-usage-more]').text()).toBe('+2 more');
  });
});

describe('the member hover panel', () => {
  const hover = { key: 'm:payments/DeveloperMarlo', kind: 'member' as const, team: 'payments', name: 'DeveloperMarlo', state: 'running' as const, x: 10, y: 10 };
  it('says the run\'s processes and memory, and marks a heavy run', () => {
    const w = mount(HoverTip, { props: { hover, item: null, usage: { line: '7 processes · 2.5 GB', heavy: true } } });
    const u = w.get('[data-test=monitor-tip-usage]');
    expect(u.text()).toBe('7 processes · 2.5 GB · heavy');
    expect(u.classes()).toContain('heavy-run');
    const plain = mount(HoverTip, { props: { hover, item: null, usage: { line: '3 processes · 900 MB', heavy: false } } });
    expect(plain.get('[data-test=monitor-tip-usage]').classes()).not.toContain('heavy-run');
    expect(mount(HoverTip, { props: { hover, item: null } }).find('[data-test=monitor-tip-usage]').exists()).toBe(false);
  });

  it('a deliverable panel names an identifier "ENG-D12" and an old integer id "#12"', () => {
    const tip = (id: string | number) => mount(HoverTip, { props: { hover: { key: 'w:payments/x', kind: 'deliverable' as const, team: 'payments', deliverable: { id, title: 'Add a README', state: 'open', busy: [], ending: null, owner: null, messages: 1, startedAt: '', lastAt: '', undeclared: false }, x: 10, y: 10 } as never, item: null } });
    expect(tip('ENG-D12').get('strong').text()).toBe('ENG-D12 Add a README');
    expect(tip(12).get('strong').text()).toBe('#12 Add a README');
  });
});
