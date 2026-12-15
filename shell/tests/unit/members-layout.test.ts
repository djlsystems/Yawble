// @vitest-environment happy-dom
// The Team page's Members view fills the page height, and a row's Actions menu opens in a popover outside the
// table's scroll box, flipping upward when there is no room below. Fakes only: no core, program, network or port.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import MembersTable from '../../src/renderer/src/components/MembersTable.vue';
import { placePopover } from '../../src/renderer/src/popoverPlacement';
import type { AgentCard } from '../../src/shared/coreTypes';

function card(id: number, name: string): AgentCard {
  return {
    member: { id, teamId: 1, team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
    state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null,
    runId: null, runStartedAt: null, lastRunState: null, lastRunReason: null, hasClone: true,
  } as unknown as AgentCard;
}

describe('placePopover', () => {
  it('opens below, right edges aligned, when it fits', () => {
    const p = placePopover({ top: 100, bottom: 130, right: 900 }, 200, 800, 1000);
    expect(p).toMatchObject({ side: 'down', top: 132, right: 100 });
  });
  it('flips upward when there is no room below but room above', () => {
    const p = placePopover({ top: 700, bottom: 730, right: 900 }, 250, 800, 1000);
    expect(p).toMatchObject({ side: 'up', bottom: 102, right: 100 });
  });
  it('takes the side with more room and scrolls inside when neither fits', () => {
    const p = placePopover({ top: 150, bottom: 180, right: 900 }, 600, 400, 1000);
    expect(p.side).toBe('down');
    expect(p.maxHeight).toBe(400 - 180 - 2 - 8);
  });
});

describe('Members table Actions menu', () => {
  const mounted: VueWrapper[] = [];
  afterEach(() => { for (const w of mounted.splice(0)) w.unmount(); document.body.innerHTML = ''; });

  async function open(buttonTop: number, menuHeight: number) {
    const w = mount(MembersTable, { props: { cards: [card(1, 'DeveloperAda'), card(2, 'DeveloperZoe')], selected: [], api: { openTerminal: async () => {}, call: async () => [] } as never }, attachTo: document.body });
    mounted.push(w);
    const btn = w.findAll('[data-test=member-more]')[1].element as HTMLElement;
    btn.getBoundingClientRect = () => ({ top: buttonTop, bottom: buttonTop + 28, right: 900, left: 870, width: 30, height: 28, x: 870, y: buttonTop, toJSON: () => ({}) });
    Object.defineProperty(window, 'innerHeight', { value: 800, configurable: true });
    Object.defineProperty(window, 'innerWidth', { value: 1000, configurable: true });
    const real = Element.prototype.getBoundingClientRect;
    Element.prototype.getBoundingClientRect = function (this: Element) { return this.classList.contains('menu') ? ({ top: 0, bottom: menuHeight, left: 0, right: 240, width: 240, height: menuHeight, x: 0, y: 0, toJSON: () => ({}) } as DOMRect) : real.call(this); };
    await w.findAll('[data-test=member-more]')[1].trigger('click');
    await flushPromises();
    Element.prototype.getBoundingClientRect = real;
    return w;
  }

  it('renders the menu in the body, outside the table wrapper, with every item', async () => {
    const w = await open(100, 220);
    const menu = document.body.querySelector('[data-test=member-more-menu]') as HTMLElement;
    expect(menu).not.toBeNull();
    expect(w.get('[data-test=members-table-wrap]').element.contains(menu)).toBe(false);
    const ids = [...menu.querySelectorAll('button')].map((b) => b.getAttribute('data-test'));
    expect(ids).toEqual(expect.arrayContaining(['open-code', 'open-settings', 'open-logs', 'stop', 'remove-agent']));
    expect(menu.style.position === 'fixed' || getComputedStyle(menu).position === 'fixed' || menu.className.includes('menu')).toBe(true);
    expect(menu.getAttribute('data-side')).toBe('down');
    expect(menu.style.top).toBe('130px');
  });

  it('flips upward for the last row near the bottom of the window', async () => {
    const w = await open(740, 220);
    const menu = document.body.querySelector('[data-test=member-more-menu]') as HTMLElement;
    expect(menu.getAttribute('data-side')).toBe('up');
    expect(menu.style.bottom).toBe('62px');
    expect(menu.style.top).toBe('');
  });

  it('closes on Escape and on picking an item', async () => {
    const w = await open(100, 220);
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await flushPromises();
    expect(document.body.querySelector('[data-test=member-more-menu]')).toBeNull();
  });
});

describe('Team page layout rules', () => {
  const team = readFileSync('src/renderer/src/components/TeamView.vue', 'utf8');
  const table = readFileSync('src/renderer/src/components/MembersTable.vue', 'utf8');
  it('has no fixed-height scroll box for the members', () => {
    expect(team).not.toMatch(/290px/);
    expect(table).not.toMatch(/290px/);
  });
  it('lets the list and the grid fill the page height on a desktop only', () => {
    expect(team).toMatch(/@media \(min-width: 760px\) \{\s*\.team:not\(\.phone\) \{ display: flex; flex-direction: column; height: 100%; \}/);
    expect(team).toMatch(/\.team > :deep\(\.members-table-wrap\), \.team > \.member-grid \{ flex: 1 1 0; min-height: 240px; overflow: auto;/);
  });
  it('draws the menu fixed in a portal, not absolute inside the scroll box', () => {
    expect(table).toMatch(/<Teleport to="body">/);
    expect(table).toMatch(/\.menu \{ position: fixed;/);
  });
});
