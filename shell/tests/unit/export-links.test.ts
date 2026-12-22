// @vitest-environment happy-dom
// The export dialog's descriptions of a team's Connections and integrations (teams.exportLinks): read per team when the
// person asks, shown as plain text, and never in the way of the export. A scripted fake core.
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import type { LinkEntry, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

const entry = (over: Partial<LinkEntry> = {}): LinkEntry => ({
  key: 'api:3', type: 'api', name: 'Billing', service: 'https://api.example.com/v1', account: 'ann@example.com',
  fields: [{ key: 'token', label: 'API token', secret: true }], scopes: ['read'], connection: 'Billing login',
  neededBy: ['the team'], note: 'Get the key under Account > API', hidden: ['args'], rules: ['list_*', 'get_*'], ...over,
});
const TEAMS = [{ id: 'tm1', name: 'Alpha' }, { id: 'tm2', name: 'Beta' }] as TeamSummary[];

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); document.body.innerHTML = ''; });

async function open(links: (teamId: string) => unknown, teams = TEAMS.slice(0, 1), selected = ['tm1']) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params: any) => {
      calls.push({ method, params });
      if (method === 'teams.exportLinks') return links(params.teamId);
      if (method === 'teams.exportStart') return { opId: 'op', path: params.path };
      throw new Error(`no ${method}`);
    },
    onEvent: () => () => {}, pickFolder: async () => 'C:\\out', pickSaveFile: async () => 'C:\\out\\a.yawble-team',
  } as unknown as YawbleApi;
  const w = mount(ExportTeamDialog, { props: { teams, selected, api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  const toggle = async (id = 'tm1') => { await w.get(`[data-test=export-links-toggle-${id}]`).trigger('click'); await flushPromises(); };
  return { w, toggle, asked: () => calls.filter((c) => c.method === 'teams.exportLinks').map((c) => c.params), starts: () => calls.filter((c) => c.method === 'teams.exportStart') };
}
const startDisabled = (w: VueWrapper) => (w.get('[data-test=export-start]').element as HTMLButtonElement).disabled;

describe('Export team: the descriptions of Connections and integrations', () => {
  it('says that the file describes them without sign-ins, and reads nothing until asked', async () => {
    const { w, asked } = await open(() => ({ links: [entry()] }));
    expect(w.get('[data-test=export-links]').text()).toContain('The descriptions hold no sign-ins.');
    expect(asked()).toEqual([]);
    expect(w.find('[data-test=export-links-entry]').exists()).toBe(false);
  });

  it('shows everything the file would say about each one; closing hides it and opening again reads again', async () => {
    const { w, toggle, asked } = await open(() => ({ links: [entry(), entry({ key: 'cli:1', type: 'cli', name: 'gh', service: '', account: null, connection: null, fields: [], scopes: [], rules: [], hidden: [], note: '', neededBy: [] })] }));
    const button = w.get('[data-test=export-links-toggle-tm1]');
    expect(button.attributes('aria-expanded')).toBe('false');
    await toggle();
    expect(asked()).toEqual([{ teamId: 'tm1' }]);
    expect(button.attributes('aria-expanded')).toBe('true');
    expect(w.find(`[id="${button.attributes('aria-controls')}"]`).exists()).toBe(true);
    const [api, cli] = w.findAll('[data-test=export-links-entry]').map((e) => e.text());
    for (const part of ['API: Billing', 'https://api.example.com/v1', 'ann@example.com', 'Billing login', 'the team', 'Get the key under Account > API', 'Left out of the file as a possible secret: the arguments', 'API token', 'Scopes: read', 'without asking: list_*, get_*']) expect(api).toContain(part);
    expect(cli).toBe('CLI: ghService: not known');
    await toggle();
    expect(w.find('[data-test=export-links-entry]').exists()).toBe(false);
    await toggle();
    expect(asked()).toHaveLength(2);
  });

  it('several teams: one button per ticked team, each reading its own', async () => {
    const { w, toggle, asked } = await open((id) => ({ links: id === 'tm2' ? [entry({ name: 'Beta mail' })] : [] }), TEAMS, ['tm2']);
    expect(w.find('[data-test=export-links-toggle-tm1]').exists()).toBe(false);
    await toggle('tm2');
    expect(w.get('[data-test=export-links-tm2]').text()).toContain('Beta mail');
    await w.get('[data-test=export-team-tm1]').setValue(true);
    await toggle('tm1');
    expect(w.get('[data-test=export-links-tm1]').text()).toBe('The team uses no Connections or integrations.');
    expect(asked()).toEqual([{ teamId: 'tm2' }, { teamId: 'tm1' }]);
    await w.get('[data-test=export-team-tm1]').setValue(false);
    await w.get('[data-test=export-team-tm2]').setValue(false);
    expect(w.find('[data-test=export-links]').exists()).toBe(false);
  });

  it('a read that fails says so, can be tried again, and does not block the export', async () => {
    let fail = true;
    const { w, toggle, starts } = await open(() => { if (fail) throw new Error('The core is busy.'); return { links: [entry()] }; });
    await toggle();
    expect(w.get('[data-test=export-links-failure]').text()).toContain('You can still export the team. The descriptions could not be read: The core is busy.');
    expect(startDisabled(w)).toBe(false);
    fail = false;
    await w.get('[data-test=export-links-again]').trigger('click');
    await flushPromises();
    expect(w.findAll('[data-test=export-links-entry]')).toHaveLength(1);
    fail = true;
    await toggle();
    await toggle();
    await w.get('[data-test=export-start]').trigger('click');
    await flushPromises();
    expect(starts()).toHaveLength(1);
  });

  it('a read still running does not block the export, and its late answer is dropped once closed', async () => {
    let answer: ((v: unknown) => void) | null = null;
    const { w, toggle } = await open(() => new Promise((r) => { answer = r; }));
    await toggle();
    expect(startDisabled(w)).toBe(false);
    await toggle();
    answer!({ links: [entry()] });
    await flushPromises();
    await toggle();
    expect(w.find('[data-test=export-links-entry]').exists()).toBe(false);
    expect(w.get('[data-test=export-links-tm1]').text()).toContain('Reading the descriptions…');
  });

  it('what the descriptions say is plain text: no element and no link comes from it', async () => {
    const evil = '<a href="javascript:alert(1)">x</a><img src=x>';
    const { w, toggle } = await open(() => ({ links: [entry({ name: evil, service: evil, note: evil, account: evil, connection: evil, neededBy: [evil], scopes: [evil], rules: [evil], hidden: [evil], fields: [{ key: 'k', label: evil, secret: false }] })] }));
    await toggle();
    const row = w.get('[data-test=export-links-entry]');
    expect(row.text()).toContain(evil);
    expect(row.find('a, img').exists()).toBe(false);
  });
});
