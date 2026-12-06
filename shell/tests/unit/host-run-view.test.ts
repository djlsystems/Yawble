// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import { TASKS_RUN, TASKS_STOP, type HostRunView, type TaskStopAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A host run's live view: reads tasks.run every ~2 s while the run goes, stops reading when it ends or the view
// closes; Stop asks first and calls tasks.stop; a read-only remote view has no Stop; the log and the failures are
// the program's text, shown as plain text. Fakes only: a scripted core and fake timers; nothing runs or stops.

const view = (over: Partial<HostRunView> = {}): HostRunView => ({
  runId: 59, task: 'test-ref', teamId: 3, team: 'Yawble Ops', state: 'running', text: 'running',
  startedAt: '2026-12-05T10:00:00Z', endedAt: null, elapsedMs: 6 * 60_000, exitCode: null, killedBy: null, timedOut: false,
  values: { commit: '1a2b3c4d5e6f7a8b9c0d' }, requestedBy: 'Yawble Ops/Manager', deliverable: 12, waitsFor: null,
  logPath: 'C:\\docs\\task-runs\\test-ref-59.log', lines: ['building…', 'running tests'], failures: [], ...over,
});

function fakeCore(answers: HostRunView[], stop: TaskStopAnswer = { stopped: true, text: 'stopped: run 59 (test-ref) was stopped; its whole process tree was killed.' }) {
  const calls: { method: string; params: any }[] = [];
  let i = 0;
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method === TASKS_RUN) return answers[Math.min(i++, answers.length - 1)] as any;
      if (method === TASKS_STOP) return stop as any;
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  const reads = () => calls.filter((c) => c.method === TASKS_RUN).length;
  return { api, calls, reads };
}

let w: VueWrapper | null = null;
function open(api: YawbleApi, runId = 59) {
  w = mount(HostRunDialog, { props: { api, runId }, attachTo: document.body });
  return w;
}
const q = (sel: string) => document.body.querySelector(sel);

beforeEach(() => { vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] }); });
afterEach(() => {
  w?.unmount(); w = null;
  stopConfirmStubs();
  remoteAccess.value = 'full';
  vi.useRealTimers();
  document.body.innerHTML = '';
});

describe('the live view of a host run', () => {
  it('shows the state, the elapsed time, who asked, its values and the end of its log', async () => {
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    expect(c.calls[0]).toEqual({ method: 'tasks.run', params: { runId: 59 } });
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('running');
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('running for 6m 00s');
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('Yawble Ops · asked by Yawble Ops/Manager in deliverable 12 · commit 1a2b3c4');
    expect(q('[data-test="host-run-log"]')!.textContent).toBe('building…\nrunning tests');
    expect(q('[data-test="host-run-log-path"]')!.textContent).toBe('C:\\docs\\task-runs\\test-ref-59.log');
  });

  it('the elapsed time ticks between reads while the run goes', async () => {
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    vi.advanceTimersByTime(1_000);
    await flushPromises();
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('running for 6m 01s');
  });

  it('reads again every 2 s while it runs, lists failures as they appear, and stops reading once it ended', async () => {
    const c = fakeCore([
      view(),
      view({ failures: ['Failed Yawble.Core.Tests.A.B'], lines: ['Failed Yawble.Core.Tests.A.B'] }),
      view({ state: 'done', text: 'exit 1', exitCode: 1, endedAt: '2026-12-05T10:08:00Z', elapsedMs: 8 * 60_000, failures: ['Failed Yawble.Core.Tests.A.B', ' FAIL tests/unit/x.test.ts > y'] }),
    ]);
    open(c.api);
    await flushPromises();
    expect(c.reads()).toBe(1);
    expect(q('[data-test="host-run-failures"]')).toBeNull();
    vi.advanceTimersByTime(1_999);
    await flushPromises();
    expect(c.reads()).toBe(1);
    vi.advanceTimersByTime(1);
    await flushPromises();
    expect(c.reads()).toBe(2);
    expect([...document.body.querySelectorAll('[data-test="host-run-failure"]')].map((e) => e.textContent)).toEqual(['Failed Yawble.Core.Tests.A.B']);
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(c.reads()).toBe(3);
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('exit 1');
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('took 8m 00s');
    expect(document.body.querySelectorAll('[data-test="host-run-failure"]').length).toBe(2);
    expect(q('[data-test="host-run-stop"]')).toBeNull(); // nothing left to stop
    vi.advanceTimersByTime(60_000);
    await flushPromises();
    expect(c.reads()).toBe(3); // ended: no more reads
  });

  it('stops reading when the view closes', async () => {
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(c.reads()).toBe(2);
    w!.unmount(); w = null;
    vi.advanceTimersByTime(30_000);
    await flushPromises();
    expect(c.reads()).toBe(2);
  });

  it('a queued run says what it waits for, has no log yet, and is still read until it starts', async () => {
    const c = fakeCore([view({ runId: 60, task: 'build', state: 'queued', text: 'queued: Allowed: waits for run 59 (test-ref) to finish', waitsFor: 59, lines: [], elapsedMs: 30_000 })]);
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('waiting 30s');
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('waits for run 59');
    expect(q('[data-test="host-run-log-empty"]')!.textContent).toBe('It has not started yet.');
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(c.reads()).toBe(2);
  });

  it('the log and the failures are plain text, never markup', async () => {
    const evil = '<img src=x onerror="window.__pwned=1"><b>bold</b>';
    const c = fakeCore([view({ state: 'done', text: 'exit 1', exitCode: 1, lines: [evil, '**not markdown**'], failures: [evil] })]);
    open(c.api);
    await flushPromises();
    const log = q('[data-test="host-run-log"]')!;
    expect(log.textContent).toBe(`${evil}\n**not markdown**`);
    expect(log.querySelector('img, b, strong')).toBeNull();
    expect(q('[data-test="host-run-failure"]')!.textContent).toBe(evil);
    expect(q('[data-test="host-run-failures"]')!.querySelector('img, b')).toBeNull();
  });

  it('a read error is shown and the next read still comes while the run may go', async () => {
    const c = fakeCore([view()]);
    let fail = true;
    const call = c.api.call;
    c.api.call = (async (m: string, p?: any) => { if (fail && m === TASKS_RUN) { fail = false; throw new Error('the core did not answer'); } return call(m as any, p); }) as any;
    open(c.api);
    await flushPromises();
    expect(q('[data-test="host-run-error"]')!.textContent).toBe('the core did not answer');
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(q('[data-test="host-run-error"]')).toBeNull();
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('running');
  });
});

describe('Stop in the live view', () => {
  it('asks first, then calls tasks.stop with the run and shows its answer', async () => {
    const asked = stubConfirm(() => true);
    const c = fakeCore([view(), view({ state: 'stopped', text: 'stopped by the person', killedBy: 'person', endedAt: '2026-12-05T10:06:10Z' })]);
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(asked).toHaveBeenCalledWith('Stop run 59 (test-ref)? Its run is recorded as stopped.');
    expect(c.calls.filter((x) => x.method === 'tasks.stop')).toEqual([{ method: 'tasks.stop', params: { runId: 59 } }]);
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('stopped: run 59 (test-ref) was stopped; its whole process tree was killed.');
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('stopped by the person');
    expect(q('[data-test="host-run-stop"]')).toBeNull();
    const after = c.reads();
    vi.advanceTimersByTime(10_000);
    await flushPromises();
    expect(c.reads()).toBe(after); // stopped: no more reads
  });

  it('Cancel in the question stops nothing', async () => {
    const asked = stubConfirm(() => false);
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(asked).toHaveBeenCalledTimes(1);
    expect(c.calls.some((x) => x.method === 'tasks.stop')).toBe(false);
    expect(q('[data-test="host-run-notice"]')).toBeNull();
    expect(q('[data-test="host-run-stop"]')).not.toBeNull();
  });

  it('a queued run: Cancel asks about taking it out of the queue, and says the core\'s answer', async () => {
    const asked = stubConfirm(() => true);
    const c = fakeCore([view({ runId: 60, task: 'build', state: 'queued', text: 'queued', waitsFor: 59, lines: [] })],
      { stopped: true, text: 'cancelled: run 60 (build) was taken out of the queue and will not run.' });
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-stop"]')!.textContent).toContain('Cancel');
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(asked).toHaveBeenCalledWith('Cancel run 60 (build)? It is taken out of the queue and will not run.');
    expect(c.calls.find((x) => x.method === 'tasks.stop')!.params).toEqual({ runId: 60 });
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('cancelled: run 60 (build) was taken out of the queue and will not run.');
  });

  it('a run that already ended: the answer says nothing was stopped', async () => {
    stubConfirm(() => true);
    const c = fakeCore([view()], { stopped: false, text: 'run 59 (test-ref) is not running or queued (it is exit 0); nothing was stopped.' });
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('run 59 (test-ref) is not running or queued (it is exit 0); nothing was stopped.');
  });

  it('a refused Stop shows the core\'s error in the view', async () => {
    stubConfirm(() => true);
    const c = fakeCore([view()]);
    const call = c.api.call;
    c.api.call = (async (m: string, p?: any) => { if (m === TASKS_STOP) throw new Error('forbidden: a read-only viewer cannot change this'); return call(m as any, p); }) as any;
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(q('[data-test="host-run-stop-error"]')!.textContent).toBe('forbidden: a read-only viewer cannot change this');
  });

  it('while a Stop is on its way, Escape and the close button do not close the view', async () => {
    stubConfirm(() => true);
    const c = fakeCore([view()]);
    let release: (v: TaskStopAnswer) => void = () => {};
    const call = c.api.call;
    c.api.call = (async (m: string, p?: any) => (m === TASKS_STOP ? new Promise((r) => { release = r as any; }) : call(m as any, p))) as any;
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    (q('[data-test="modal-close"]') as HTMLButtonElement).click();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(w!.emitted('close')).toBeUndefined();
    release({ stopped: true, text: 'stopped: run 59 (test-ref) was stopped; its whole process tree was killed.' });
    await flushPromises();
    (q('[data-test="modal-close"]') as HTMLButtonElement).click();
    expect(w!.emitted('close')).toHaveLength(1);
  });

  it('a read-only remote view (Visitor) has no Stop, and still sees the run live', async () => {
    remoteAccess.value = 'read';
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('running');
    expect(q('[data-test="host-run-stop"]')).toBeNull();
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(c.reads()).toBe(2);
  });
});
