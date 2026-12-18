// @vitest-environment happy-dom
// A team page's members are equal tiles in a wrapping grid, like the Teams list; the width and height
// handles in the gaps resize every tile at once and the size is kept (memberTileSize.ts, this viewer's storage). The
// New member is a header button: it opens the New member dialog (Job and first name, CLI, Add). The grid has no
// New member tile. On a phone: one full-width tile per row, as tall as its content, no handles.
// A fake api and a fake matchMedia only: no core, program, network or port.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import {
  MEMBER_TILE_DEFAULT, MEMBER_TILE_MAX_W, MEMBER_TILE_MIN_H, MEMBER_TILE_MIN_W, memberTileSize, reloadMemberTileSize, resetMemberTileSize, setMemberTileSize,
} from '../../src/renderer/src/memberTileSize';
import { reloadMembersSort } from '../../src/renderer/src/membersSort';
import { reloadMembersViewMode } from '../../src/renderer/src/membersViewMode';
import { tileSize } from '../../src/renderer/src/teamTileSize';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { PHONE_BREAKPOINT, PHONE_QUERY } from '../../src/renderer/src/phone';
import type { AgentCard, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

let width = 1280;
beforeEach(() => {
  width = 1280;
  Object.defineProperty(window, 'matchMedia', {
    configurable: true, writable: true,
    value: (query: string) => ({
      get matches() { return query === PHONE_QUERY ? width < PHONE_BREAKPOINT : false; },
      media: query, addEventListener: () => {}, removeEventListener: () => {},
    }),
  });
  try { localStorage.clear(); } catch { /* none */ }
  reloadMembersViewMode();
  reloadMembersSort();
  resetMemberTileSize();
  applyRemoteAccess('full');
});
let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; applyRemoteAccess('full'); });

const team = { id: 'tm1', name: 'payments', repoPath: null, members: 2, running: 0, queued: 0 } as TeamSummary;
const mk = (id: number, name: string): AgentCard => ({
  member: { id, teamId: 'tm1', team: 'payments', name, role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' },
  state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: 'hello', runId: null,
  runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
}) as AgentCard;

function fakeApi(opts: { refuse?: string; hold?: Promise<void> } = {}) {
  const cards = [mk(7, 'DeveloperMarlo'), mk(8, 'TesterWren'), mk(9, 'Manager')];
  const adds: unknown[] = [];
  const api = {
    getInfo: async () => ({ hostChecks: [] }), getAvailableBackends: async () => [],
    call: async (method: string, params: any) => {
      if (method === 'teams.agents') return [...cards];
      if (method === 'members.add') {
        adds.push(params);
        if (opts.hold) await opts.hold;
        if (opts.refuse) throw new Error(opts.refuse);
        cards.push(mk(10 + adds.length, String(params.name).replace(/\s+/g, '')));
        return { ok: true };
      }
      return [];
    },
    onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, adds };
}
async function page(api = fakeApi().api) {
  const w = mount(TeamView, { props: { team, api, pollMs: 60_000 }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const cells = (w: VueWrapper) => w.findAll('[data-test=member-grid] > .member-cell');
const down = (h: any, x = 0, y = 0) => h.trigger('pointerdown', { clientX: x, clientY: y, pointerId: 1, button: 0 });
const move = (x: number, y: number) => window.dispatchEvent(new PointerEvent('pointermove', { clientX: x, clientY: y, pointerId: 1 }));
const up = () => window.dispatchEvent(new PointerEvent('pointerup', { pointerId: 1 }));

describe('team page: the member tiles grid (desktop)', () => {
  it('puts every member in one grid with the shared size, and no New member tile', async () => {
    const w = await page();
    const grid = w.get('[data-test=member-grid]');
    expect(grid.attributes('style')).toContain(`--tile-w: ${MEMBER_TILE_DEFAULT.w}px`);
    expect(grid.attributes('style')).toContain(`--tile-h: ${MEMBER_TILE_DEFAULT.h}px`);
    const c = cells(w);
    expect(c).toHaveLength(3);
    expect(c.map((x) => x.get('section.pane').attributes('data-test'))).toEqual(['agent-DeveloperMarlo', 'agent-TesterWren', 'agent-Manager']);
    expect(w.find('[data-test=member-card-new-tile]').exists()).toBe(false);
    expect(w.get('[data-test=member-card-new]').text()).toContain('New member');
    // Every member tile has its width and height handle; no old gap handle, no corner grip.
    for (const x of c) {
      expect(x.findAll('[data-test=member-tile-handle-w]')).toHaveLength(1);
      expect(x.findAll('[data-test=member-tile-handle-h]')).toHaveLength(1);
    }
    expect(w.find('[data-test=member-handle-h]').exists()).toBe(false);
    expect(w.find('[data-test=member-tile-grip]').exists()).toBe(false);
    expect(w.get('[data-test=member-tile-handle-w]').attributes('aria-label')).toBe('Resize all member tiles: width');
    // No add row under the grid, and no form until the header's New member button opens its dialog.
    expect(w.find('.add.row').exists()).toBe(false);
    expect(w.find('[data-test=add-agent-name]').exists()).toBe(false);
  });

  it('defaults to two members per row at a 1280 px window', () => {
    const content = 1280 - 268 - 2 * 24 - 15; // sidebar, the page's padding, a scrollbar
    const perRow = (w: number) => Math.floor((content + 14) / (w + 14));
    expect(perRow(MEMBER_TILE_DEFAULT.w)).toBe(2);
    expect(perRow(MEMBER_TILE_DEFAULT.w)).toBe(Math.floor((1280 - 56 - 48 - 15 + 14) / (MEMBER_TILE_DEFAULT.w + 14))); // the sidebar folded too
  });

  it('the width handle resizes every tile live, keeps it on release, and clamps; the Teams list size is untouched', async () => {
    const teams = { ...tileSize.value };
    const w = await page();
    const grid = w.get('[data-test=member-grid]');
    await down(cells(w)[1]!.get('[data-test=member-tile-handle-w]'), 100, 0);
    move(160, 0);
    await w.vm.$nextTick();
    expect(grid.attributes('style')).toContain(`--tile-w: ${MEMBER_TILE_DEFAULT.w + 60}px`);
    expect(localStorage.getItem('yawble.memberTiles')).toBeNull();
    up();
    expect(JSON.parse(localStorage.getItem('yawble.memberTiles')!)).toEqual({ w: MEMBER_TILE_DEFAULT.w + 60, h: MEMBER_TILE_DEFAULT.h });
    await down(cells(w)[2]!.get('[data-test=member-tile-handle-w]'), 0, 0);
    move(-5000, 0);
    up();
    await w.vm.$nextTick();
    expect(memberTileSize.value.w).toBe(MEMBER_TILE_MIN_W);
    await down(cells(w)[0]!.get('[data-test=member-tile-handle-w]'), 0, 0);
    move(5000, 0);
    up();
    expect(memberTileSize.value.w).toBe(MEMBER_TILE_MAX_W);
    expect(tileSize.value).toEqual(teams);
    expect(localStorage.getItem('yawble.teamTiles')).toBeNull();
  });

  it('the height handle resizes every tile, keeps it, and the size survives a fresh start of the page', async () => {
    const w = await page();
    await down(cells(w)[0]!.get('[data-test=member-tile-handle-h]'), 0, 300);
    move(0, 380);
    up();
    await w.vm.$nextTick();
    expect(w.get('[data-test=member-grid]').attributes('style')).toContain(`--tile-h: ${MEMBER_TILE_DEFAULT.h + 80}px`);
    w.unmount();
    wrappers = [];
    memberTileSize.value = { ...MEMBER_TILE_DEFAULT };
    reloadMemberTileSize();
    const again = await page();
    expect(again.get('[data-test=member-grid]').attributes('style')).toContain(`--tile-h: ${MEMBER_TILE_DEFAULT.h + 80}px`);
    // Keyboard: arrows on the handles, 16 px a step; up/down only on the height handle.
    const h = again.get('[data-test=member-tile-handle-h]');
    await h.trigger('keydown', { key: 'ArrowDown' });
    expect(memberTileSize.value.h).toBe(MEMBER_TILE_DEFAULT.h + 96);
    await h.trigger('keydown', { key: 'ArrowRight' });
    expect(memberTileSize.value.w).toBe(MEMBER_TILE_DEFAULT.w);
    await again.get('[data-test=member-tile-handle-w]').trigger('keydown', { key: 'ArrowLeft' });
    expect(memberTileSize.value.w).toBe(MEMBER_TILE_DEFAULT.w - 16);
    // Double-click goes back to the default and forgets the saved size.
    await h.trigger('dblclick');
    expect(memberTileSize.value).toEqual(MEMBER_TILE_DEFAULT);
    expect(localStorage.getItem('yawble.memberTiles')).toBeNull();
  });

  it('a stored size is clamped when read, and junk falls back to the default', () => {
    localStorage.setItem('yawble.memberTiles', JSON.stringify({ w: 10, h: 10 }));
    reloadMemberTileSize();
    expect(memberTileSize.value).toEqual({ w: MEMBER_TILE_MIN_W, h: MEMBER_TILE_MIN_H });
    localStorage.setItem('yawble.memberTiles', '{nope');
    reloadMemberTileSize();
    expect(memberTileSize.value).toEqual(MEMBER_TILE_DEFAULT);
    setMemberTileSize({ w: 333.4, h: 444.6 });
    expect(memberTileSize.value).toEqual({ w: 333, h: 445 });
  });
});

describe('team page: the New member button', () => {
  it('opens the New member dialog; Add adds the member with the CLI chosen and closes the dialog', async () => {
    const { api, adds } = fakeApi();
    const w = await page(api);
    const dialog = () => w.get('[role=dialog]');
    expect(w.find('[data-test=member-card-new-tile]').exists()).toBe(false);
    expect(w.get('[data-test=member-card-new]').text()).toContain('New member');
    await w.get('[data-test=member-card-new]').trigger('click');
    await flushPromises();
    // A dialog, not a form in the grid: the header button stays, and the grid holds no field.
    expect(w.find('[data-test=member-card-new]').exists()).toBe(true);
    expect(w.find('[data-test=member-grid] [data-test=add-agent-form]').exists()).toBe(false);
    expect(dialog().attributes('aria-label')).toBe('New member · payments');
    expect(dialog().find('[data-test=add-agent-form]').exists()).toBe(true);
    const name = dialog().get('[data-test=add-agent-name]');
    expect(document.activeElement).toBe(name.element);
    expect(dialog().text()).toContain('Job and first name');
    expect(dialog().text()).toContain('CLI');
    expect(dialog().find('[data-test=add-agent-cli]').exists()).toBe(true);
    // Today's validation: no name, no Add.
    expect(dialog().get('[data-test=add-agent]').attributes('disabled')).toBeDefined();
    await name.setValue('   ');
    expect(dialog().get('[data-test=add-agent]').attributes('disabled')).toBeDefined();
    await name.setValue(' Developer Priya ');
    const cli = dialog().get('[data-test=add-agent-cli]');
    const other = [...(cli.element as HTMLSelectElement).options].map((o) => o.value).find((v) => v !== 'claude');
    if (other) await cli.setValue(other);
    await dialog().get('[data-test=add-agent]').trigger('click');
    await flushPromises();
    expect(adds).toEqual([{ teamId: 'tm1', name: 'Developer Priya', cli: other ?? 'claude' }]);
    expect(w.find('[data-test=agent-DeveloperPriya]').exists()).toBe(true);
    // The dialog closed; the new member is in the grid, and there is still no New member tile.
    expect(w.find('[role=dialog]').exists()).toBe(false);
    const c = cells(w);
    expect(c).toHaveLength(4);
    expect(c[3]!.find('[data-test=agent-DeveloperPriya]').exists()).toBe(true);
    expect(w.find('[data-test=member-card-new-tile]').exists()).toBe(false);
    // Reopened, the dialog is empty.
    await w.get('[data-test=member-card-new]').trigger('click');
    expect((dialog().get('[data-test=add-agent-name]').element as HTMLInputElement).value).toBe('');
  });

  it('Enter adds; while adding the button is busy; a refusal keeps the dialog open with what was typed and the error in it', async () => {
    let release!: () => void;
    const hold = new Promise<void>((r) => { release = r; });
    const { api, adds } = fakeApi({ refuse: 'A member named DeveloperPriya already exists.', hold });
    const w = await page(api);
    await w.get('[data-test=member-card-new]').trigger('click');
    await w.get('[data-test=add-agent-name]').setValue('Developer Priya');
    await w.get('[data-test=add-agent-form]').trigger('submit');
    await w.vm.$nextTick();
    expect(adds).toHaveLength(1);
    const add = w.get('[data-test=add-agent]');
    expect(add.attributes('aria-busy')).toBe('true');
    expect(add.attributes('disabled')).toBeDefined();
    expect(add.text()).toContain('Adding…');
    release();
    await flushPromises();
    // The error is in the dialog, which stays open; not on the page behind it.
    expect(w.get('[role=dialog] [data-test=add-agent-error]').text()).toContain('already exists');
    expect(w.find('[data-test=team-error]').exists()).toBe(false);
    expect((w.get('[data-test=add-agent-name]').element as HTMLInputElement).value).toBe('Developer Priya');
    expect(w.get('[data-test=add-agent]').attributes('disabled')).toBeUndefined();
  });

  it("a Yawble Agent hire refused because Yawble Cloud is not signed in shows the core's sentence as it is, in the dialog", async () => {
    const sentence = 'Sign in to Yawble Cloud in Settings → Agents → Yawble Agent to use Yawble Agent.';
    const { api } = fakeApi({ refuse: `Error invoking remote method 'core:call': CoreRpcError[unavailable]: ${sentence}` });
    const w = await page(api);
    await w.get('[data-test=member-card-new]').trigger('click');
    await w.get('[data-test=add-agent-name]').setValue('Developer Priya');
    await w.get('[data-test=add-agent-form]').trigger('submit');
    await flushPromises();
    expect(w.get('[role=dialog] [data-test=add-agent-error]').text()).toBe(sentence);
  });

  it('Cancel, Escape and the close button close the dialog without adding and drop what was typed', async () => {
    const { api, adds } = fakeApi();
    const w = await page(api);
    await w.get('[data-test=member-card-new]').trigger('click');
    await w.get('[data-test=add-agent-name]').setValue('Tester Kofi');
    await w.get('[data-test=add-agent-cancel]').trigger('click');
    expect(w.find('[data-test=add-agent-form]').exists()).toBe(false);
    await w.get('[data-test=member-card-new]').trigger('click');
    expect((w.get('[data-test=add-agent-name]').element as HTMLInputElement).value).toBe('');
    await w.get('[data-test=add-agent-name]').setValue('Tester Kofi');
    await w.get('[data-test=add-agent-form]').trigger('keydown', { key: 'Escape' });
    expect(w.find('[data-test=add-agent-form]').exists()).toBe(false);
    await w.get('[data-test=member-card-new]').trigger('click');
    await w.get('[data-test=modal-close]').trigger('click');
    expect(w.find('[data-test=add-agent-form]').exists()).toBe(false);
    expect(adds).toEqual([]);
  });

  it('a read-only (Visitor) remote viewer cannot open it: the existing rule for changes', async () => {
    applyRemoteAccess('read');
    const w = await page();
    expect(w.get('[data-test=member-card-new]').attributes('disabled')).toBeDefined();
  });
});

describe('team page: the member tiles on a phone', () => {
  it('one full-width tile per row, as tall as its content, no handles, and no New member tile', async () => {
    width = 375;
    const w = await page();
    const grid = w.get('[data-test=member-grid]');
    expect(grid.attributes('style') ?? '').not.toContain('--tile-w');
    expect(w.find('.tile-grip').exists()).toBe(false);
    const c = cells(w);
    expect(c).toHaveLength(3);
    expect(w.find('[data-test=member-card-new-tile]').exists()).toBe(false);
    for (const x of c.slice(0, 3)) expect((x.get('[data-test=member-pane-body]').element as HTMLElement).style.height).toBe('');
    // The New member dialog opens there too (a full-screen sheet).
    await w.get('[data-test=member-card-new]').trigger('click');
    expect(w.find('[role=dialog] [data-test=add-agent-name]').exists()).toBe(true);
  });
});
