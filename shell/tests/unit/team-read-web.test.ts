// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { ReadWebState, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { TEAM_READ_WEB, TEAM_READ_WEB_ADD_PASSTHROUGH, TEAM_READ_WEB_REMOVE_PASSTHROUGH, TEAM_READ_WEB_SITES } from '../../src/shared/coreTypes';
import TeamReadWeb from '../../src/renderer/src/components/TeamReadWeb.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { bytesText, readWebAllows, readWebGroupText, readReadWebGroup, readWebRiskLines } from '../../src/renderer/src/readWeb';

// Team settings > Network > Read the web (teams.readWeb, off by default). The fake answers as the core does
// (TeamRoutes.ReadWebJson): { on, passthrough, risks: { repository, variables, connections, any }, limits }, and refuses
// an on without confirm: true for a team whose runs hold something (confirm_needed), as BusEngine.TeamReadWebAsync does.
// Fakes only.

const limits = { methods: ['GET', 'HEAD'], maxUrlBytes: 2048, maxResponseBytes: 20 * 1024 * 1024, maxRunBytes: 200 * 1024 * 1024 };
const none = { repository: false, variables: [] as string[], connections: [] as string[], any: false };

function fakeCore(risks: ReadWebState['risks'] = none, opts: { sites?: { host: string; requests: number; bytes: number }[]; missing?: boolean } = {}) {
  const state: ReadWebState = { on: false, passthrough: [], risks, limits };
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, (p: any) => unknown> = {
    [TEAM_READ_WEB]: (p) => {
      if (opts.missing) throw new Error("no method named 'teams.readWeb'");
      if (p.on !== undefined) {
        if (p.on === true && !state.on && risks.any && p.confirm !== true) throw new Error('confirm_needed: Confirm to turn Read the web on.');
        state.on = p.on;
      }
      return structuredClone(state);
    },
    [TEAM_READ_WEB_SITES]: () => ({ sites: opts.sites ?? [] }),
    [TEAM_READ_WEB_ADD_PASSTHROUGH]: (p) => {
      const h = String(p.host).trim().toLowerCase().replace(/\.$/, '');
      if (!h || /[:/@\s]/.test(h)) throw new Error(`bad_host: '${p.host}' is not a host name`);
      if (!state.passthrough.includes(h)) state.passthrough.push(h);
      return structuredClone(state);
    },
    [TEAM_READ_WEB_REMOVE_PASSTHROUGH]: (p) => {
      state.passthrough = state.passthrough.filter((x) => x !== p.host);
      return structuredClone(state);
    },
  };
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, state };
}

async function mountIt(api: YawbleApi) {
  const w = mount(TeamReadWeb, { props: { teamId: 'tm4', api } });
  await flushPromises();
  return w;
}

const toggle = (w: Awaited<ReturnType<typeof mountIt>>) => w.get('[data-test=read-web-toggle]').element as HTMLInputElement;
async function switchTo(w: Awaited<ReturnType<typeof mountIt>>, on: boolean) {
  toggle(w).checked = on;
  await w.get('[data-test=read-web-toggle]').trigger('change');
  await flushPromises();
}
const sets = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === TEAM_READ_WEB && c.params.on !== undefined).map((c) => c.params);

describe('Team settings > Network: Read the web', () => {
  afterEach(() => applyRemoteAccess('full'));

  it('is off by default; turning it on first shows exactly what it allows, and nothing is sent until Turn on', async () => {
    const { api, calls, state } = fakeCore();
    const w = await mountIt(api);
    expect(calls[0]).toEqual({ method: TEAM_READ_WEB, params: { teamId: 'tm4' } });
    expect(toggle(w).checked).toBe(false);
    expect(w.get('[data-test=read-web-state]').text()).toContain('Off (the default)');
    expect(w.find('[data-test=read-web-confirm]').exists()).toBe(false);

    await switchTo(w, true);
    expect(sets(calls)).toEqual([]);
    const allows = w.findAll('[data-test=read-web-allows] li').map((l) => l.text());
    expect(allows).toEqual(readWebAllows(limits));
    const text = allows.join(' ');
    expect(text).toContain('GET and HEAD requests only');
    expect(text).toContain('Each request is logged');
    expect(text).toContain('is still refused and asks you');
    expect(text).toContain('Private, loopback and link-local addresses');
    expect(text).toContain('at most 2048 bytes, 20 MB per response, 200 MB per run');
    expect(text).toContain('.NET and PowerShell on Windows, .NET on macOS) are not given it');
    // A team with nothing to carry out: no data warning, no box to tick.
    expect(w.find('[data-test=read-web-warning]').exists()).toBe(false);

    await w.get('[data-test=read-web-turn-on]').trigger('click');
    await flushPromises();
    expect(sets(calls)).toEqual([{ teamId: 'tm4', on: true }]);
    expect(state.on).toBe(true);
    expect(toggle(w).checked).toBe(true);
    expect(w.find('[data-test=read-web-confirm]').exists()).toBe(false);

    // Off is at once, with no confirmation.
    await switchTo(w, false);
    expect(sets(calls).at(-1)).toEqual({ teamId: 'tm4', on: false });
    expect(state.on).toBe(false);
    w.unmount();
  });

  it('Cancel sends nothing and leaves it off', async () => {
    const { api, calls } = fakeCore();
    const w = await mountIt(api);
    await switchTo(w, true);
    await w.get('[data-test=read-web-cancel]').trigger('click');
    await flushPromises();
    expect(sets(calls)).toEqual([]);
    expect(toggle(w).checked).toBe(false);
    w.unmount();
  });

  const risky: [string, ReadWebState['risks'], string][] = [
    ['repository only', { repository: true, variables: [], connections: [], any: true }, 'a repository of yours (its code and history)'],
    ['secret (variable) only', { repository: false, variables: ['API_TOKEN'], connections: [], any: true }, 'a variable (Environment): API_TOKEN'],
    ['Connection only', { repository: false, variables: [], connections: ['GitHub token'], any: true }, 'a Connection reaching its work: GitHub token'],
  ];
  for (const [name, risks, line] of risky)
    it(`warns that a GET can carry data out, and needs the explicit confirmation: ${name}`, async () => {
      const { api, calls, state } = fakeCore(risks);
      const w = await mountIt(api);
      await switchTo(w, true);
      const warning = w.get('[data-test=read-web-warning]');
      expect(warning.text()).toContain('A GET can carry data out in its address');
      expect(w.findAll('[data-test=read-web-risks] li').map((l) => l.text())).toEqual([line]);
      const turnOn = w.get('[data-test=read-web-turn-on]').element as HTMLButtonElement;
      expect(turnOn.disabled).toBe(true);
      // Not ticked: Turn on does nothing.
      await w.get('[data-test=read-web-turn-on]').trigger('click');
      await flushPromises();
      expect(sets(calls)).toEqual([]);

      await w.get('[data-test=read-web-understood]').setValue(true);
      expect(turnOn.disabled).toBe(false);
      await w.get('[data-test=read-web-turn-on]').trigger('click');
      await flushPromises();
      expect(sets(calls)).toEqual([{ teamId: 'tm4', on: true, confirm: true }]);
      expect(state.on).toBe(true);
      w.unmount();
    });

  it('shows the core\'s refusal (confirm_needed) and reads the setting again', async () => {
    // The window thought the team held nothing; the core knows otherwise (a variable added meanwhile).
    const { api, calls, state } = fakeCore(none);
    const w = await mountIt(api);
    const real = api.call as unknown as (method: string, params?: unknown) => Promise<unknown>;
    (api as any).call = async (method: string, params?: any) => {
      if (method === TEAM_READ_WEB && params.on === true) { calls.push({ method, params }); throw new Error('confirm_needed: Confirm to turn Read the web on.'); }
      return real(method, params);
    };
    await switchTo(w, true);
    await w.get('[data-test=read-web-turn-on]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=read-web-error]').text()).toContain('confirm_needed');
    expect(state.on).toBe(false);
    w.unmount();
  });

  it('lists the sites the team read with their counts and bytes', async () => {
    const { api } = fakeCore(none, { sites: [{ host: 'news.example.org', requests: 1, bytes: 10_000 }, { host: 'docs.example.com', requests: 3, bytes: 1750 }] });
    const w = await mountIt(api);
    const rows = w.findAll('[data-test=read-web-site]').map((r) => [r.get('[data-test=read-web-site-host]').text(), r.get('[data-test=read-web-site-count]').text()]);
    expect(rows).toEqual([['news.example.org', '1 request, 9.8 KB'], ['docs.example.com', '3 requests, 1.7 KB']]);
    w.unmount();
  });

  it('says so when no site was read', async () => {
    const { api } = fakeCore();
    const w = await mountIt(api);
    expect(w.get('[data-test=read-web-sites-empty]').text()).toBe('None yet.');
    w.unmount();
  });

  it('adds and removes passthrough hosts only as the person types them, and shows a refused host\'s reason', async () => {
    const { api, calls, state } = fakeCore();
    const w = await mountIt(api);
    expect(w.find('[data-test=read-web-passthrough-empty]').exists()).toBe(true);
    // No field on the page: Add a passthrough host opens a dialog.
    expect(w.find('[data-test=read-web-passthrough-host]').exists()).toBe(false);
    await w.get('[data-test=read-web-passthrough-new]').trigger('click');
    expect(w.get('[role=dialog]').attributes('aria-label')).toBe('Add a passthrough host');
    expect((w.get('[data-test=read-web-passthrough-add]').element as HTMLButtonElement).disabled).toBe(true);

    await w.get('[data-test=read-web-passthrough-host]').setValue('Pinned.Example.com.');
    await w.get('[data-test=read-web-passthrough-form]').trigger('submit');
    await flushPromises();
    expect(calls.filter((c) => c.method === TEAM_READ_WEB_ADD_PASSTHROUGH).map((c) => c.params)).toEqual([{ teamId: 'tm4', host: 'Pinned.Example.com.' }]);
    expect(state.passthrough).toEqual(['pinned.example.com']);
    expect(w.find('[data-test="read-web-passthrough-pinned.example.com"]').exists()).toBe(true);
    expect(w.find('[role=dialog]').exists()).toBe(false);

    // Reopened it is empty; a refused host keeps the dialog open with the reason in it.
    await w.get('[data-test=read-web-passthrough-new]').trigger('click');
    expect((w.get('[data-test=read-web-passthrough-host]').element as HTMLInputElement).value).toBe('');
    await w.get('[data-test=read-web-passthrough-host]').setValue('pinned.example.com:443');
    await w.get('[data-test=read-web-passthrough-form]').trigger('submit');
    await flushPromises();
    expect(w.get('[role=dialog] [data-test=read-web-passthrough-error]').text()).toContain('bad_host');
    expect(w.find('[data-test=read-web-error]').exists()).toBe(false);
    expect((w.get('[data-test=read-web-passthrough-host]').element as HTMLInputElement).value).toBe('pinned.example.com:443');
    expect(state.passthrough).toEqual(['pinned.example.com']);
    await w.get('[data-test=read-web-passthrough-cancel]').trigger('click');
    expect(w.find('[role=dialog]').exists()).toBe(false);

    await w.get('[data-test="read-web-passthrough-remove-pinned.example.com"]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === TEAM_READ_WEB_REMOVE_PASSTHROUGH).map((c) => c.params)).toEqual([{ teamId: 'tm4', host: 'pinned.example.com' }]);
    expect(state.passthrough).toEqual([]);
    w.unmount();
  });

  it('is read-only for a Visitor: the switch, Turn on, Add and Remove are disabled', async () => {
    const { api, state } = fakeCore();
    state.passthrough.push('pinned.example.com');
    applyRemoteAccess('read');
    const w = await mountIt(api);
    expect(toggle(w).disabled).toBe(true);
    expect((w.get('[data-test=read-web-passthrough-new]').element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test="read-web-passthrough-remove-pinned.example.com"]').element as HTMLButtonElement).disabled).toBe(true);
    w.unmount();
  });

  it('an older core without it: nothing is shown', async () => {
    const { api } = fakeCore(none, { missing: true });
    const w = await mountIt(api);
    expect(w.find('[data-test=read-web]').exists()).toBe(false);
    w.unmount();
  });

  it('is on the team\'s Network tab', async () => {
    const { api } = fakeCore();
    const team = { id: 'tm4', name: 'payments', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;
    const w = mount(TeamManageDialog, { props: { team, api },
      global: { stubs: { IntegrationDialog: true, TeamNetworkAllows: true, Modal: { template: '<div><slot /></div>' } } } });
    await flushPromises();
    await w.get('[data-test=manage-tab-network]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-network] [data-test=read-web]').text()).toContain('Read the web');
    w.unmount();
  });
});

describe('Read the web words', () => {
  it('bytes', () => {
    expect([0, 512, 1024, 1536, 20 * 1024 * 1024, 200 * 1024 * 1024].map(bytesText)).toEqual(['0 B', '512 B', '1 KB', '1.5 KB', '20 MB', '200 MB']);
  });

  it('risk lines: none for a team with nothing; each kind named', () => {
    expect(readWebRiskLines(none)).toEqual([]);
    expect(readWebRiskLines({ repository: true, variables: ['A', 'B'], connections: ['X', 'Y'], any: true })).toEqual([
      'a repository of yours (its code and history)', '2 variables (Environment): A, B', '2 Connections reaching its work: X, Y',
    ]);
  });

  it('a Monitor group line, and a damaged group is no line', () => {
    expect(readWebGroupText({ host: 'docs.example.com', requests: 12, refused: 0, bytes: 1536 })).toBe('docs.example.com: 12 reads, 1.5 KB');
    expect(readWebGroupText({ host: 'a.example.com', requests: 1, refused: 2, bytes: 5 })).toBe('a.example.com: 1 read, 5 B, 2 refused');
    const good = { key: '11|docs.example.com', run: 11, team: 'Alpha', member: 'Ada', host: 'docs.example.com', requests: 1, refused: 0, bytes: 5, firstAt: 'a', lastAt: 'b' };
    expect(readReadWebGroup(good)).toEqual(good);
    for (const bad of [null, 'x', { ...good, requests: -1 }, { ...good, host: '' }, { ...good, run: '11' }, { ...good, lastAt: undefined }])
      expect(readReadWebGroup(bad)).toBeNull();
  });
});
