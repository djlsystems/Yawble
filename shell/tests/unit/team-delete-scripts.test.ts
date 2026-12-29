// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import TeamDeletedNotice from '../../src/renderer/src/components/TeamDeletedNotice.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import { deletedTeam } from '../../src/renderer/src/teamDelete';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { scopedCss } from './scoped-css';

// Deleting a team, from its card (active or archived) and from its Settings: both name the scripts only it uses, delete
// them too when the box is ticked, and what the core answers is still shown when the card or the dialog is gone.
const UID = 'alpha-uid';
const team = (over: Partial<TeamSummary> = {}) =>
  ({ id: UID, uid: UID, name: 'Alpha', repoPath: null, members: 1, running: 0, queued: 0, paused: false, archived: false, ...over }) as TeamSummary;
const use = (teamId: string) => ({ teamId, team: teamId });
const scripts = [
  { id: 4, key: 'sorter', name: 'Sorter', teams: [use(UID)] },
  { id: 5, key: 'shared', name: 'Shared', teams: [use(UID), use('ops-uid')] },
  { id: 6, key: 'watcher', name: 'Watcher', teams: [use(UID)] },
];
const DONE = { deleted: 'Alpha', left: [], scriptsDeleted: [], scriptsKept: [] };

interface Fake { list?: () => unknown; remove?: () => unknown }
function fake(f: Fake = {}) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (method === 'scripts.list') return f.list ? f.list() : scripts;
      if (method === 'teams.delete') return f.remove ? f.remove() : DONE;
      if (method === 'teams.quiet') return { quiet: true, working: [] };
      if (method === 'bus.deliverables' || method === 'teams.agents') return [];
      throw new Error('not in this test');
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, of: (method: string) => calls.filter((c) => c.method === method).map((c) => c.params) };
}
const pending = () => {
  let settle!: { resolve: (v: unknown) => void; reject: (e: Error) => void };
  const promise = new Promise((resolve, reject) => { settle = { resolve, reject }; });
  return { promise, ...settle };
};

let wrappers: VueWrapper[] = [];
const keep = <T extends VueWrapper>(w: T): T => { wrappers.push(w); return w; };
beforeEach(() => { localStorage.clear(); deletedTeam.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; });

/** One of the places a team is deleted from, opened at its question. */
interface Place { w: VueWrapper; yes: string; reopen: () => Promise<void> }
async function card(api: YawbleApi, archived = false): Promise<Place> {
  const w = keep(mount(TeamsList, { props: { teams: archived ? [] : [team()], archived: archived ? [team({ archived: true })] : [], api, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body }));
  await flushPromises();
  if (archived) await w.get('[data-test=show-archived]').trigger('click');
  const open = async () => { await w.get('[data-test=card-delete]').trigger('click'); await flushPromises(); };
  await open();
  return { w, yes: '[data-test=card-delete-yes]', reopen: async () => { await w.get('[data-test=card-delete-no]').trigger('click'); await open(); } };
}
async function settings(api: YawbleApi): Promise<Place> {
  const w = keep(mount(TeamManageDialog, { props: { team: team(), api }, attachTo: document.body }));
  await flushPromises();
  const open = async () => { await w.get('[data-test=manage-tab-delete]').trigger('click'); await flushPromises(); };
  await open();
  return { w, yes: '[data-test=team-delete]', reopen: async () => { await w.get('[data-test=manage-tab-general]').trigger('click'); await open(); } };
}
const box = (w: VueWrapper) => w.get('[data-test=team-delete-scripts-too]');
const ticked = (w: VueWrapper) => (box(w).element as HTMLInputElement).checked;

const places: [string, (api: YawbleApi) => Promise<Place>][] = [
  ["an active team's card", (api) => card(api)],
  ["an archived team's card", (api) => card(api, true)],
  ["the team's Settings", settings],
];
for (const [name, open] of places) {
  describe(`Delete from ${name}`, () => {
    it('names the scripts only this team uses, says they stay as Unassigned, and leaves out one another team uses', async () => {
      const f = fake();
      const { w } = await open(f.api);
      expect(f.of('scripts.list')).toEqual([{ teamId: UID }]);
      expect(w.findAll('[data-test=team-delete-script]').map((s) => s.text())).toEqual(['Sorter', 'Watcher']);
      expect(w.get('[data-test=team-delete-scripts]').text()).toContain('Only this team uses these scripts. They stay on the Scripts page as Unassigned, unless you tick the box.');
      expect(ticked(w)).toBe(false);
    });

    it('unticked: the scripts are not in the call at all', async () => {
      const f = fake();
      const { w, yes } = await open(f.api);
      await w.get(yes).trigger('click');
      await flushPromises();
      expect(f.of('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha' }]);
      expect(deletedTeam.value).toBeNull(); // nothing more to tell
    });

    it('ticked: the ids shown go with the call', async () => {
      const f = fake();
      const { w, yes } = await open(f.api);
      await box(w).setValue(true);
      await w.get(yes).trigger('click');
      await flushPromises();
      expect(f.of('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha', deleteScripts: [4, 6] }]);
    });

    it('the box is unticked again each time it opens, and unticking it leaves the scripts out', async () => {
      const f = fake();
      const { w, yes, reopen } = await open(f.api);
      await box(w).setValue(true);
      await reopen();
      expect(ticked(w)).toBe(false);
      await box(w).setValue(true);
      await box(w).setValue(false);
      await w.get(yes).trigger('click');
      await flushPromises();
      expect(f.of('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha' }]);
    });

    it('with no script of its own, neither the text nor the box shows', async () => {
      const { w } = await open(fake({ list: () => [scripts[1]] }).api);
      expect(w.find('[data-test=team-delete-scripts]').exists()).toBe(false);
      expect(w.find('[data-test=team-delete-scripts-too]').exists()).toBe(false);
      expect(w.find('[data-test=team-delete-scripts-error]').exists()).toBe(false);
    });

    it('while the scripts load it says so, and the team can be deleted with no script', async () => {
      const f = fake({ list: () => pending().promise });
      const { w, yes } = await open(f.api);
      expect(w.text()).toContain('Looking for scripts only this team uses');
      expect(w.text()).toContain('its scripts then stay on the Scripts page');
      expect(w.find('[data-test=team-delete-scripts-too]').exists()).toBe(false);
      await w.get(yes).trigger('click');
      await flushPromises();
      expect(f.of('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha' }]);
    });

    it('scripts that cannot be read are said, and the team can still be deleted', async () => {
      const f = fake({ list: () => { throw new Error('the store is locked.'); } });
      const { w, yes } = await open(f.api);
      expect(w.get('[data-test=team-delete-scripts-error]').text()).toBe("The team's scripts could not be read: the store is locked. You can still delete the team; its scripts stay on the Scripts page.");
      await w.get(yes).trigger('click');
      await flushPromises();
      expect(f.of('teams.delete')).toEqual([{ teamId: UID, confirm: 'Alpha' }]);
    });

    it('what stayed is told with its reason after the place is gone, and only what the core deleted counts as deleted', async () => {
      const notice = keep(mount(TeamDeletedNotice, { attachTo: document.body }));
      // Two asked for: one stayed, and one is in neither list (its script was gone already), so nothing is said of it.
      const f = fake({ remove: () => ({ ...DONE, scriptsKept: [{ name: 'Sorter', why: 'it is enabled on Ops, QA' }] }) });
      const { w, yes } = await open(f.api);
      await box(w).setValue(true);
      await w.get(yes).trigger('click');
      await flushPromises();
      w.unmount();
      wrappers = wrappers.filter((x) => x !== w);
      await flushPromises();
      expect(notice.findAll('[data-test=team-deleted-kept] li').map((l) => l.text())).toEqual(['Sorter: it is enabled on Ops, QA']);
      expect(notice.find('[data-test=team-deleted-scripts]').exists()).toBe(false);
      expect(notice.text()).not.toContain('Watcher');
    });
  });
}

describe("the card's Delete dialog", () => {
  const dialog = (w: VueWrapper) => w.find('[data-test=team-delete-dialog]');
  const escape = () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }));

  it('has the team in its title, Delete and Cancel under it, and the focus on Cancel; each way to close it deletes nothing', async () => {
    const f = fake();
    const { w } = await card(f.api);
    expect(w.get('[role=dialog]').attributes('aria-label')).toBe('Delete Alpha?');
    expect(w.get('[data-test=card-delete-yes]').text()).toBe('Delete');
    expect(document.activeElement).toBe(w.get('[data-test=card-delete-no]').element);
    const ways: (() => unknown)[] = [
      escape,
      () => w.get('[data-test=card-delete-no]').trigger('click'),
      () => w.get('[data-test=modal-close]').trigger('click'),
      () => w.get('[data-test=modal-backdrop]').trigger('mousedown'),
    ];
    for (const way of ways) {
      await way();
      await flushPromises();
      expect(dialog(w).exists()).toBe(false);
      await w.get('[data-test=card-delete]').trigger('click');
      await flushPromises();
    }
    expect(f.of('teams.delete')).toEqual([]);
  });

  it('nothing closes it while the delete runs; a refusal after Escape is shown in it, and it can be tried again', async () => {
    const run = pending();
    const f = fake({ remove: () => run.promise });
    const { w } = await card(f.api);
    await box(w).setValue(true);
    await w.get('[data-test=card-delete-yes]').trigger('click');
    escape();
    await w.get('[data-test=modal-close]').trigger('click');
    await w.get('[data-test=modal-backdrop]').trigger('mousedown');
    await w.get('[data-test=card-delete-no]').trigger('click');
    await flushPromises();
    expect(dialog(w).exists()).toBe(true);
    for (const t of ['card-delete-yes', 'card-delete-no', 'team-delete-scripts-too']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
    run.reject(new Error('Alpha is not quiet: Ada is running'));
    await flushPromises();
    expect(w.get('[data-test=card-delete-error]').text()).toContain('Alpha is not quiet: Ada is running');
    expect(ticked(w)).toBe(true); // as the person left it
    expect(w.get('[data-test=card-delete-yes]').attributes('disabled')).toBeUndefined();
    expect(deletedTeam.value).toBeNull();
    escape();
    await flushPromises();
    expect(dialog(w).exists()).toBe(false);
  });

  it('closes and reads the list again once the team is deleted', async () => {
    let read = 0;
    const w = keep(mount(TeamsList, { props: { teams: [team()], archived: [], api: fake().api, pollMs: 60_000, refresh: async () => { read++; } }, attachTo: document.body }));
    await w.get('[data-test=card-delete]').trigger('click');
    await w.get('[data-test=card-delete-yes]').trigger('click');
    await flushPromises();
    expect(dialog(w).exists()).toBe(false);
    expect(read).toBe(1);
  });
});

describe('what a team delete left to tell', () => {
  const told = { team: 'Alpha', scripts: [], kept: [], left: [], notAnswered: false };

  it('says the scripts deleted and what could not be removed, of the team or of a script', async () => {
    const w = keep(mount(TeamDeletedNotice, { attachTo: document.body }));
    expect(w.find('[data-test=team-deleted-notice]').exists()).toBe(false);
    deletedTeam.value = { ...told, scripts: ['Sorter', 'Watcher'], left: ['C:\\data\\scripts\\sorter: in use'] };
    await flushPromises();
    expect(w.get('[role=dialog]').attributes('aria-label')).toBe('Alpha was deleted');
    expect(w.get('[data-test=team-deleted-scripts]').text()).toBe('2 scripts were deleted with it: Sorter, Watcher.');
    expect(w.text()).toContain('Some files could not be removed:');
    expect(w.get('[data-test=team-deleted-left]').text()).toBe('C:\\data\\scripts\\sorter: in use');
    expect(w.find('[data-test=team-deleted-kept]').exists()).toBe(false);
    await w.get('[data-test=team-deleted-close]').trigger('click');
    expect(w.find('[data-test=team-deleted-notice]').exists()).toBe(false);
  });

  it('an older core that answers nothing about the scripts: they are said to be still there', async () => {
    const notice = keep(mount(TeamDeletedNotice, { attachTo: document.body }));
    const { w } = await card(fake({ remove: () => ({ deleted: 'Alpha', left: [] }) }).api);
    await box(w).setValue(true);
    await w.get('[data-test=card-delete-yes]').trigger('click');
    await flushPromises();
    expect(notice.get('[data-test=team-deleted-not-answered]').text()).toContain('Its scripts were not deleted');
  });
});

it("a phone gives the box's label a 44 px target", async () => {
  const css = scopedCss('TeamDeleteWhat.vue');
  const { w } = await card(fake().api);
  expect(css(w.get('.too').element, 'min-height', true)).toBe('44px');
});
