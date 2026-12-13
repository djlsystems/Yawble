// @vitest-environment happy-dom
// A backlog item's type (Fix, Feature, Infrastructure, Research, Other): the list's Type column sits just before Status
// and sorts; its cell is a select that saves the pick with backlog.edit at once; a refusal shows in the page's error
// line and the select goes back to the saved type; an archived item's or a Visitor's select is disabled; the opened
// item's pane has the same select. Fakes only.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import BacklogView from '../../src/renderer/src/board/BacklogView.vue';
import BacklogList from '../../src/renderer/src/board/BacklogList.vue';
import type { BacklogItem } from '../../src/shared/coreTypes';
import { resetBacklogDraft } from '../../src/renderer/src/board/backlogDraft';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { YawbleApi } from '../../src/shared/ipc';

const item = (id: number, over: Record<string, unknown> = {}) => ({
  id, label: `B00${id}`, team: null, title: `Item ${id}`, body: `Spec ${id}`, state: 'pending', position: id, createdAt: '', updatedAt: '',
  archivedAt: null, dispatchedTeam: null, dispatchedDeliverable: null, dispatchedAt: null, inFlight: false, dispatchCount: 0, type: 'Feature', ...over,
});

type Call = { method: string; params: Record<string, unknown> };
/** A core keeping the items; backlog.edit stores the type, or throws `refuse` when it is set. */
function core(start: ReturnType<typeof item>[], o: { refuse?: string } = {}) {
  let live = start;
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown> = {}) => {
      calls.push({ method, params });
      if (method === 'backlog.list') return params.archived ? live.filter((i) => i.archivedAt) : live.filter((i) => !i.archivedAt);
      if (method === 'backlog.item') return { ...live.find((i) => i.id === params.id), dispatches: [] };
      if (method === 'backlog.edit') {
        if (o.refuse) throw new Error(o.refuse);
        live = live.map((i) => (i.id === params.id ? { ...i, ...params } : i));
        return live.find((i) => i.id === params.id);
      }
      return [];
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, sent: (m: string) => calls.filter((c) => c.method === m).map((c) => c.params) };
}

let wrappers: VueWrapper[] = [];
async function open(api: YawbleApi) {
  const w = mount(BacklogView, { props: { teams: [], api, pollMs: 60_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const cells = (w: VueWrapper) => w.findAll('[data-test=backlog-row]').map((r) => r.get('[data-test=backlog-type]').element as HTMLSelectElement);
const labels = (w: VueWrapper) => w.findAll('[data-test=backlog-row] td.lbl').map((c) => c.text());

beforeEach(() => { resetBacklogDraft(); applyRemoteAccess('full'); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; applyRemoteAccess('full'); resetBacklogDraft(); });

describe('the Backlog: Type column', () => {
  it('sits just before Status, each row showing its type in a select of the five types', async () => {
    const w = await open(core([item(1, { type: 'Fix' }), item(2, { type: 'Research' })]).api);
    const heads = w.findAll('thead th').map((t) => t.text());
    const at = heads.findIndex((h) => h.startsWith('Type'));
    expect(at).toBeGreaterThan(0);
    expect(heads[at + 1]).toMatch(/^Status/);
    expect(heads[at - 1]).toMatch(/^Title/);
    // The row's cells line up with the heads: the type cell is in the Type column, the status right after it.
    const row = w.findAll('[data-test=backlog-row]')[0].findAll('td');
    expect(row[at].find('[data-test=backlog-type]').exists()).toBe(true);
    expect(row[at + 1].find('[data-test=backlog-status]').exists()).toBe(true);
    expect(cells(w).map((s) => s.value)).toEqual(['Fix', 'Research']);
    expect([...cells(w)[0].options].map((o) => o.value)).toEqual(['Fix', 'Feature', 'Infrastructure', 'Research', 'Other']);
  });

  it('sorts by type in the order the types are listed, then the other way', async () => {
    const w = await open(core([item(1, { type: 'Other' }), item(2, { type: 'Fix' }), item(3, { type: 'Research' }), item(4, { type: 'Feature' })]).api);
    await w.get('[data-test=backlog-type-head]').trigger('click');
    expect(labels(w)).toEqual(['B002', 'B004', 'B003', 'B001']);
    expect(w.get('[data-test=backlog-type-head]').text()).toBe('Type ▴');
    await w.get('[data-test=backlog-type-head]').trigger('click');
    expect(labels(w)).toEqual(['B001', 'B003', 'B004', 'B002']);
  });

  it('a pick in a row saves it with backlog.edit at once, without opening the item', async () => {
    const c = core([item(1), item(2)]);
    const w = await open(c.api);
    cells(w)[1].value = 'Infrastructure';
    cells(w)[1].dispatchEvent(new Event('change'));
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 2, type: 'Infrastructure' }]);
    expect(cells(w).map((s) => s.value)).toEqual(['Feature', 'Infrastructure']);
    expect(w.find('[data-test=backlog-item]').exists()).toBe(false);
    expect(w.find('[data-test=backlog-error]').exists()).toBe(false);
  });

  it('a refused pick shows the core\'s reason in the error line and the select goes back to the saved type', async () => {
    const c = core([item(1, { type: 'Fix' })], { refuse: 'type must be one of: Fix, Feature, Infrastructure, Research, Other' });
    const w = await open(c.api);
    cells(w)[0].value = 'Other';
    cells(w)[0].dispatchEvent(new Event('change'));
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, type: 'Other' }]);
    expect(w.get('[data-test=backlog-error]').text()).toBe('type must be one of: Fix, Feature, Infrastructure, Research, Other');
    expect(cells(w)[0].value).toBe('Fix');
  });

  it('an item with no type from the core shows "Choose a type…" until one is picked', async () => {
    const c = core([item(1, { type: undefined })]);
    const w = await open(c.api);
    expect(cells(w)[0].value).toBe('');
    expect(cells(w)[0].selectedOptions[0]?.textContent).toBe('Choose a type…');
    cells(w)[0].value = 'Fix';
    cells(w)[0].dispatchEvent(new Event('change'));
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, type: 'Fix' }]);
    expect(cells(w)[0].value).toBe('Fix');
  });

  it('is disabled for an archived item and for a Visitor', async () => {
    const c = core([item(1), item(2, { archivedAt: '2026-12-01T00:00:00Z' })]);
    const w = await open(c.api);
    expect(cells(w)[0].disabled).toBe(false);
    await w.get('[data-test=backlog-tab-archived]').trigger('click');
    await flushPromises();
    expect(cells(w)[0].disabled).toBe(true);
    await w.get('[data-test=backlog-tab-live]').trigger('click');
    await flushPromises();
    applyRemoteAccess('read');
    await flushPromises();
    expect(cells(w)[0].disabled).toBe(true);
  });
});

describe('the opened item: its type', () => {
  it('shows the type and saves a change with backlog.edit; the row follows', async () => {
    const c = core([item(1, { type: 'Fix' })]);
    const w = await open(c.api);
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    const select = w.get('[data-test=backlog-item-type]').element as HTMLSelectElement;
    expect(select.value).toBe('Fix');
    select.value = 'Research';
    select.dispatchEvent(new Event('change'));
    await flushPromises();
    expect(c.sent('backlog.edit')).toEqual([{ id: 1, type: 'Research' }]);
    expect(cells(w)[0].value).toBe('Research');
    expect((w.get('[data-test=backlog-item-type]').element as HTMLSelectElement).value).toBe('Research');
  });

  it('a refusal shows in the error line and the select goes back', async () => {
    const c = core([item(1, { type: 'Fix' })], { refuse: 'No such item.' });
    const w = await open(c.api);
    await w.get('[data-test=backlog-row]').trigger('click');
    await flushPromises();
    const select = w.get('[data-test=backlog-item-type]').element as HTMLSelectElement;
    select.value = 'Feature';
    select.dispatchEvent(new Event('change'));
    await flushPromises();
    expect(w.get('[data-test=backlog-error]').text()).toBe('No such item.');
    expect(select.value).toBe('Fix');
  });
});

describe('the Type cell on a phone', () => {
  // happy-dom does no layout: the phone rules are read from the component's own styles.
  const css = readFileSync(resolve(__dirname, '../../src/renderer/src/board/BacklogList.vue'), 'utf8');
  const phone = css.slice(css.indexOf('@media (max-width: 759.98px) {'));
  const orderOf = (cell: string) => {
    const rule = [...phone.matchAll(/([^{}]+)\{([^}]*)\}/g)].find((r) => r[1].split(',').some((s) => s.trim() === `.list td.${cell}`));
    return rule ? Number(/order:\s*(\d+)/.exec(rule[2])?.[1] ?? 0) : 0;
  };

  it('sits on the last line with the team and when, after the ⋯ cell, so the top line keeps the ⋯ at its right end', () => {
    expect(phone.length).toBeLessThan(css.length);
    expect(orderOf('ty')).toBe(orderOf('tm'));
    expect(orderOf('ty')).toBeGreaterThan(orderOf('acts'));
    expect(orderOf('ty')).toBeGreaterThan(orderOf('ttl'));
  });

  it('the row\'s ⋯ menu closes on Escape and on a tap outside it; a tap in it or on another row\'s ⋯ keeps a menu open', async () => {
    const items = [item(1), item(2)] as unknown as BacklogItem[];
    const w = mount(BacklogList, { attachTo: document.body, props: {
      tab: 'live', items, shown: items, position: new Map([[1, 1], [2, 2]]), sort: { key: 'pos', desc: false }, openId: null, picked: new Set<number>(),
      pickedCount: 0, allPicked: false, canDrag: true, busy: false, loaded: true, error: null, phone: true, saveType: async () => true } });
    wrappers.push(w);
    const menus = () => w.findAll('[data-test=backlog-row-menu-list]').length;
    const down = (el: Element) => el.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    const [first, second] = w.findAll('[data-test=backlog-row-menu]');
    await first.trigger('click');
    expect(menus()).toBe(1);
    down(w.get('[data-test=backlog-row-menu-list]').element);
    await flushPromises();
    expect(menus(), 'a tap inside the menu').toBe(1);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await flushPromises();
    expect(menus(), 'Escape').toBe(0);
    await first.trigger('click');
    down(w.findAll('[data-test=backlog-row] td.ttl')[0].element);
    await flushPromises();
    expect(menus(), 'a tap on the row outside the menu').toBe(0);
    await first.trigger('click');
    down(second.element);
    await second.trigger('click');
    expect(menus(), "another row's ⋯").toBe(1);
    expect(w.findAll('[data-test=backlog-row]')[1].find('[data-test=backlog-row-menu-list]').exists()).toBe(true);
  });

  it('keeps its place before Status on the desktop (no order outside the phone block)', () => {
    const desktop = css.slice(0, css.indexOf('@media (max-width: 759.98px) {'));
    expect(desktop).not.toMatch(/td\.ty[^{]*\{[^}]*order/);
  });
});
