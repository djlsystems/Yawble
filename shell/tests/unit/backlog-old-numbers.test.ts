// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import type { YawbleApi } from '../../src/shared/ipc';

const base = {
  team: null, body: 'See B836 and B900.', state: 'pending', position: 1, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Fix',
};
type Row = Record<string, unknown> & { id: number; label: string; title: string };
const when = '2026-12-20T12:00:00Z';
const day = (t: string) => { const d = new Date(t); return `${d.getFullYear()}-${String(d.getMonth() + 1).padStart(2, '0')}-${String(d.getDate()).padStart(2, '0')}`; };

function core(live: Row[], archived: Row[], detail: (id: number) => Record<string, unknown>) {
  const calls: { method: string; params: Record<string, unknown> }[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? archived : live;
      if (method === 'backlog.item') { const row = [...live, ...archived].find((r) => r.id === params.id)!; return { ...row, dispatches: [], ...detail(params.id as number) }; }
      return {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}
const teams = [{ id: 'tm5', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 }];
async function open(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams, api, pollMs: 60_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
async function pick(w: VueWrapper, n: number) { await w.findAll('[data-test=backlog-row]')[n].trigger('click'); await flushPromises(); }
const wasLines = (w: VueWrapper) => w.findAll('[data-test=backlog-was-line]').map((l) => l.text());
const notes = (w: VueWrapper) => w.findAll('[data-test=backlog-old-number]').map((l) => l.text().replace(/\s+/g, ' '));

beforeEach(() => resetBacklogDraft());
afterEach(() => { document.body.innerHTML = ''; resetBacklogDraft(); });

describe('an imported item', () => {
  const a: Row = { ...base, id: 1335, label: 'B1335', title: 'Fix the login', was: [{ label: 'B836', importedAt: when }, { label: 'B12', importedAt: null }] };
  const b: Row = { ...base, id: 1336, label: 'B1336', title: 'Other' };

  it('says what it was before each import, one line each', async () => {
    const { api } = core([a, b], [], () => ({}));
    const w = await open(api);
    await pick(w, 0);
    expect(wasLines(w)).toEqual([`Was B836 before the import of ${day(when)}`, 'Was B12 before the import']);
    w.unmount();
  });

  it('notes what each old number in the text is now: an item, itself, a deleted one', async () => {
    const oldNumbers = [
      { label: 'B836', id: 1335, now: 'B1335', title: 'Fix the login', self: false },
      { label: 'B900', id: null, now: null, title: null, self: false },
      { label: 'B12', id: 1335, now: 'B1335', title: 'Fix the login', self: true },
    ];
    const { api } = core([a, b], [], (id) => (id === 1335 ? { oldNumbers } : {}));
    const w = await open(api);
    await pick(w, 1);
    // another item's: nothing shown while it has none
    expect(notes(w)).toEqual([]);
    await pick(w, 0);
    expect(notes(w)).toEqual([
      'B836 in this text, from before the import, is now B1335 Fix the login',
      'B900 in this text, from before the import, was an item that has since been deleted',
      'B12 in this text, from before the import, is this item',
    ]);
    // the same notes in Edit
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    expect(notes(w)).toHaveLength(3);
    w.unmount();
  });

  it('opens the new number\'s item, also from the archive tab', async () => {
    const target: Row = { ...base, id: 1400, label: 'B1400', title: 'Gone to the archive', archivedAt: '2026-01-01T00:00:00Z' };
    const oldNumbers = [{ label: 'B1', id: 1336, now: 'B1336', title: 'Other', self: false }, { label: 'B2', id: 1400, now: 'B1400', title: 'Gone to the archive', self: false }];
    const { api } = core([a, b], [target], (id) => (id === 1335 ? { oldNumbers } : {}));
    const w = await open(api);
    await pick(w, 0);
    const links = w.findAll('[data-test=backlog-old-number-open]');
    expect(links.map((l) => l.text())).toEqual(['B1336', 'B1400']);
    await links[0].trigger('click');
    await flushPromises();
    expect((w.get('[data-test=backlog-item-title]').element as HTMLInputElement).value).toBe('Other');
    // B1400 is in the archive: the page goes there
    await pick(w, 0);
    await w.findAll('[data-test=backlog-old-number-open]')[1]?.trigger('click');
    await flushPromises();
    expect((w.get('[data-test=backlog-item-title]').element as HTMLInputElement).value).toBe('Gone to the archive');
    expect(w.get('[data-test=backlog-tab-archived]').classes()).toContain('on');
    w.unmount();
  });

  it('shows a title as text, never as HTML', async () => {
    const oldNumbers = [{ label: 'B836', id: 1336, now: 'B1336', title: '<img src=x onerror=alert(1)><b>bold</b>', self: false }];
    const { api } = core([a, b], [], () => ({ oldNumbers }));
    const w = await open(api);
    await pick(w, 0);
    const li = w.get('[data-test=backlog-old-number]');
    expect(li.find('img').exists()).toBe(false);
    expect(li.find('b').exists()).toBe(false);
    expect(li.text()).toContain('<img src=x onerror=alert(1)><b>bold</b>');
    w.unmount();
  });

  it('reads the notes again after a save, and keeps the spec ahead of many notes', async () => {
    let n = 1;
    const many = () => Array.from({ length: 40 }, (_, k) => ({ label: `B${k + 1}`, id: null, now: null, title: null, self: false }));
    const { api, calls } = core([a], [], () => ({ oldNumbers: n === 1 ? [] : many() }));
    const w = await open(api);
    await pick(w, 0);
    expect(notes(w)).toEqual([]);
    n = 2;
    await w.get('[data-test=backlog-item-edit]').trigger('click');
    await w.get('[data-test=backlog-item-title]').setValue('Fix the login now');
    calls.length = 0;
    await w.get('[data-test=backlog-item-save]').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.method)).toContain('backlog.item');
    expect(notes(w)).toHaveLength(40);
    // one list of its own (scrolls inside), placed after the spec
    const html = w.html();
    expect(html.indexOf('backlog-item-body')).toBeLessThan(html.indexOf('backlog-old-numbers'));
    w.unmount();
  });

  it('shows a note with a missing title as the number alone', async () => {
    const oldNumbers = [{ label: 'B836', id: 1336, now: 'B1336', title: null, self: false }];
    const { api } = core([a, b], [], () => ({ oldNumbers }));
    const w = await open(api);
    await pick(w, 0);
    expect(notes(w)).toEqual(['B836 in this text, from before the import, is now B1336']);
    w.unmount();
  });

  it('an archived item shows the same', async () => {
    const arch: Row = { ...a, archivedAt: '2026-01-01T00:00:00Z' };
    const { api } = core([], [arch], () => ({ oldNumbers: [{ label: 'B9', id: null, now: null, title: null, self: false }] }));
    const w = await open(api);
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    await pick(w, 0);
    expect(wasLines(w)).toHaveLength(2);
    expect(notes(w)).toEqual(['B9 in this text, from before the import, was an item that has since been deleted']);
    w.unmount();
  });
});

describe('an answer without the new fields', () => {
  it('shows no was line and no note', async () => {
    const plain: Row = { ...base, id: 1, label: 'B001', title: 'Plain' };
    const { api } = core([plain], [], () => ({}));
    const w = await open(api);
    await pick(w, 0);
    expect(w.find('[data-test=backlog-was]').exists()).toBe(false);
    expect(w.find('[data-test=backlog-old-numbers]').exists()).toBe(false);
    w.unmount();
  });
  it('shows nothing for empty lists', async () => {
    const plain: Row = { ...base, id: 1, label: 'B001', title: 'Plain', was: [] };
    const { api } = core([plain], [], () => ({ oldNumbers: [] }));
    const w = await open(api);
    await pick(w, 0);
    expect(w.find('[data-test=backlog-was]').exists()).toBe(false);
    expect(w.find('[data-test=backlog-old-numbers]').exists()).toBe(false);
    w.unmount();
  });
});

describe('the search', () => {
  const a: Row = { ...base, id: 5, label: 'B1335', title: 'Fix the login', body: 'x', was: [{ label: 'B836', importedAt: when }] };
  const b: Row = { ...base, id: 6, label: 'B1336', title: 'Other', body: 'y' };
  it('finds an item by its old number and the row says why', async () => {
    const { api } = core([a, b], [], () => ({}));
    const w = await open(api);
    expect(w.findAll('[data-test=backlog-row]')).toHaveLength(2);
    expect(w.find('[data-test=backlog-row-was]').exists()).toBe(false);
    await w.get('[data-test=backlog-search]').setValue('b836');
    const rows = w.findAll('[data-test=backlog-row]');
    expect(rows).toHaveLength(1);
    expect(rows[0].get('[data-test=backlog-row-was]').text()).toBe('was B836');
    await w.get('[data-test=backlog-search]').setValue('');
    expect(w.find('[data-test=backlog-row-was]').exists()).toBe(false);
    w.unmount();
  });
});
