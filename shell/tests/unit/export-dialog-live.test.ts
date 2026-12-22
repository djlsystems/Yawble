// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { BackgroundOp } from '../../src/shared/methods';
import { scopedCss } from './scoped-css';

// The export dialog after Continue: each team's row follows its own background export (by the op id its start answered)
// from the shared list, to its end. A scripted fake core that keeps the ops; no file is written.
const team = (id: string, name: string) => ({ id, name } as TeamSummary);
const ALPHA = team('tm1', 'Alpha');
const BETA = team('tm2', 'Beta');
const op = (teamId: string, o: Partial<BackgroundOp> = {}): BackgroundOp => ({
  opId: `op-${teamId}`, op: 'export', teamId, teamName: teamId, state: 'running', step: 'pausing', stepDetail: null, stepPercent: null, bytesWritten: 0,
  totalBytes: null, totalIsEstimate: true, percent: null, startedAt: new Date().toISOString(), endedAt: null, path: `C:\\out\\${teamId}.yawble-team`,
  sizeBytes: null, error: null, teamPaused: false, ...o,
});
const ENDED = { endedAt: new Date().toISOString() };

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; vi.useRealTimers(); });

function mountDialog(teams: TeamSummary[], opts: { remote?: boolean; before?: BackgroundOp[]; fail?: Set<string>; start?: () => Promise<void>; dropped?: boolean } = {}) {
  const core = { ops: [...(opts.before ?? [])] };
  const calls: { method: string; params: any }[] = [];
  const shown: string[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'teams.backgroundOps') return { ops: core.ops };
      if (method === 'teams.exportStart') {
        await opts.start?.();
        if (opts.fail?.has(params.teamId)) throw new Error('already being exported');
        if (!opts.dropped) core.ops = [...core.ops, op(params.teamId)];
        return { opId: `op-${params.teamId}`, path: params.path ?? `/data/exports/${params.teamId}.yawble-team` };
      }
      if (method === 'teams.backgroundOp.cancel') { core.ops = core.ops.map((o) => (o.opId === params.opId ? { ...o, state: 'cancelling' as const } : o)); return { cancelled: true }; }
      throw new Error(`unexpected ${method}`);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
    pickFolder: async () => 'C:\\out',
    pickSaveFile: async () => 'C:\\out\\tm1.yawble-team',
    showInFolder: async (p: string) => { shown.push(p); },
    remote: !!opts.remote,
  } as unknown as YawbleApi;
  const w = mount(ExportTeamDialog, { props: { teams, selected: teams.map((t) => t.id), api }, attachTo: document.body });
  wrappers.push(w);
  /** The core changes the ops and publishes its event. */
  const publish = async (ops: BackgroundOp[]) => { core.ops = ops; for (const l of [...listeners]) l({ event: 'teams.backgroundOps', data: null }); await flushPromises(); };
  const go = async () => {
    await flushPromises();
    if (teams.length > 1 && !opts.remote) { await w.get('[data-test=export-pick]').trigger('click'); await flushPromises(); }
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
  };
  const row = (i = 0) => w.findAll('[data-test=export-row]')[i];
  const of = (method: string) => calls.filter((c) => c.method === method);
  return { w, core, calls, shown, listeners, publish, go, row, of };
}

describe('the running export in the dialog', () => {
  it('shows the step, git\'s percent, the bytes and the elapsed time as they change, and says Close leaves it running', async () => {
    const { w, publish, go, row } = mountDialog([ALPHA]);
    await go();
    expect(w.emitted('close')).toBeUndefined();
    expect(row().get('[data-test=bg-op-step]').text()).toBe('Pausing the team');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 running');
    expect(w.get('[data-test=export-close-note]').text()).toContain('Close leaves the export running in the background');
    await publish([op('tm1', { step: 'secrets' })]);
    expect(row().get('[data-test=bg-op-step]').text()).toBe('Sealing secrets');
    await publish([op('tm1', { step: 'repository', stepDetail: 'web', stepPercent: 43, bytesWritten: 3 * 1024 ** 2, percent: 20, startedAt: new Date(Date.now() - 125_000).toISOString() })]);
    expect(row().get('[data-test=bg-op-step]').text()).toBe('Repository web bundle: 43%');
    expect(row().get('[data-test=bg-op-progress]').text()).toContain('3 MB written, about 20%');
    expect(row().get('[data-test=bg-op-elapsed]').text()).toMatch(/^2m 0\ds$/);
  });

  it('a core that sends no stepPercent shows the step without one', async () => {
    const { publish, go, row } = mountDialog([ALPHA]);
    await go();
    const { stepPercent: _none, ...old } = op('tm1', { step: 'repository', stepDetail: 'web' });
    await publish([old]);
    expect(row().get('[data-test=bg-op-step]').text()).toBe('Repository web bundle');
  });

  it('the elapsed time moves each second with no further read of the core', async () => {
    vi.useFakeTimers();
    const { go, row, of } = mountDialog([ALPHA]);
    await go();
    const reads = of('teams.backgroundOps').length;
    await vi.advanceTimersByTimeAsync(5000);
    expect(row().get('[data-test=bg-op-elapsed]').text()).toBe('5s');
    expect(of('teams.backgroundOps')).toHaveLength(reads);
  });

  it('Cancel stops that team\'s export only; the row reads Cancelling, then cancelled', async () => {
    const { w, go, row, of, publish } = mountDialog([ALPHA, BETA]);
    await go();
    await row(1).get('[data-test=bg-op-cancel]').trigger('click');
    await flushPromises();
    expect(of('teams.backgroundOp.cancel').map((c) => c.params)).toEqual([{ opId: 'op-tm2' }]);
    expect(row(1).get('[data-test=bg-op-step]').text()).toBe('Cancelling…');
    expect(row(1).get('[data-test=bg-op-cancel]').attributes('disabled')).toBeDefined();
    expect(row(0).get('[data-test=bg-op-step]').text()).toBe('Pausing the team');
    await publish([op('tm1'), op('tm2', { ...ENDED, state: 'cancelled', teamPaused: true })]);
    expect(row(1).get('[data-test=bg-op-cancelled]').text()).toBe('Export cancelled. The team stays paused.');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 running, 1 cancelled');
  });

  it('Close ends nothing and stops following the core', async () => {
    const { w, go, of, listeners } = mountDialog([ALPHA]);
    await go();
    await w.get('[data-test=export-close]').trigger('click');
    expect(w.emitted('close')).toHaveLength(1);
    w.unmount();
    expect(of('teams.backgroundOp.cancel')).toHaveLength(0);
    expect(listeners.size).toBe(0);
  });

  it('Escape and ✕ do nothing while the starts are asked for, and close it afterwards', async () => {
    let answer = () => {};
    const { w } = mountDialog([ALPHA], { start: () => new Promise<void>((r) => { answer = r; }) });
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await w.get('[data-test=modal-close]').trigger('click');
    expect(w.emitted('close')).toBeUndefined();
    answer();
    await flushPromises();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(w.emitted('close')).toHaveLength(1);
  });
});

describe('the end in the dialog', () => {
  it('done: the path, the size and Open folder; nothing says it still runs', async () => {
    const { w, go, row, publish, shown } = mountDialog([ALPHA]);
    await go();
    await publish([op('tm1', { ...ENDED, state: 'done', step: 'done', sizeBytes: 2 * 1024 ** 2, teamPaused: true })]);
    expect(row().get('[data-test=bg-op-done]').text()).toBe('Exported to C:\\out\\tm1.yawble-team (2 MB). The team stays paused.');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 exported');
    expect(w.find('[data-test=export-close-note]').exists()).toBe(false);
    expect(row().find('[data-test=bg-op-cancel]').exists()).toBe(false);
    await row().get('[data-test=bg-op-open]').trigger('click');
    expect(shown).toEqual(['C:\\out\\tm1.yawble-team']);
  });

  it('failed: the core\'s error in full, and no Retry failed (it did start)', async () => {
    const text = 'git bundle for repository web stopped responding (no progress for 2 minutes); the export was stopped and nothing was kept. This is a fault in Yawble and trying again will probably stop the same way: please report it with the core log.';
    const { w, go, row, publish } = mountDialog([ALPHA]);
    await go();
    await publish([op('tm1', { ...ENDED, state: 'failed', error: text, teamPaused: true })]);
    expect(row().get('[data-test=bg-op-failed]').text()).toBe(text);
    expect(w.get('[data-test=export-summary]').text()).toBe('1 failed');
    expect(w.find('[data-test=export-retry]').exists()).toBe(false);
  });

  it('an end already shown stays when it is dismissed elsewhere', async () => {
    const { go, row, publish } = mountDialog([ALPHA]);
    await go();
    await publish([op('tm1', { ...ENDED, state: 'done', sizeBytes: 1024 })]);
    await publish([]);
    expect(row().find('[data-test=bg-op-done]').exists()).toBe(true);
    expect(row().find('[data-test=export-gone]').exists()).toBe(false);
  });

  it('a running export that left the list is said to be no longer listed, with its path, and nothing runs on', async () => {
    const { w, go, row, publish } = mountDialog([ALPHA]);
    await go();
    await publish([]);
    expect(row().find('[data-test=bg-op-status]').exists()).toBe(false);
    expect(row().get('[data-test=export-gone]').text()).toContain('no longer listed');
    expect(row().get('[data-test=export-path]').text()).toBe('C:\\out\\tm1.yawble-team');
    expect(w.get('[data-test=export-summary]').text()).toBe('1 no longer listed');
    expect(w.find('[data-test=export-close-note]').exists()).toBe(false);
  });

  it('so is one that was gone before the first read after its start', async () => {
    const { go, row } = mountDialog([ALPHA], { dropped: true });
    await go();
    expect(row().find('[data-test=export-gone]').exists()).toBe(true);
  });
});

describe('the planned path on a row', () => {
  it('shows while it runs and while it is being cancelled', async () => {
    const { go, row, publish } = mountDialog([ALPHA]);
    await go();
    expect(row().get('[data-test=export-path]').text()).toBe('C:\\out\\tm1.yawble-team');
    await publish([op('tm1', { state: 'cancelling' })]);
    expect(row().find('[data-test=export-path]').exists()).toBe(true);
  });

  for (const state of ['failed', 'cancelled'] as const) {
    it(`is not there once the export ${state === 'failed' ? 'failed' : 'was cancelled'}, nor after that end is dismissed elsewhere`, async () => {
      const { go, row, publish } = mountDialog([ALPHA]);
      await go();
      await publish([op('tm1', { ...ENDED, state, error: state === 'failed' ? 'no room on the disk' : null })]);
      expect(row().find(`[data-test=bg-op-${state}]`).exists()).toBe(true);
      expect(row().find('[data-test=export-path]').exists()).toBe(false);
      expect(row().text()).not.toContain('tm1.yawble-team');
      await publish([]);
      expect(row().find('[data-test=export-path]').exists()).toBe(false);
    });
  }

  it('is as small and muted as the progress line above it', async () => {
    const { go, row } = mountDialog([ALPHA]);
    await go();
    const path = row().get('[data-test=export-path]');
    const progress = row().get('[data-test=bg-op-progress]');
    const size = scopedCss('BackgroundOpStatus.vue')(progress.element, 'font-size');
    expect(size).toBe('12px');
    expect(scopedCss('ExportTeamDialog.vue')(path.element, 'font-size')).toBe(size);
    for (const e of [path, progress]) expect(e.classes()).toContain('muted'); // the app-wide muted colour
  });
});

describe('several teams and an older export', () => {
  it('each team has its own row, matched by op id and not by an earlier export of the team', async () => {
    const before = op('tm1', { ...ENDED, opId: 'op-old', state: 'failed', error: 'an old failure' });
    const { w, go, row, publish } = mountDialog([ALPHA, BETA], { before: [before] });
    await go();
    await publish([before, op('tm1', { step: 'documents' }), op('tm2', { step: 'zipping' })]);
    expect([row(0), row(1)].map((r) => r.get('[data-test=bg-op-step]').text())).toEqual(['Documents', 'Zipping']);
    expect(w.text()).not.toContain('an old failure');
  });

  it('Retry failed starts only the one that could not start; the running one goes on', async () => {
    const fail = new Set(['tm2']);
    const { w, go, row, of } = mountDialog([ALPHA, BETA], { fail });
    await go();
    expect(w.get('[data-test=export-summary]').text()).toBe('1 running, 1 could not start');
    fail.clear();
    await w.get('[data-test=export-retry]').trigger('click');
    await flushPromises();
    expect(of('teams.exportStart').map((c) => c.params.teamId)).toEqual(['tm1', 'tm2', 'tm2']);
    expect([row(0), row(1)].every((r) => r.find('[data-test=bg-op-step]').exists())).toBe(true);
  });
});

describe('the passphrase once the exports have started', () => {
  const PASS = 'twelve chars!';
  const secretly = async (d: ReturnType<typeof mountDialog>) => {
    await d.w.get('[data-test=export-include-secrets]').setValue(true);
    await d.w.get('[data-test=export-passphrase]').setValue(PASS);
    await d.w.get('[data-test=export-passphrase-confirm]').setValue(PASS);
    await d.go();
  };
  const held = (w: VueWrapper) => (w.vm as unknown as { passphrase: string }).passphrase;
  it('is dropped, though the dialog stays open', async () => {
    const d = mountDialog([ALPHA]);
    await secretly(d);
    expect(d.of('teams.exportStart')[0].params.passphrase).toBe(PASS);
    expect(held(d.w)).toBe('');
  });
  it('is kept only while Retry failed may need it', async () => {
    const fail = new Set(['tm1']);
    const d = mountDialog([ALPHA], { fail });
    await secretly(d);
    expect(held(d.w)).toBe(PASS);
    fail.clear();
    await d.w.get('[data-test=export-retry]').trigger('click');
    await flushPromises();
    expect(d.of('teams.exportStart')[1].params.passphrase).toBe(PASS);
    expect(held(d.w)).toBe('');
  });
});

describe('a remote view', () => {
  it('shows the progress and the end, with no Cancel, Open folder or Dismiss', async () => {
    const { go, row, publish } = mountDialog([ALPHA], { remote: true });
    await go();
    const buttons = () => row().findAll('button');
    expect(row().find('[data-test=bg-op-step]').exists()).toBe(true);
    expect(row().get('[data-test=export-path]').text()).toBe('/data/exports/tm1.yawble-team');
    expect(buttons()).toHaveLength(0);
    await publish([op('tm1', { ...ENDED, state: 'done', sizeBytes: 1024 })]);
    expect(row().find('[data-test=bg-op-done]').exists()).toBe(true);
    expect(buttons()).toHaveLength(0);
  });
});
