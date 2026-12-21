// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HostRunChips from '../../src/renderer/src/components/HostRunChips.vue';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import HostRunsIndicator from '../../src/renderer/src/components/HostRunsIndicator.vue';
import { askersOf, closeHostRun, hostRunChip, hostRunsNow, hostWaitLine, hostWaitOf, openHostRun, openRunId } from '../../src/renderer/src/hostRuns';
import { TASKS_RUN, type HostRunView } from '../../src/shared/coreTypes';
import { hostRunIdOf, hostTasksOf, runLabel, type HostTask } from '../../src/shared/hostTasks';
import type { YawbleApi } from '../../src/shared/ipc';

// Host run ids on the wire are strings ("YAWENG-T201"); an old core sent numbers. Every reader takes either, shows it as
// "#YAWENG-T201" and opens the run by it; a request joined to another run reads as covered by that run, never as queued,
// and the covering run lists everyone who asked. Fakes only: the overview is shaped as the core sends it.

const overview = {
  hostTasks: [
    { runId: 'YAWENG-T201', task: 'test-ref', teamId: 1, team: 'Yawble Engineering Team', startedAt: '2026-12-17T10:00:00Z', state: 'running',
      member: 'Manager', requestedBy: 'Yawble Engineering Team/Manager', values: { commit: '1a2b3c4d5e6f7a8b9c0d' }, deliverable: 7 },
    { runId: 'YAWENG-T202', task: 'build', teamId: 1, team: 'Yawble Engineering Team', startedAt: '2026-12-17T10:01:00Z', state: 'queued',
      member: 'DeveloperJames', waitsFor: 'YAWENG-T201' },
    { runId: 'YAWENG-T203', task: 'test-ref', teamId: 1, team: 'Yawble Engineering Team', startedAt: '2026-12-17T10:02:00Z', state: 'queued',
      member: 'TesterBetty', coveredBy: { runId: 'YAWENG-T201', relation: 'same', commit: null, coveringCommit: null } },
    { runId: 'YAWENG-T204', task: 'test-ref', teamId: 1, team: 'Yawble Engineering Team', startedAt: '2026-12-17T10:03:00Z', state: 'queued',
      member: 'Manager', coveredBy: { runId: 'YAWENG-T201', relation: 'ancestor', commit: 'aaaaaaa1', coveringCommit: 'bbbbbbb2' } },
  ],
};
const tasks = (): HostTask[] => hostTasksOf(overview)!;

describe('a host run id from the wire', () => {
  it('reads a string id, an old number and nothing else', () => {
    expect(hostRunIdOf('YAWENG-T201')).toBe('YAWENG-T201');
    expect(hostRunIdOf(' T9 ')).toBe('T9');
    expect(hostRunIdOf(59)).toBe(59);
    for (const bad of [0, -1, 1.5, '', '  ', null, undefined, {}, []]) expect(hostRunIdOf(bad)).toBeNull();
    expect(runLabel('YAWENG-T201')).toBe('#YAWENG-T201');
  });

  it('keeps the string in runId, waitsFor and coveredBy, and a joined request is queued by nobody', () => {
    const [run, queued, joined] = tasks();
    expect(run.runId).toBe('YAWENG-T201');
    expect(queued).toMatchObject({ runId: 'YAWENG-T202', state: 'queued', waitsFor: 'YAWENG-T201' });
    expect(joined).toMatchObject({ runId: 'YAWENG-T203', waitsFor: null, coveredBy: { runId: 'YAWENG-T201', relation: 'same' } });
    expect(hostRunChip(run, Date.parse('2026-12-17T10:06:00Z'))).toBe('Run #YAWENG-T201 · test-ref · 6m');
    expect(hostRunChip(queued, 0)).toBe('Run #YAWENG-T202 · build · queued behind #YAWENG-T201');
    expect(hostRunChip(joined, 0)).toBe('Run #YAWENG-T203 · test-ref · covered by #YAWENG-T201');
  });

  it('a member waiting on a run names it as #id', () => {
    const w = { runId: 'YAWENG-T201', task: 'test-ref', startedAt: '2026-12-17T10:00:00Z', state: 'running' as const };
    expect(hostWaitOf({ state: 'idle', waitingOnHostRun: w } as never)).toEqual(w);
    expect(hostWaitLine(w, Date.parse('2026-12-17T10:06:00Z'))).toBe('waiting on host run #YAWENG-T201 (test-ref, 6m)');
  });

  it('the covering run lists everyone who asked, once each, from the covered entries of the same list', () => {
    const all = tasks();
    expect(askersOf(all[0], all)).toEqual(['Manager', 'TesterBetty']);
    expect(askersOf(all[1], all)).toEqual(['DeveloperJames']);
  });

  it('openHostRun takes the string (and an old number) and ignores an unusable id', () => {
    closeHostRun();
    openHostRun('YAWENG-T201');
    expect(openRunId.value).toBe('YAWENG-T201');
    openHostRun(0);
    openHostRun(null);
    expect(openRunId.value).toBe('YAWENG-T201');
    openHostRun(59);
    expect(openRunId.value).toBe(59);
    closeHostRun();
  });
});

let w: VueWrapper | null = null;
const q = (sel: string) => document.body.querySelector<HTMLElement>(sel);
beforeEach(() => { hostRunsNow.value = []; closeHostRun(); });
afterEach(() => { w?.unmount(); w = null; document.body.innerHTML = ''; hostRunsNow.value = []; closeHostRun(); vi.useRealTimers(); });

describe('the screens with string run ids', () => {
  it('the kanban chip reads "Run #YAWENG-T201" and a click opens that run by its id', async () => {
    w = mount(HostRunChips, { props: { runs: tasks().slice(0, 1) }, attachTo: document.body });
    const chip = q('[data-test="host-run-YAWENG-T201"]')!;
    expect(chip.textContent).toContain('Run #YAWENG-T201');
    expect(chip.textContent).not.toContain('Run 0');
    chip.click();
    expect(openRunId.value).toBe('YAWENG-T201');
  });

  it('the host-runs list counts runs, shows the joined pair as covered, lists the requesters and opens by id', async () => {
    hostRunsNow.value = tasks();
    w = mount(HostRunsIndicator, { attachTo: document.body });
    await flushPromises();
    // one running and one queued run; the two joined requests are not runs
    expect(q('[data-test="host-runs-button"]')!.getAttribute('title')).toBe('Host runs: 1 going, 1 queued');
    expect(q('[data-test="host-runs-count"]')!.textContent).toBe('1');
    q('[data-test="host-runs-button"]')!.click();
    await flushPromises();
    const rows = [...document.body.querySelectorAll<HTMLElement>('[data-test="host-runs-row"]')];
    expect(rows.map((r) => r.dataset.run)).toEqual(['YAWENG-T201', 'YAWENG-T202', 'YAWENG-T203', 'YAWENG-T204']);
    expect(rows.map((r) => r.dataset.state)).toEqual(['running', 'queued', 'covered', 'covered']);
    const text = (i: number, t: string) => rows[i].querySelector(`[data-test="${t}"]`)!.textContent!.replace(/\s+/g, ' ').trim();
    expect(text(0, 'host-runs-task')).toBe('Run #YAWENG-T201 · test-ref · commit 1a2b3c4');
    expect(text(0, 'host-runs-who')).toBe('asked by Manager, TesterBetty');
    expect(text(1, 'host-runs-when')).toBe('queued · waits for #YAWENG-T201');
    expect(text(2, 'host-runs-when')).toBe('covered by #YAWENG-T201');
    expect(text(2, 'host-runs-when')).not.toMatch(/queued/);
    const covers = [...document.body.querySelectorAll<HTMLElement>('[data-test="host-runs-cover"]')];
    expect(covers.map((c) => c.dataset.run)).toEqual(['YAWENG-T201', 'YAWENG-T201']);
    rows[1].click();
    expect(openRunId.value).toBe('YAWENG-T202');
    closeHostRun();
    q('[data-test="host-runs-button"]')!.click();
    await flushPromises();
    document.body.querySelector<HTMLElement>('[data-test="host-runs-cover"]')!.click();
    expect(openRunId.value).toBe('YAWENG-T201');
  });

  it('the live view asks the core for the run by the string and titles it #id', async () => {
    const view: HostRunView = {
      runId: 'YAWENG-T201', task: 'test-ref', teamId: 'tm1', team: 'Yawble Engineering Team', state: 'running', text: 'running',
      startedAt: '2026-12-17T10:00:00Z', endedAt: null, elapsedMs: 1000, exitCode: null, killedBy: null, timedOut: false,
      values: null, requestedBy: null, deliverable: null, waitsFor: null, logPath: 'x.log', lines: [], failures: [],
    };
    const calls: { method: string; params: unknown }[] = [];
    const api = {
      call: async (method: string, params?: unknown) => { calls.push({ method, params }); if (method !== TASKS_RUN) throw new Error('no report'); return view as never; },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] });
    w = mount(HostRunDialog, { props: { api, runId: 'YAWENG-T201' }, attachTo: document.body });
    await flushPromises();
    expect(calls[0]).toEqual({ method: TASKS_RUN, params: { runId: 'YAWENG-T201' } });
    expect(calls[1]).toEqual({ method: 'hostTasks.runReport', params: { runId: 'YAWENG-T201' } });
    expect(document.body.textContent).toContain('Run #YAWENG-T201 · test-ref');
  });
});
