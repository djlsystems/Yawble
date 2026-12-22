// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import BackgroundOpsIndicator from '../../src/renderer/src/components/BackgroundOpsIndicator.vue';
import { bytesText, elapsedText, endText, progressText, stepText } from '../../src/renderer/src/backgroundOps';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { BackgroundOp } from '../../src/shared/methods';

// The background-activity indicator against a fake core that answers the contract's routes and publishes its event.
const op = (o: Partial<BackgroundOp> = {}): BackgroundOp => ({
  opId: 'op1', op: 'export', teamId: 'tm7', teamName: 'Alpha', state: 'running', step: 'database', stepDetail: null, bytesWritten: 0, totalBytes: null,
  totalIsEstimate: false, percent: null, startedAt: new Date(Date.now() - 5000).toISOString(), endedAt: null, path: 'C:\\out\\alpha.yawble-team',
  sizeBytes: null, error: null, teamPaused: false, ...o,
});

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });

function mountIt(initial: BackgroundOp[], extra: Partial<YawbleApi> = {}) {
  const state = { ops: initial };
  const calls: { method: string; params: any }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.backgroundOps') return { ops: state.ops };
      if (method === 'teams.backgroundOp.cancel') return { cancelled: true };
      if (method === 'teams.backgroundOp.dismiss') { state.ops = state.ops.filter((o) => o.opId !== params.opId); return { ok: true }; }
      if (method === 'teams.resume') return { ok: true };
      throw new Error(`unexpected ${method}`);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
    ...extra,
  } as unknown as YawbleApi;
  const w = mount(BackgroundOpsIndicator, { props: { api }, attachTo: document.body });
  wrappers.push(w);
  const emit = async (ops: BackgroundOp[]) => { state.ops = ops; for (const l of [...listeners]) l({ event: 'teams.backgroundOps', data: null }); await flushPromises(); };
  return { w, calls, state, emit };
}
const openIt = async (w: VueWrapper) => { await w.find('[data-test=bg-ops-button]').trigger('click'); };

describe('the mark', () => {
  it('is hidden with no ops, shows a spinner while one runs, and follows the event', async () => {
    const { w, calls, emit } = mountIt([]);
    await flushPromises();
    expect(w.find('[data-test=bg-ops]').exists()).toBe(false);
    expect(calls.filter((c) => c.method === 'teams.backgroundOps')).toHaveLength(1);
    await emit([op()]);
    expect(w.find('[data-test=bg-ops-spinner]').exists()).toBe(true);
    await emit([op({ state: 'done', endedAt: new Date().toISOString() })]);
    expect(w.find('[data-test=bg-ops-spinner]').exists()).toBe(false);
    expect(w.find('[data-test=bg-ops-finished]').exists()).toBe(true);
    await emit([]);
    expect(w.find('[data-test=bg-ops]').exists()).toBe(false);
    expect(calls.filter((c) => c.method === 'teams.backgroundOps')).toHaveLength(4);
  });

  it('reads the ops it finds on start', async () => {
    const { w } = mountIt([op()]);
    await flushPromises();
    expect(w.find('[data-test=bg-ops-spinner]').exists()).toBe(true);
  });
});

describe('a running op', () => {
  it('lists the team, the step, bytes, percent with "about" for an estimate, and the elapsed time', async () => {
    const { w } = mountIt([op({ step: 'documents', bytesWritten: 3 * 1024 * 1024, percent: 41.6, totalIsEstimate: true })]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-team]').text()).toBe('Alpha');
    expect(w.find('[data-test=bg-op-step]').text()).toBe('Documents');
    expect(w.find('[data-test=bg-op-progress]').text()).toContain('3 MB written, about 42%');
    expect(w.find('[data-test=bg-op-elapsed]').text()).toMatch(/^\d+s$/);
    expect((w.find('[data-test=bg-op-bar]').element as HTMLProgressElement).value).toBeCloseTo(41.6);
  });

  it('says no "about" for an exact total and no percent or bar without one', async () => {
    const { w } = mountIt([op({ percent: 50, totalIsEstimate: false })]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-progress]').text()).toContain('0 B written, 50%');
    expect(w.find('[data-test=bg-op-progress]').text()).not.toContain('about');
    expect(progressText(op({ percent: null }))).toBe('0 B written');
  });

  it('has the step texts of the contract', () => {
    expect(stepText(op({ step: 'pausing', stepDetail: 'waiting for 2 runs' }))).toBe('Pausing the team: waiting for 2 runs');
    expect(stepText(op({ step: 'database' }))).toBe('Database');
    expect(stepText(op({ step: 'homes' }))).toBe('Member homes');
    expect(stepText(op({ step: 'transcripts' }))).toBe('Transcripts');
    expect(stepText(op({ step: 'repository', stepDetail: 'web' }))).toBe('Repository web bundle');
    expect(stepText(op({ step: 'zipping' }))).toBe('Zipping');
    expect(stepText(op({ step: 'checking' }))).toBe('Checking');
    expect(stepText(op({ step: 'secrets' }))).toBe('Sealing secrets');
  });

  it('adds git\'s percent to the repository step only when it is known', async () => {
    const repo = (stepPercent?: number | null) => stepText(op({ step: 'repository', stepDetail: 'web', stepPercent }));
    expect([repo(0), repo(42.6), repo(130), repo(null), repo(undefined)]).toEqual([
      'Repository web bundle: 0%', 'Repository web bundle: 43%', 'Repository web bundle: 100%', 'Repository web bundle', 'Repository web bundle']);
    expect(stepText(op({ step: 'documents', stepPercent: 50 }))).toBe('Documents');
    const { w } = mountIt([op({ step: 'repository', stepDetail: 'web', stepPercent: 43 })]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-step]').text()).toBe('Repository web bundle: 43%');
  });

  it('an answer to an older read never replaces a newer one', async () => {
    const answers: ((ops: BackgroundOp[]) => void)[] = [];
    const { w, emit } = mountIt([], { call: (() => new Promise((r) => { answers.push((ops) => r({ ops })); })) as unknown as YawbleApi['call'] });
    await emit([]);
    expect(answers).toHaveLength(2);
    answers[1]([op()]);
    await flushPromises();
    answers[0]([]);
    await flushPromises();
    expect(w.find('[data-test=bg-ops-spinner]').exists()).toBe(true);
  });

  it('reads again when a remote view\'s connection is back', async () => {
    const listeners: ((e: CoreEvent) => void)[] = [];
    const { calls } = mountIt([op()], { onEvent: (l) => { listeners.push(l); return () => {}; } });
    await flushPromises();
    listeners.forEach((l) => l({ event: 'remote.connected', data: null }));
    expect(calls.filter((c) => c.method === 'teams.backgroundOps')).toHaveLength(2);
  });

  it('moves the elapsed time on a 1 s tick', () => {
    expect(elapsedText('2026-01-01T00:00:00Z', null, Date.parse('2026-01-01T00:03:05Z'))).toBe('3m 05s');
    expect(elapsedText('2026-01-01T00:00:00Z', '2026-01-01T00:00:45Z', Date.now())).toBe('45s');
    expect(elapsedText('2026-01-01T00:00:00Z', null, Date.parse('2026-01-01T01:02:00Z'))).toBe('1h 02m');
    expect(bytesText(1536)).toBe('1.5 KB');
    expect(bytesText(5 * 1024 ** 3)).toBe('5 GB');
  });

  it('an import\'s cancel note says no team is added and never mentions the .partial file or a paused team', async () => {
    const { w } = mountIt([op({ op: 'import', step: 'checking' })]);
    await flushPromises();
    await openIt(w);
    const note = w.find('[data-test=bg-op-cancel-note]').text();
    expect(note).toBe('Cancel stops the import; no team is added.');
    expect(note).not.toContain('.partial');
    expect(note).not.toContain('paused');
  });

  it('Cancel calls the cancel route, and its text says the .partial is deleted and the team stays paused', async () => {
    const { w, calls } = mountIt([op()]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-cancel-note]').text()).toBe('Cancel deletes the unfinished .partial file; the team stays paused.');
    await w.find('[data-test=bg-op-cancel]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.backgroundOp.cancel')?.params).toEqual({ opId: 'op1' });
  });

  it('shows Cancelling… and disables Cancel while the op cancels', async () => {
    const { w } = mountIt([op({ state: 'cancelling' })]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-step]').text()).toBe('Cancelling…');
    expect(w.find('[data-test=bg-op-cancel]').attributes('disabled')).toBeDefined();
  });
});

describe('a finished op', () => {
  const ended = { endedAt: new Date().toISOString() };
  it('done export: path, size, stays paused, Open folder and Resume team, Dismiss', async () => {
    const shown: string[] = [];
    const { w, calls } = mountIt([op({ ...ended, state: 'done', step: 'done', sizeBytes: 2 * 1024 * 1024, teamPaused: true })], { showInFolder: async (p: string) => { shown.push(p); } });
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-done]').text()).toBe('Exported to C:\\out\\alpha.yawble-team (2 MB). The team stays paused.');
    await w.find('[data-test=bg-op-open]').trigger('click');
    expect(shown).toEqual(['C:\\out\\alpha.yawble-team']);
    await w.find('[data-test=bg-op-resume]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.resume')?.params).toEqual({ teamId: 'tm7' });
    await w.find('[data-test=bg-op-dismiss]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.backgroundOp.dismiss')?.params).toEqual({ opId: 'op1' });
    expect(w.find('[data-test=bg-ops]').exists()).toBe(false);
  });

  it('failed: the error text, Resume team when paused; cancelled says so', async () => {
    const text = 'git bundle for repository web stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.';
    const { w } = mountIt([op({ ...ended, state: 'failed', error: text, teamPaused: true }), op({ ...ended, opId: 'op2', state: 'cancelled', teamPaused: true })]);
    await flushPromises();
    await openIt(w);
    expect(w.find('[data-test=bg-op-failed]').text()).toBe(text);
    expect(w.find('[data-test=bg-op-cancelled]').text()).toBe('Export cancelled. The team stays paused.');
    expect(w.findAll('[data-test=bg-op-dismiss]')).toHaveLength(2);
    expect(w.find('[data-test=bg-op-open]').exists()).toBe(false);
  });

  it('a failed op without a reason still says it failed', () => {
    expect(endText(op({ state: 'failed', error: null }))).toBe('Export failed.');
  });
});

describe('a remote view', () => {
  it('only looks: no Cancel, Resume, Open folder or Dismiss', async () => {
    const { w } = mountIt([op(), op({ opId: 'op2', state: 'done', teamPaused: true, endedAt: new Date().toISOString() })], { remote: true, showInFolder: async () => {} });
    await flushPromises();
    await openIt(w);
    expect(w.findAll('[data-test=bg-op]')).toHaveLength(2);
    for (const id of ['bg-op-cancel', 'bg-op-cancel-note', 'bg-op-resume', 'bg-op-open', 'bg-op-dismiss']) expect(w.find(`[data-test=${id}]`).exists()).toBe(false);
  });
});
