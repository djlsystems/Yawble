// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { backlogDraft, resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import type { YawbleApi } from '../../src/shared/ipc';

const item = (id: number, over: Record<string, unknown> = {}) => ({
  id, label: `B00${id}`, team: null, title: `Item ${id}`, body: `Spec ${id}`, state: 'pending', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', ...over,
});
type Call = { method: string; params: Record<string, unknown> };

/** A core with a live list it changes as the page adds, edits and archives items. */
function core(start: ReturnType<typeof item>[]) {
  let live = [...start];
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? [] : live;
      if (method === 'backlog.item') return { ...live.find((i) => i.id === params.id), dispatches: [] };
      if (method === 'backlog.add') { const n = item(live.length + 10, { title: params.title, body: params.body }); live = [...live, n]; return n; }
      if (method === 'backlog.edit') { live = live.map((i) => (i.id === params.id ? { ...i, ...params } : i)); return live.find((i) => i.id === params.id); }
      if (method === 'backlog.archive') { live = live.filter((i) => i.id !== params.id); return {}; }
      return {};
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
const value = (w: VueWrapper, test: string) => (w.get(`[data-test=${test}]`).element as HTMLInputElement).value;
async function openFirst(w: VueWrapper) { await w.findAll('[data-test=backlog-row]')[0].trigger('click'); await flushPromises(); }

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); });

describe('a new backlog item not yet added', () => {
  it('is still there, form open, after leaving the page and coming back', async () => {
    const { api } = core([item(1)]);
    let w = await open(api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    await w.get('[data-test=backlog-new-body]').setValue('Under a second.');
    await w.get('[data-test=backlog-new-type]').setValue('Research');
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-new]').exists()).toBe(true);
    expect(value(w, 'backlog-new-title')).toBe('Faster search');
    expect(value(w, 'backlog-new-body')).toBe('Under a second.');
    expect((w.get('[data-test=backlog-new-type]').element as HTMLSelectElement).value).toBe('Research');
    w.unmount();
  });

  it('is gone once added', async () => {
    const { api, sent } = core([item(1)]);
    let w = await open(api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=backlog-new-title]').setValue('Faster search');
    await w.get('[data-test=backlog-new-type]').setValue('Fix');
    await w.get('[data-test=backlog-new-save]').trigger('click');
    await flushPromises();
    expect(sent('backlog.add')).toHaveLength(1);
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-new]').exists()).toBe(false);
    await w.get('[data-test=backlog-add]').trigger('click');
    expect(value(w, 'backlog-new-title')).toBe('');
    expect(value(w, 'backlog-new-body')).toBe('');
    expect((w.get('[data-test=backlog-new-type]').element as HTMLSelectElement).value).toBe('');
    w.unmount();
  });

  it('is gone once cancelled', async () => {
    const { api } = core([item(1)]);
    let w = await open(api);
    await w.get('[data-test=backlog-add]').trigger('click');
    await w.get('[data-test=backlog-new-title]').setValue('Never mind');
    await w.get('[data-test=backlog-new] .buttons button').trigger('click'); // Cancel
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-new]').exists()).toBe(false);
    await w.get('[data-test=backlog-add]').trigger('click');
    expect(value(w, 'backlog-new-title')).toBe('');
    w.unmount();
  });
});

describe('unsaved edits of an opened item', () => {
  it('reopen that item with them after leaving the page', async () => {
    const { api } = core([item(1), item(2)]);
    let w = await open(api);
    await w.findAll('[data-test=backlog-row]')[1].trigger('click');
    await flushPromises();
    await w.get('[data-test=backlog-item-title]').setValue('Item 2, sharper');
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    await w.get('[data-test=backlog-item-body]').setValue('A better spec.');
    w.unmount();

    w = await open(api);
    expect(w.get('[data-test=backlog-item] .mono').text()).toBe('B002');
    expect(value(w, 'backlog-item-title')).toBe('Item 2, sharper');
    expect(value(w, 'backlog-item-body')).toBe('A better spec.');
    expect(w.find('[data-test=backlog-item-save]').exists()).toBe(true);
    w.unmount();
  });

  it('are gone once saved', async () => {
    const { api, sent } = core([item(1)]);
    let w = await open(api);
    await openFirst(w);
    await w.get('[data-test=backlog-item-title]').setValue('Renamed');
    await w.get('[data-test=backlog-item-save]').trigger('click');
    await flushPromises();
    expect(sent('backlog.edit')[0].params).toMatchObject({ id: 1, title: 'Renamed' });
    expect(backlogDraft.edit).toBeNull();
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    w.unmount();
  });

  it('are gone once discarded, or when the item is closed', async () => {
    const { api } = core([item(1)]);
    let w = await open(api);
    await openFirst(w);
    await w.get('[data-test=backlog-item-title]').setValue('Typo');
    expect(backlogDraft.edit).toMatchObject({ id: 1, title: 'Typo' });
    await w.findAll('[data-test=backlog-item] .buttons button')[0].trigger('click'); // Discard
    expect(backlogDraft.edit).toBeNull();

    await w.get('[data-test=backlog-item-title]').setValue('Typo again');
    await w.get('[data-test=backlog-item] .ihead button[aria-label=Close]').trigger('click');
    expect(backlogDraft.edit).toBeNull();
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    w.unmount();
  });

  it('are dropped when the item is archived', async () => {
    const { api } = core([item(1), item(2)]);
    let w = await open(api);
    await openFirst(w);
    await w.get('[data-test=backlog-item-title]').setValue('Half done');
    await w.get('[data-test=backlog-archive]').trigger('click');
    await flushPromises();
    expect(backlogDraft.edit).toBeNull();
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    w.unmount();
  });
});
