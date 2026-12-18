// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import type { YawbleApi } from '../../src/shared/ipc';

const item = (id: number, over: Record<string, unknown> = {}) => ({
  id, label: `B00${id}`, team: null, title: `Item ${id}`, body: '', state: 'ready', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', ...over,
});
type Call = { method: string; params: Record<string, unknown> };

/** A core that answers the backlog calls, records each one, and fails the ids listed in `fail`. */
function core(live: ReturnType<typeof item>[], archived: ReturnType<typeof item>[] = [], fail: number[] = []) {
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? archived : live;
      if (method === 'backlog.item') return { ...live.find((i) => i.id === params.id), dispatches: [{ teamId: 'tm42', team: 'Billing', teamGone: false, deliverable: 7 }] };
      if (fail.includes(params.id as number)) throw new Error(`RpcError[bad_params]: no can do`);
      return live.find((i) => i.id === params.id) ?? {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, sent: (m: string) => calls.filter((c) => c.method === m) };
}
const teams = [{ id: 'tm5', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }];

async function open(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
const boxes = (w: VueWrapper) => w.findAll('[data-test=backlog-pick]');
const ticked = (w: VueWrapper) => boxes(w).map((b) => (b.element as HTMLInputElement).checked);
async function tick(w: VueWrapper, n: number, shiftKey = false) { await boxes(w)[n].trigger('click', { shiftKey }); }

afterEach(() => { remoteAccess.value = 'full'; document.body.innerHTML = ''; });

describe('picking backlog rows', () => {
  it('ticks a row, a Shift range, and every row from the header; the bar counts them and clears them', async () => {
    const { api } = core([item(1), item(2), item(3), item(4), item(5)]);
    const w = await open(api);
    expect(w.find('[data-test=backlog-bulk]').exists()).toBe(false);

    await tick(w, 1);
    expect(w.get('[data-test=backlog-picked-count]').text()).toBe('1 selected');
    const all = w.get('[data-test=backlog-pick-all]').element as HTMLInputElement;
    expect(all.indeterminate).toBe(true);
    // Shift with the next tick ticks every row between the two.
    await tick(w, 3, true);
    expect(ticked(w)).toEqual([false, true, true, true, false]);
    expect(w.get('[data-test=backlog-picked-count]').text()).toBe('3 selected');

    await w.get('[data-test=backlog-pick-all]').trigger('change');
    expect(ticked(w)).toEqual([true, true, true, true, true]);
    expect(all.checked).toBe(true);
    expect(all.indeterminate).toBe(false);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    expect(ticked(w)).toEqual([false, false, false, false, false]);

    await tick(w, 0);
    await w.get('[data-test=backlog-picked-clear]').trigger('click');
    expect(w.find('[data-test=backlog-bulk]').exists()).toBe(false);
    // Ticking a row does not open it.
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
  });

  it('drops a tick when its row is no longer shown', async () => {
    const { api } = core([item(1, { title: 'Alpha' }), item(2, { title: 'Beta' })]);
    const w = await open(api);
    await tick(w, 0); await tick(w, 1);
    await w.get('[data-test=backlog-search]').setValue('beta');
    expect(w.get('[data-test=backlog-picked-count]').text()).toBe('1 selected');
    await w.get('[data-test=backlog-search]').setValue('');
    expect(ticked(w)).toEqual([false, true]);
  });

  it('has no checkboxes and no bar for a Visitor', async () => {
    remoteAccess.value = 'read';
    const { api } = core([item(1)]);
    const w = await open(api);
    expect(w.find('[data-test=backlog-pick-all]').exists()).toBe(false);
    expect(boxes(w)).toHaveLength(0);
    expect(w.find('[data-test=backlog-bulk]').exists()).toBe(false);
  });
});

describe('acting on the picked backlog items', () => {
  it('marks the pending ones ready, one call each, names the others skipped and reads the list once', async () => {
    const c = core([item(1, { state: 'pending' }), item(2, { state: 'ready' }), item(3, { state: 'pending' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    const lists = c.sent('backlog.list').length;
    await w.get('[data-test=backlog-bulk-ready]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit').map((x) => x.params)).toEqual([{ id: 1, state: 'ready' }, { id: 3, state: 'ready' }]);
    expect(c.sent('backlog.list').length - lists).toBe(1);
    expect(w.get('[data-test=backlog-bulk-report-done]').text()).toBe('2 items marked ready.');
    expect(w.get('[data-test=backlog-bulk-report-skipped]').text()).toContain('B002 (already ready)');
  });

  it('moves them back to pending and marks the ready and declared ones implemented', async () => {
    const c = core([item(1, { state: 'pending' }), item(2, { state: 'ready' }), item(3, { state: 'declared' }), item(4, { state: 'implemented' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-implemented]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit').map((x) => x.params)).toEqual([{ id: 2, state: 'implemented' }, { id: 3, state: 'implemented' }]);
    expect(w.get('[data-test=backlog-bulk-report-skipped]').text()).toContain('B001 (pending: mark it ready first)');

    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-pending]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.edit').slice(2).map((x) => x.params)).toEqual([{ id: 2, state: 'pending' }, { id: 3, state: 'pending' }, { id: 4, state: 'pending' }]);
  });

  it('archives each one; one that fails is named, the rest still go, and it stays ticked', async () => {
    const c = core([item(1), item(2), item(3)], [], [2]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-archive]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.archive').map((x) => x.params.id)).toEqual([1, 2, 3]);
    expect(w.get('[data-test=backlog-bulk-report-done]').text()).toBe('2 items archived.');
    expect(w.findAll('[data-test=backlog-bulk-report-failed]').map((f) => f.text())).toEqual(['B002 failed: no can do']);
    expect(w.get('[data-test=backlog-picked-count]').text()).toBe('1 selected');
    expect(ticked(w)).toEqual([false, true, false]);
  });

  it('restores archived items, and deletes them after one confirm for all', async () => {
    const gone = [item(1, { archivedAt: '2026-11-30T10:00:00Z' }), item(2, { archivedAt: '2026-11-30T10:00:00Z' })];
    const c = core([], gone);
    const w = await open(c.api);
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=backlog-bulk-archive]').exists()).toBe(false);
    await w.get('[data-test=backlog-pick-all]').trigger('change');

    await w.get('[data-test=backlog-bulk-delete]').trigger('click');
    expect(c.sent('backlog.delete')).toHaveLength(0);
    expect(w.get('[data-test=backlog-bulk-delete-confirm]').text()).toContain('Delete these 2 items (B001, B002) for good?');
    await w.get('[data-test=backlog-bulk-delete-yes]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.delete').map((x) => x.params)).toEqual([{ id: 1 }, { id: 2 }]);

    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-restore]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.restore').map((x) => x.params)).toEqual([{ id: 1 }, { id: 2 }]);
  });

  it('dispatches only the ready items, naming the others, and asks before dispatching an in-flight one again', async () => {
    const c = core([item(1, { state: 'pending' }), item(2), item(3, { inFlight: true, dispatchedTeam: 'payments', dispatchedAt: '2026-11-30T10:00:00Z' }), item(4, { state: 'declared' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-dispatch-open]').trigger('click');
    expect(w.get('[data-test=backlog-bulk-dispatch-skip]').text()).toContain('B001, B004');

    await w.get('[data-test=backlog-bulk-dispatch]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.dispatch')).toHaveLength(0);
    expect(w.get('[data-test=backlog-bulk-again-confirm]').text()).toContain('B003 is still in flight');

    await w.get('[data-test=backlog-bulk-dispatch]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.dispatch').map((x) => x.params)).toEqual([{ id: 2, teamId: 'tm5', again: false }, { id: 3, teamId: 'tm5', again: true }]);
    expect(w.get('[data-test=backlog-bulk-report-done]').text()).toBe('2 items dispatched.');
    expect(w.get('[data-test=backlog-bulk-report-skipped]').text()).toContain('B001 (pending: mark it ready first)');
    expect(w.get('[data-test=backlog-bulk-report-skipped]').text()).toContain('B004 (done: move it back to pending first)');
  });

  it('dispatches to a new team: the first item makes it, the rest go to it', async () => {
    const c = core([item(1), item(2)]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-pick-all]').trigger('change');
    await w.get('[data-test=backlog-bulk-dispatch-open]').trigger('click');
    await w.get('[data-test=backlog-bulk-team]').setValue('new');
    await w.get('[data-test=backlog-bulk-new-team]').setValue('Billing');
    await w.get('[data-test=backlog-bulk-dispatch]').trigger('click');
    await flushPromises();
    expect(c.sent('backlog.dispatchNew').map((x) => x.params)).toEqual([{ id: 1, name: 'Billing' }]);
    expect(c.sent('backlog.dispatch').map((x) => x.params)).toEqual([{ id: 2, teamId: 'tm42', again: false }]);
  });
});
