// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import { closeHostRun, openRunId } from '../../src/renderer/src/hostRuns';
import { TASKS_RUN, TASKS_STOP, type HostRunView, type TaskStopAnswer } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A host run's live view: reads tasks.run every ~2 s while the run goes, stops reading when it ends or the view
// closes; Stop asks first and calls tasks.stop; a read-only remote view has no Stop; the log and the failures are
// the program's text, shown as plain text. Fakes only: a scripted core and fake timers; nothing runs or stops.

const view = (over: Partial<HostRunView> = {}): HostRunView => ({
  runId: 59, task: 'test-ref', teamId: 'tm3', team: 'Yawble Ops', state: 'running', text: 'running',
  startedAt: '2026-12-05T10:00:00Z', endedAt: null, elapsedMs: 6 * 60_000, exitCode: null, killedBy: null, timedOut: false,
  values: { commit: '1a2b3c4d5e6f7a8b9c0d' }, requestedBy: 'Yawble Ops/Manager', deliverable: 'ENG-D12', waitsFor: null,
  logPath: 'C:\\docs\\task-runs\\test-ref-59.log', lines: ['building…', 'running tests'], failures: [], ...over,
});

function fakeCore(answers: HostRunView[], stop: TaskStopAnswer = { stopped: true, text: 'stopped: run #59 (test-ref) was stopped; its whole process tree was killed.' }) {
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
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('Yawble Ops · asked by Manager in deliverable ENG-D12 · commit 1a2b3c4');
    expect(q('[data-test="host-run-log"]')!.textContent).toBe('building…\nrunning tests');
    expect(q('[data-test="host-run-log-path"]')!.textContent).toBe('C:\\docs\\task-runs\\test-ref-59.log');
  });

  it('asked by: the member only after the team, so the team is not named twice; the whole key when no team is named', async () => {
    const c = fakeCore([view()]);
    open(c.api);
    await flushPromises();
    const about = q('[data-test="host-run-about"]')!.textContent!;
    expect(about).toContain('asked by Manager');
    expect(about.split('Yawble Ops').length - 1).toBe(1);
    w!.unmount(); w = null; document.body.innerHTML = '';
    const d = fakeCore([view({ team: null })]);
    open(d.api);
    await flushPromises();
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('asked by Yawble Ops/Manager');
    w!.unmount(); w = null; document.body.innerHTML = '';
    const e = fakeCore([view({ requestedBy: null })]);
    open(e.api);
    await flushPromises();
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('asked by you');
  });

  it('a full commit sha shows its first 7, the full sha in its title, and a click copies the full sha', async () => {
    const sha = '0123456789abcdef0123456789abcdef01234567';
    const writeText = vi.fn(async () => {});
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    const c = fakeCore([view({ values: { commit: sha, jobs: '4' } })]);
    open(c.api);
    await flushPromises();
    const b = q('[data-test="host-run-sha"]') as HTMLButtonElement;
    expect(b.tagName).toBe('BUTTON');
    expect(b.textContent).toBe('0123456');
    expect(b.getAttribute('title')).toContain(sha);
    expect(q('[data-test="host-run-about"]')!.textContent).not.toContain(sha);
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('commit 0123456, jobs 4');
    expect(document.body.querySelectorAll('[data-test="host-run-sha"]').length).toBe(1); // "4" is not a sha
    b.click();
    await flushPromises();
    expect(writeText).toHaveBeenCalledWith(sha);
    expect(q('[data-test="host-run-sha-copied"]')!.textContent!.trim()).toBe('copied');
    vi.advanceTimersByTime(1_600);
    await flushPromises();
    expect(q('[data-test="host-run-sha-copied"]')).toBeNull();
    delete (navigator as any).clipboard;
  });

  it('a failed run: its header in the bad (red) tone, as the report\'s "failed"; a run that ended well stays ok', async () => {
    const c = fakeCore([view({ state: 'done', text: 'exit 1', exitCode: 1, endedAt: '2026-12-05T10:08:00Z' })]);
    open(c.api);
    await flushPromises();
    const s = q('[data-test="host-run-state"]')!;
    expect(s.classList.contains('bad')).toBe(true);
    expect(s.classList.contains('warn')).toBe(false);
    w!.unmount(); w = null; document.body.innerHTML = '';
    const d = fakeCore([view({ state: 'done', text: 'exit 0', exitCode: 0, endedAt: '2026-12-05T10:08:00Z' })]);
    open(d.api);
    await flushPromises();
    expect(q('[data-test="host-run-state"]')!.classList.contains('ok')).toBe(true);
  });

  it('the failures-so-far count has a thousands separator', async () => {
    const c = fakeCore([view({ failures: Array.from({ length: 1412 }, (_, i) => `Failed T${i}`) })]);
    open(c.api);
    await flushPromises();
    expect(q('[data-test="host-run-failures"] h3')!.textContent).toBe('Failures so far (1,412)');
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
    const c = fakeCore([view({ runId: 60, task: 'build', state: 'queued', text: 'queued: Allowed: waits for #59 (test-ref) to finish', waitsFor: 59, lines: [], elapsedMs: 30_000 })]);
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('waiting 30s');
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('waits for #59');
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
    expect(asked).toHaveBeenCalledWith('Stop run #59 (test-ref)? Its run is recorded as stopped.');
    expect(c.calls.filter((x) => x.method === 'tasks.stop')).toEqual([{ method: 'tasks.stop', params: { runId: 59 } }]);
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('stopped: run #59 (test-ref) was stopped; its whole process tree was killed.');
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
      { stopped: true, text: 'cancelled: run #60 (build) was taken out of the queue and will not run.' });
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-stop"]')!.textContent).toContain('Cancel');
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(asked).toHaveBeenCalledWith('Cancel run #60 (build)? It is taken out of the queue and will not run.');
    expect(c.calls.find((x) => x.method === 'tasks.stop')!.params).toEqual({ runId: 60 });
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('cancelled: run #60 (build) was taken out of the queue and will not run.');
  });

  it('a run that already ended: the answer says nothing was stopped', async () => {
    stubConfirm(() => true);
    const c = fakeCore([view()], { stopped: false, text: 'run #59 (test-ref) is not running or queued (it is exit 0); nothing was stopped.' });
    open(c.api);
    await flushPromises();
    (q('[data-test="host-run-stop"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('run #59 (test-ref) is not running or queued (it is exit 0); nothing was stopped.');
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
    release({ stopped: true, text: 'stopped: run #59 (test-ref) was stopped; its whole process tree was killed.' });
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

// A request folded into another run (the core's coveredBy): it says which run covers it and how (an ancestor commit, or
// the same task and values) instead of waiting; "run N" opens run N; Run anyway asks tasks.runNow for the same task and
// values with runAnyway: true. A run without coveredBy (null, or an older core) shows as before.
describe('a host run covered by another run', () => {
  const Older = '1111111aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa';
  const Newer = '2222222bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb';
  const covered = (relation: 'same' | 'ancestor', over: Partial<HostRunView> = {}) => view({
    runId: 60, state: 'queued', text: 'queued', lines: [], values: { commit: Older },
    coveredBy: { runId: 59, relation, commit: relation === 'ancestor' ? Older : null, coveringCommit: relation === 'ancestor' ? Newer : null }, ...over,
  });
  function coreWith(answer: HostRunView, runNow: (p: any) => unknown = () => ({ kind: 'started', text: 'Started run 63.', askId: null, runId: 63, precondition: null })) {
    const calls: { method: string; params: any }[] = [];
    const api: YawbleApi = {
      getInfo: async () => { throw new Error('no'); },
      getAvailableBackends: async () => [],
      call: async (method: string, params?: Record<string, unknown>) => {
        calls.push({ method, params });
        if (method === TASKS_RUN) return answer as any;
        if (method === 'tasks.runNow') return runNow(params) as any;
        throw new Error(`unexpected ${method}`);
      },
      onEvent: () => () => {},
      openTerminal: async () => {},
      pickFolder: async () => null,
    };
    return { api, calls };
  }
  afterEach(() => closeHostRun());

  it('an ancestor commit: "Covered by #59" and "<short> is an ancestor of <short>", not waiting', async () => {
    const c = coreWith(covered('ancestor'));
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-state"]')!.textContent!.replace(/\s+/g, ' ').trim()).toBe('Covered by #59');
    expect(q('[data-test="host-run-cover-relation"]')!.textContent).toBe('1111111 is an ancestor of 2222222');
    expect(q('[data-test="host-run-elapsed"]')).toBeNull();
    expect(q('[data-test="host-run-about"]')!.textContent).not.toContain('waits for run');
    expect(q('[data-test="host-run-cover-note"]')!.textContent).toBe('It gets the result of #59. Should that run fail, it runs on its own for its own commit.');
    expect(q('[data-test="host-run-log-empty"]')!.textContent).toBe('It runs nothing itself while #59 covers it.');
    expect(document.body.textContent).not.toMatch(/waiting|queued/);
  });

  it('the same task and values: "same task and values"', async () => {
    const c = coreWith(covered('same'));
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-cover-relation"]')!.textContent).toBe('same task and values');
    expect(q('[data-test="host-run-cover-note"]')!.textContent).toBe('It gets the result of #59.');
  });

  it('"run 59" opens run 59', async () => {
    const c = coreWith(covered('ancestor'));
    open(c.api, 60);
    await flushPromises();
    (q('[data-test="host-run-cover"]') as HTMLButtonElement).click();
    expect(openRunId.value).toBe(59);
  });

  it('Run anyway sends tasks.runNow with the team, the task, its values and runAnyway: true, and shows the answer', async () => {
    const c = coreWith(covered('ancestor'));
    open(c.api, 60);
    await flushPromises();
    (q('[data-test="host-run-anyway"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(c.calls.find((x) => x.method === 'tasks.runNow')!.params).toEqual({ teamId: 'tm3', name: 'test-ref', values: { commit: Older }, runAnyway: true });
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('Started run 63.');
    expect(q('[data-test="host-run-anyway-error"]')).toBeNull();
  });

  it('a refused Run anyway shows the core\'s sentence as an error', async () => {
    const c = coreWith(covered('same'), () => ({ kind: 'refused', text: 'Only the person or the Manager can run it anyway.', askId: null, runId: null, precondition: null }));
    open(c.api, 60);
    await flushPromises();
    (q('[data-test="host-run-anyway"]') as HTMLButtonElement).click();
    await flushPromises();
    expect(q('[data-test="host-run-anyway-error"]')!.textContent).toBe('Only the person or the Manager can run it anyway.');
    expect(q('[data-test="host-run-notice"]')).toBeNull();
  });

  it('while a Run anyway is on its way, the close button does not close the view', async () => {
    let release: (v: unknown) => void = () => {};
    const c = coreWith(covered('same'), () => new Promise((r) => { release = r; }));
    open(c.api, 60);
    await flushPromises();
    (q('[data-test="host-run-anyway"]') as HTMLButtonElement).click();
    await flushPromises();
    (q('[data-test="modal-close"]') as HTMLButtonElement).click();
    expect(w!.emitted('close')).toBeUndefined();
    release({ kind: 'queued', text: 'Queued as run 63 behind run 59.', askId: null, runId: 63, precondition: null });
    await flushPromises();
    expect(q('[data-test="host-run-notice"]')!.textContent).toBe('Queued as run 63 behind run 59.');
    (q('[data-test="modal-close"]') as HTMLButtonElement).click();
    expect(w!.emitted('close')).toHaveLength(1);
  });

  it('a read-only remote view has no Run anyway', async () => {
    remoteAccess.value = 'read';
    const c = coreWith(covered('ancestor'));
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-cover"]')).not.toBeNull();
    expect(q('[data-test="host-run-anyway"]')).toBeNull();
  });

  it('coveredBy null: a queued run shows as before, with no cover and no Run anyway', async () => {
    const c = coreWith(view({ runId: 60, state: 'queued', text: 'queued', waitsFor: 59, lines: [], coveredBy: null }));
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('queued');
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toContain('waiting');
    expect(q('[data-test="host-run-about"]')!.textContent).toContain('waits for #59');
    expect(q('[data-test="host-run-cover"]')).toBeNull();
    expect(q('[data-test="host-run-anyway"]')).toBeNull();
  });

  it('a covered run that has ended shows its end as any ended run, with no Run anyway', async () => {
    const c = coreWith(covered('ancestor', { state: 'done', text: 'exit 0', endedAt: '2026-12-05T10:06:00Z', exitCode: 0 }));
    open(c.api, 60);
    await flushPromises();
    expect(q('[data-test="host-run-state"]')!.textContent).toBe('exit 0');
    expect(q('[data-test="host-run-anyway"]')).toBeNull();
  });
});
