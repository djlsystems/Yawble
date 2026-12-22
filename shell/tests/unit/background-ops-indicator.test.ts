// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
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

describe('a finished import', () => {
  const done: Partial<BackgroundOp> = { op: 'import', teamName: 'Refunds Team (2)', state: 'done', step: 'done', endedAt: new Date().toISOString() };
  it('says the team is paused when it is, and only that it is imported when it is not', async () => {
    for (const [teamPaused, text] of [
      [true, 'Imported Refunds Team (2). It is paused: resume it when you are ready.'],
      [false, 'Imported Refunds Team (2).'],
    ] as const) {
      const { w } = mountIt([op({ ...done, teamPaused })]);
      await flushPromises();
      await openIt(w);
      expect(w.find('[data-test=bg-op-done]').text()).toBe(text);
      expect(w.find('[data-test=bg-op-resume]').exists()).toBe(teamPaused);
    }
  });

  async function openWith(o: Partial<BackgroundOp>, extra: Partial<YawbleApi> = {}) {
    const m = mountIt([op({ ...done, ...o })], extra);
    await flushPromises();
    await openIt(m.w);
    return m;
  }
  const lines = (w: VueWrapper) => w.findAll('[data-test=bg-op-need]').map((x) => x.text());
  const title = (w: VueWrapper) => w.get('[data-test=bg-op-needs-title]').text();

  it('nothing to know: no line, also from an older core that does not send it', async () => {
    for (const needs of [[], undefined]) expect((await openWith({ needs })).w.find('[data-test=bg-op-needs]').exists()).toBe(false);
  });

  it('one and many: folded under a line with the count, then a list in the order sent; in a remote view too', async () => {
    const one = (await openWith({ needs: ['Set AZURE_TOKEN.'] })).w;
    expect(title(one)).toBe('1 thing to know about this import');
    expect(lines(one)).toEqual(['Set AZURE_TOKEN.']);
    for (const remote of [false, true]) {
      const { w } = await openWith({ needs: ['b', 'a', 'a'] }, { remote });
      expect(title(w)).toBe('3 things to know about this import');
      expect(lines(w)).toEqual(['b', 'a', 'a']);
      // The browser's own fold: Tab reaches its line, Enter and Space open it.
      const fold = w.get('[data-test=bg-op-needs]').element;
      expect(fold.tagName).toBe('DETAILS');
      expect(fold.hasAttribute('open')).toBe(false);
      expect(fold.firstElementChild!.tagName).toBe('SUMMARY');
    }
  });

  it('stays unfolded when the list is read again', async () => {
    const { w, emit } = await openWith({ needs: ['a'] });
    w.get('[data-test=bg-op-needs]').element.setAttribute('open', '');
    await emit([op({ ...done, needs: ['a'] }), op({ opId: 'op2' })]);
    expect(w.get('[data-test=bg-op-needs]').element.hasAttribute('open')).toBe(true);
  });

  it('a cut list counts the ones its last line stands for; the same words in a short list are a line like any other', async () => {
    const cut = [...Array.from({ length: 99 }, (_, i) => `line ${i}`), 'and 23 more'];
    const { w } = await openWith({ needs: cut });
    expect(title(w)).toBe('122 things to know about this import');
    expect(lines(w)).toEqual(cut);
    expect(title((await openWith({ needs: ['a', 'and 23 more'] })).w)).toBe('2 things to know about this import');
  });

  it('markup from the file is text, each line in its own bdi', async () => {
    const evil = '<img src=x onerror="alert(1)"><a href="javascript:alert(1)">x</a>';
    const { w } = await openWith({ needs: [evil] });
    expect(w.get('[data-test=bg-op-need] > bdi').text()).toBe(evil);
    expect(w.get('[data-test=bg-op-needs]').find('img, a').exists()).toBe(false);
  });

  it('an export, a running import and one that failed or was cancelled show none', async () => {
    for (const o of [{ op: 'export' }, { state: 'running' }, { state: 'failed', error: 'x' }, { state: 'cancelled' }] as Partial<BackgroundOp>[]) {
      expect((await openWith({ needs: ['a'], ...o })).w.find('[data-test=bg-op-needs]').exists(), JSON.stringify(o)).toBe(false);
    }
  });

  it('a long list scrolls in the panel, not in a box of its own', () => {
    const read = (f: string) => readFileSync(resolve(__dirname, `../../src/renderer/src/components/${f}`), 'utf8');
    expect(read('BackgroundOpsIndicator.vue')).toMatch(/\.bg-list \{[^}]*max-height: [^}]*overflow-y: auto/);
    for (const rule of read('BackgroundOpStatus.vue').match(/\.needs[^{]*\{[^}]*\}/g)!) expect(rule).not.toMatch(/overflow|height/);
  });
});

// The test DOM has no layout: the mark's box and the window's width are given, the panel's box is read from its style.
describe('the panel stays inside the window', () => {
  const innerWidth = window.innerWidth;
  afterEach(() => { window.innerWidth = innerWidth; });

  /** Opens the panel with the mark at left-right in a window `width` wide. */
  async function openAt(width: number, left: number, right: number, o: Partial<BackgroundOp> = {}) {
    window.innerWidth = width;
    const { w } = mountIt([op(o)]);
    await flushPromises();
    const mark = { left, right };
    w.get('[data-test=bg-ops]').element.getBoundingClientRect = () => new DOMRect(mark.left, 11, mark.right - mark.left, 30);
    await openIt(w);
    return { w, mark };
  }
  function box(w: VueWrapper) {
    const s = (w.get('[data-test=bg-ops-list]').element as HTMLElement).style;
    const right = window.innerWidth - parseFloat(s.right);
    return { left: right - parseFloat(s.width), right, width: parseFloat(s.width), top: parseFloat(s.top) };
  }

  const ended = { endedAt: new Date().toISOString(), teamPaused: true };
  const states: { name: string; o: Partial<BackgroundOp>; buttons: string[] }[] = [
    { name: 'running', o: { state: 'running' }, buttons: ['bg-op-cancel'] },
    { name: 'done', o: { ...ended, state: 'done', step: 'done' }, buttons: ['bg-op-resume', 'bg-op-dismiss'] },
    { name: 'failed', o: { ...ended, state: 'failed', error: 'x'.repeat(300) }, buttons: ['bg-op-resume', 'bg-op-dismiss'] },
  ];
  for (const kind of ['import', 'export'] as const) {
    for (const s of states) {
      it(`at 375, ${kind} ${s.name}: 12 px clear of both edges, its buttons in it`, async () => {
        const { w } = await openAt(375, 206, 236, { ...s.o, op: kind });
        expect(box(w)).toEqual({ left: 12, right: 363, width: 351, top: 47 });
        const panel = w.get('[data-test=bg-ops-list]');
        for (const b of s.buttons) expect(panel.find(`[data-test=${b}]`).exists(), b).toBe(true);
      });
    }
  }

  it('at 1280 it is 380 wide with its right edge at the mark\'s; at the window\'s edges it keeps 12 px', async () => {
    expect(box((await openAt(1280, 1000, 1030)).w)).toEqual({ left: 650, right: 1030, width: 380, top: 47 });
    expect(box((await openAt(1280, 4, 34)).w)).toMatchObject({ left: 12, right: 392 });
    expect(box((await openAt(1280, 1248, 1278)).w)).toMatchObject({ left: 888, right: 1268 });
    expect(box((await openAt(375, 4, 34)).w)).toMatchObject({ left: 12, right: 363 });
  });

  it('is placed again when the window is resized while it is open, and not after it closed', async () => {
    const { w, mark } = await openAt(1280, 1000, 1030);
    window.innerWidth = 375;
    Object.assign(mark, { left: 206, right: 236 });
    window.dispatchEvent(new Event('resize'));
    await flushPromises();
    expect(box(w)).toMatchObject({ left: 12, right: 363 });
    await openIt(w); // closes
    window.dispatchEvent(new Event('resize'));
    await flushPromises();
    expect(w.find('[data-test=bg-ops-list]').exists()).toBe(false);
  });

  it('is fixed to the window, counts its padding in its width, and wraps a long name', () => {
    const css = readFileSync(resolve(__dirname, '../../src/renderer/src/components/BackgroundOpsIndicator.vue'), 'utf8');
    const rule = /\.bg-list \{[^}]*\}/.exec(css)![0];
    expect(rule).toContain('position: fixed');
    expect(rule).toContain('box-sizing: border-box');
    expect(rule).not.toMatch(/[\s;](width|right|left):/); // putPanel gives them
    expect(css).toMatch(/\.bg-head strong \{[^}]*min-width: 0;[^}]*overflow-wrap: anywhere/);
    const status = readFileSync(resolve(__dirname, '../../src/renderer/src/components/BackgroundOpStatus.vue'), 'utf8');
    expect(status).toMatch(/\.op \{[^}]*min-width: 0;[^}]*overflow-wrap: anywhere/);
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
