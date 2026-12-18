// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { backlogDraft, resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import type { YawbleApi } from '../../src/shared/ipc';

const item = {
  id: 1, label: 'B001', team: null, title: 'Item 1', body: 'The old spec.', state: 'pending', position: 1, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature',
};
type Call = { method: string; params: Record<string, unknown> };

/** A core that stores the body backlog.edit is given, an empty one as "", and answers later reads with it. */
function core() {
  let live = { ...item };
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? [] : [live];
      if (method === 'backlog.item') return { ...live, dispatches: [] };
      if (method === 'backlog.edit') {
        if (typeof params.title === 'string') live = { ...live, title: params.title };
        if (typeof params.body === 'string') live = { ...live, body: params.body };
        return live;
      }
      return {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, sent: (m: string) => calls.filter((c) => c.method === m), body: () => live.body };
}
const teams = [{ id: 'tm5', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }];

async function open(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
const editor = (w: VueWrapper) => w.get<HTMLTextAreaElement>('[data-test=backlog-item-body]').element.value;

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); });

describe('an emptied spec', () => {
  it('is saved as body "" and stays empty after the reload', async () => {
    const { api, calls, sent, body } = core();
    const w = await open(api);
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=backlog-item-read]').text()).toContain('The old spec.');

    await w.get('[data-test=backlog-item-edit]').trigger('click');
    await w.get('[data-test=backlog-item-body]').setValue('');
    calls.length = 0;
    await w.get('[data-test=backlog-item-save]').trigger('click');
    await flushPromises();

    const edits = sent('backlog.edit');
    expect(edits).toHaveLength(1);
    expect(edits[0].params).toHaveProperty('body', '');
    expect(edits[0].params.body).toBe('');
    expect(body()).toBe('');
    // Save reloads the list and the open item.
    expect(calls.map((c) => c.method)).toEqual(['backlog.edit', 'backlog.list', 'backlog.item']);

    expect(editor(w)).toBe('');
    expect(backlogDraft.edit).toBeNull();
    await w.get('[data-test=backlog-item-readmode]').trigger('click');
    const read = w.get('[data-test=backlog-item-read]').text();
    expect(read).toContain('No spec yet.');
    expect(read).not.toContain('The old spec.');
    w.unmount();
  });

  it('is still empty when the item is opened again on a fresh page', async () => {
    const { api } = core();
    let w = await open(api);
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    await w.get('[data-test=backlog-item-body]').setValue('');
    await w.get('[data-test=backlog-item-save]').trigger('click');
    await flushPromises();
    w.unmount();

    w = await open(api);
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    const read = w.get('[data-test=backlog-item-read]').text();
    expect(read).toContain('No spec yet.');
    expect(read).not.toContain('The old spec.');
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    expect(editor(w)).toBe('');
    w.unmount();
  });
});
