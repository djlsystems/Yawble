// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
afterEach(() => { stopConfirmStubs(); applyRemoteAccess('full'); });
import IntegrationsPanel from '../../src/renderer/src/components/IntegrationsPanel.vue';
import IntegrationDialog from '../../src/renderer/src/components/IntegrationDialog.vue';
import type { IntegrationInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answers: Record<string, (params: any) => unknown>, remote = false) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
    ...(remote ? { remote: true } : {}),
  };
  return { api, calls };
}

const teams = [{ id: 'tm-3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
const cli = (o: Partial<IntegrationInfo> = {}): IntegrationInfo => ({
  name: 'gh', label: 'GitHub', description: 'GitHub CLI', known: true, configured: true, enabled: true, all: false, teams: ['tm-3'], path: 'C:\\bin\\gh.exe', version: '2.45.0',
  status: 'signed in as me', floors: [], login: 'gh auth login', counts: { allowed: 4, ask: 2, off: 1, undecided: 0 }, preset: [], rules: [], ...o,
});
const checklist = (runs = 1) => ({
  cli: 'gh', teamId: null, version: '2.45.0', discoveredAt: '2026-11-09', runs, partial: false, partialReason: null, error: null, new: 0, changed: 0, gone: 0, choices: 0,
  kind: 'cli', offeredAll: false, offeredTeams: ['tm-3'], counts: { allowed: 0, ask: 0, off: 0, undecided: 0 }, nodes: [], otherRules: [],
});
const base = (extra: Record<string, (p: any) => unknown> = {}) => ({
  'integrations.list': () => ({ integrations: [cli()], pendingAsks: 0 }),
  'integrations.mcpList': () => [{ name: 'files', command: 'npx', args: ['-y', 'x'], status: 'running', all: false, teams: [], tools: [], rules: [], counts: { allowed: 1, ask: 0, off: 0, undecided: 2 } }],
  'integrations.checklist': () => checklist(),
  'integrations.discoverStatus': () => ({ state: 'idle' }),
  'integrations.tasks': () => [],
  ...extra,
});
const stubs = { TasksPanel: true };

describe('integrations page and dialog', () => {
  it('the integrations page shows CLIs and MCP servers sub-tabs with counts', async () => {
    const { api } = fakeApi(base());
    const w = mount(IntegrationsPanel, { props: { api, teams }, global: { stubs } });
    await flushPromises();
    expect(w.find('[data-test=tab-cli]').text()).toBe('CLIs (1)');
    expect(w.find('[data-test=tab-mcp]').text()).toBe('MCP servers (1)');
    expect(w.find('[data-test=integration-gh]').text()).toContain('7 actions: 4 allowed, 2 ask first');
    await w.find('[data-test=tab-mcp]').trigger('click');
    expect(w.find('[data-test=mcp-files]').isVisible()).toBe(true);
    expect((w.find('[data-test=cli-tab]').element as HTMLElement).style.display).toBe('none');
  });

  it('edit opens the dialog with the checklist scoped to every team', async () => {
    const { api, calls } = fakeApi(base());
    const w = mount(IntegrationsPanel, { props: { api, teams }, global: { stubs } });
    await flushPromises();
    await w.find('[data-test=integration-edit-gh]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=integration-dialog]').exists()).toBe(true);
    const c = calls.find((x) => x.method === 'integrations.checklist')!;
    expect(c.params).toMatchObject({ kind: 'cli', name: 'gh', teamId: null });
  });

  it('opening an undiscovered CLI starts discover', async () => {
    const { api, calls } = fakeApi(base({
      'integrations.checklist': () => { throw new Error('gh is not set up yet'); },
      'integrations.discover': () => ({ state: 'running', found: 0, seconds: 0 }),
    }));
    mount(IntegrationDialog, { props: { api, kind: 'cli', name: 'gh', teams } });
    await flushPromises();
    expect(calls.some((c) => c.method === 'integrations.discover')).toBe(true);
  });

  it('re-reads the sign-in status when a discover finishes, and tells the page', async () => {
    let state = 'running';
    let status = 'not signed in: run gh auth login';
    const { api, calls } = fakeApi(base({
      'integrations.list': () => ({ integrations: [cli({ status })], pendingAsks: 0 }),
      'integrations.discoverStatus': () => ({ state }),
    }));
    const w = mount(IntegrationDialog, { props: { api, kind: 'cli', name: 'gh', teams } });
    await flushPromises();
    expect(w.find('[data-test=dialog-status]').text()).toContain('not signed in');
    status = 'signed in: me';
    state = 'done';
    await vi.waitFor(async () => { await flushPromises(); expect(w.find('[data-test=dialog-status]').text()).toContain('signed in: me'); }, { timeout: 4000 });
    expect(calls.filter((c) => c.method === 'integrations.list').length).toBe(2);
    expect(w.emitted('saved')).toHaveLength(1);
    w.unmount();
  });

  it('login via terminal calls openLogin (the window and full remote access), and is replaced by the command text for a Visitor', async () => {
    const local = fakeApi(base({ 'integrations.openLogin': () => ({ ok: true, command: 'gh auth login' }) }));
    const w = mount(IntegrationDialog, { props: { api: local.api, kind: 'cli', name: 'gh', teams } });
    await flushPromises();
    await w.find('[data-test=dialog-login]').trigger('click');
    expect(local.calls.find((c) => c.method === 'integrations.openLogin')!.params).toMatchObject({ name: 'gh' });
    const remote = fakeApi(base(), true);
    const full = mount(IntegrationDialog, { props: { api: remote.api, kind: 'cli', name: 'gh', teams } });
    await flushPromises();
    expect(full.find('[data-test=dialog-login]').exists()).toBe(true);
    applyRemoteAccess('read');
    const r = mount(IntegrationDialog, { props: { api: remote.api, kind: 'cli', name: 'gh', teams } });
    await flushPromises();
    expect(r.find('[data-test=dialog-login]').exists()).toBe(false);
    expect(r.find('[data-test=dialog-login-remote]').text()).toContain('Sign in on the computer: gh auth login');
  });

  it('a CLI offered to no team says so', async () => {
    const { api } = fakeApi(base({ 'integrations.list': () => ({ integrations: [cli({ teams: [], all: false, enabled: false })], pendingAsks: 0 }) }));
    const w = mount(IntegrationsPanel, { props: { api, teams }, global: { stubs } });
    await flushPromises();
    expect(w.find('[data-test=integration-gh]').text()).toContain('not offered to any team');
  });

  it('remove makes the card disappear, and an added CLI that is not there shows as not found', async () => {
    let items = [cli(), cli({ name: 'vercel', label: 'vercel', path: null, status: null, login: null, counts: null, teams: [], enabled: false })];
    const { api, calls } = fakeApi(base({
      'integrations.list': () => ({ integrations: items, pendingAsks: 0 }),
      'integrations.remove': (p) => { items = items.filter((i) => i.name !== p.name); return { ok: true }; },
    }));
    stubConfirm(() => true);
    const w = mount(IntegrationsPanel, { props: { api, teams }, global: { stubs } });
    await flushPromises();
    expect(w.find('[data-test=tab-cli]').text()).toBe('CLIs (2)');
    expect(w.find('[data-test=integration-vercel]').text()).toContain('not found on this computer');
    await w.find('[data-test=integration-remove-gh]').trigger('click');
    await flushPromises();
    expect(calls.some((c) => c.method === 'integrations.remove' && c.params.name === 'gh')).toBe(true);
    expect(w.find('[data-test=integration-gh]').exists()).toBe(false);
    expect(w.find('[data-test=tab-cli]').text()).toBe('CLIs (1)');
  });

  it('login on the card says a terminal opened', async () => {
    const { api } = fakeApi(base({ 'integrations.openLogin': () => ({ ok: true, command: 'gh auth login' }) }));
    const w = mount(IntegrationsPanel, { props: { api, teams }, global: { stubs } });
    await flushPromises();
    await w.find('[data-test=integration-login-gh]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=integrations-note]').text()).toContain('A terminal opened');
  });
});

const FILE = 'D:\\tools\\vercel.exe';
/** A core refusal as the desktop's bridge passes it on: the code is only in the text. */
const refusal = (code: string, text: string) => new Error(`Error invoking remote method 'core:call': CoreRpcError[${code}]: ${text}`);

describe('choosing the file of a CLI that was not found', () => {
  /** vercel has no file until choosePath stores one; `picked` is what the file window answers. */
  function world(o: { picked?: string | null; remote?: boolean; noPicker?: boolean; choose?: (p: any) => unknown; listed?: boolean; extra?: Record<string, (p: any) => unknown> } = {}) {
    let path: string | null = null;
    let listed = o.listed ?? true;
    const f = fakeApi(base({
      'integrations.list': () => ({ integrations: [cli(), ...(listed ? [cli({ name: 'vercel', label: 'Vercel', path, status: null, login: null, counts: null, teams: [], enabled: false })] : [])], pendingAsks: 0 }),
      'integrations.detect': () => { throw refusal('cli_not_found', 'the sentence of the core'); },
      'integrations.choosePath': (p) => {
        if (o.choose) return o.choose(p);
        path = p.path; listed = true;
        return { name: p.name, path: p.path, version: '1', status: null };
      },
      'integrations.discover': () => ({ state: 'done' }),
      ...o.extra,
    }), o.remote);
    let picks = 0;
    if (!o.noPicker) f.api.pickFile = async () => { picks++; return o.picked === undefined ? FILE : o.picked; };
    return { ...f, picks: () => picks, of: (m: string) => f.calls.filter((c) => c.method === m) };
  }
  type World = ReturnType<typeof world>;
  const panel = async (f: World) => {
    const w = mount(IntegrationsPanel, { props: { api: f.api, teams }, global: { stubs: { ...stubs, IntegrationDialog: true } } });
    await flushPromises();
    return w;
  };
  const dialog = async (f: World, name = 'vercel') => {
    const w = mount(IntegrationDialog, { props: { api: f.api, kind: 'cli', name, teams } });
    await flushPromises();
    return w;
  };
  const add = async (f: World) => {
    const w = await panel(f);
    await w.get('[data-test=integration-new]').setValue('vercel');
    await w.get('[data-test=integration-add]').trigger('click');
    await flushPromises();
    return w;
  };
  const BUTTON = '[data-test=choose-cli-file]';
  const ADD = '[data-test=integration-add-notfound]';

  it('the row of a CLI with no file has the button, one with a file has not; a choice reloads the list', async () => {
    const f = world();
    const w = await panel(f);
    expect(w.find(`[data-test=integration-gh] ${BUTTON}`).exists()).toBe(false);
    await w.get(`[data-test=integration-vercel] ${BUTTON}`).trigger('click');
    await flushPromises();
    expect(f.of('integrations.choosePath').map((c) => c.params)).toEqual([{ name: 'vercel', path: FILE }]);
    expect(f.of('integrations.list')).toHaveLength(2);
    expect(w.get('[data-test=integration-vercel]').text()).toContain(FILE);
    expect(w.find(BUTTON).exists()).toBe(false);
    expect((w.get('[data-test=integration-remove-vercel]').element as HTMLButtonElement).disabled).toBe(false);
    expect(f.of('integrations.enable')).toHaveLength(0);
  });

  it('cancelling the file window calls nothing and changes nothing', async () => {
    const f = world({ picked: null });
    const w = await panel(f);
    const before = w.html();
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    expect(f.picks()).toBe(1);
    expect(f.of('integrations.choosePath')).toHaveLength(0);
    expect(f.of('integrations.list')).toHaveLength(1);
    expect(w.html()).toBe(before);
  });

  it('a refused file shows the reason on that row, and the button stays', async () => {
    const f = world({ choose: () => { throw refusal('bad_params', 'that file will not do'); } });
    const w = await panel(f);
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=integration-vercel] [data-test=choose-cli-refused]').text()).toBe('that file will not do');
    expect(w.find('[data-test=integrations-error]').exists()).toBe(false);
    expect((w.get(BUTTON).element as HTMLButtonElement).disabled).toBe(false);
  });

  it('one call at a time: while a file is checked, the button and Add CLI are off', async () => {
    let release!: () => void;
    const f = world({ choose: (p) => new Promise((r) => { release = () => r({ ...p, version: '1', status: null }); }) });
    const w = await panel(f);
    await w.get('[data-test=integration-new]').setValue('other');
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    await w.get(BUTTON).trigger('click');
    expect((w.get(BUTTON).element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test=integration-add]').element as HTMLButtonElement).disabled).toBe(true);
    expect(f.picks()).toBe(1);
    release();
    await flushPromises();
    expect(f.of('integrations.choosePath')).toHaveLength(1);
    expect((w.get('[data-test=integration-add]').element as HTMLButtonElement).disabled).toBe(false);
  });

  it.each([['a remote view', { remote: true }], ['a window with no file picker', { noPicker: true }]])('%s has no button in the row, the dialog or Add CLI, and says where to do it', async (_n, o) => {
    const row = await panel(world(o));
    expect(row.find(BUTTON).exists()).toBe(false);
    expect(row.get('[data-test=integration-vercel]').text()).toContain('not found on this computer');
    expect(row.find('[data-test=integration-vercel] [data-test=choose-cli-elsewhere]').exists()).toBe(true);
    const d = await dialog(world(o));
    expect(d.find(BUTTON).exists()).toBe(false);
    expect(d.find('[data-test=choose-cli-elsewhere]').exists()).toBe(true);
    const a = await add(world({ ...o, listed: false }));
    expect(a.find(BUTTON).exists()).toBe(false);
    expect(a.get(ADD).text()).toBe('the sentence of the core');
  });

  it('a read-only view has no button', async () => {
    applyRemoteAccess('read');
    expect((await panel(world())).find(BUTTON).exists()).toBe(false);
    expect((await dialog(world())).find(BUTTON).exists()).toBe(false);
  });

  it('Add CLI not found shows the sentence of the core with the button, and a choice goes on to the dialog', async () => {
    const f = world({ listed: false });
    const w = await add(f);
    expect(w.get('[data-test=integration-add-notfound-text]').text()).toBe('the sentence of the core');
    expect(w.find('[data-test=integrations-error]').exists()).toBe(false);
    await w.get(`${ADD} ${BUTTON}`).trigger('click');
    await flushPromises();
    expect(f.of('integrations.choosePath')[0].params).toEqual({ name: 'vercel', path: FILE });
    expect(w.find(ADD).exists()).toBe(false);
    expect((w.get('[data-test=integration-new]').element as HTMLInputElement).value).toBe('');
    expect(w.find('[data-test=integration-vercel]').exists()).toBe(true);
    expect(w.findComponent({ name: 'IntegrationDialog' }).props('name')).toBe('vercel');
    expect((w.get('[data-test=integration-remove-gh]').element as HTMLButtonElement).disabled).toBe(false);
  });

  it('Add CLI: a cancel and a refusal keep the name typed; another name takes the sentence away', async () => {
    const c = await add(world({ listed: false, picked: null }));
    await c.get(`${ADD} ${BUTTON}`).trigger('click');
    await flushPromises();
    expect(c.find(ADD).exists()).toBe(true);
    expect(c.find('integration-dialog-stub').exists()).toBe(false);
    const w = await add(world({ listed: false, choose: () => { throw refusal('bad_params', 'that file will not do'); } }));
    await w.get(`${ADD} ${BUTTON}`).trigger('click');
    await flushPromises();
    expect(w.get(`${ADD} [data-test=choose-cli-refused]`).text()).toBe('that file will not do');
    expect((w.get('[data-test=integration-new]').element as HTMLInputElement).value).toBe('vercel');
    await w.get('[data-test=integration-new]').setValue('verc');
    expect(w.find(ADD).exists()).toBe(false);
  });

  it('another refusal of Add CLI has no button and stays the page error', async () => {
    const w = await add(world({ listed: false, extra: { 'integrations.detect': () => { throw refusal('bad_params', 'never that one'); } } }));
    expect(w.get('[data-test=integrations-error]').text()).toBe('never that one');
    expect(w.find(BUTTON).exists()).toBe(false);
  });

  it('the dialog: a choice shows the file, tells the page, turns the team boxes on and runs Discover', async () => {
    const f = world();
    const w = await dialog(f);
    expect(w.get('[data-test=dialog-header]').text()).toBe('not found on this computer');
    expect((w.get('[data-test=dialog-all]').element as HTMLInputElement).disabled).toBe(true);
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=dialog-header]').text()).toBe(FILE);
    expect(w.find(BUTTON).exists()).toBe(false);
    expect((w.get('[data-test=dialog-all]').element as HTMLInputElement).disabled).toBe(false);
    expect(w.emitted('saved')).toBeTruthy();
    expect(f.of('integrations.discover')).toHaveLength(1);
    expect(f.of('integrations.enable')).toHaveLength(0);
    w.unmount();
  });

  it('the dialog of a CLI with a file has no button; a cancel changes nothing; a refusal stands in place', async () => {
    expect((await dialog(world(), 'gh')).find(BUTTON).exists()).toBe(false);
    const f = world({ picked: null });
    const c = await dialog(f);
    await c.get(BUTTON).trigger('click');
    await flushPromises();
    expect(f.of('integrations.choosePath')).toHaveLength(0);
    expect(c.emitted('saved')).toBeUndefined();
    const w = await dialog(world({ choose: () => { throw refusal('bad_params', 'that file will not do'); } }));
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    expect(w.get('[data-test=choose-cli-refused]').text()).toBe('that file will not do');
    expect(w.find('[data-test=dialog-error]').exists()).toBe(false);
  });

  it('the dialog stays open while the file is checked: Escape and Close do nothing until then', async () => {
    let refuse!: () => void;
    const w = await dialog(world({ choose: () => new Promise((_r, no) => { refuse = () => no(refusal('bad_params', 'late no')); }) }));
    await w.get(BUTTON).trigger('click');
    await flushPromises();
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    expect((w.get('[data-test=dialog-close]').element as HTMLButtonElement).disabled).toBe(true);
    expect(w.emitted('close')).toBeUndefined();
    refuse();
    await flushPromises();
    expect(w.get('[data-test=choose-cli-refused]').text()).toBe('late no');
    await w.get('[data-test=dialog-close]').trigger('click');
    await flushPromises();
    expect(w.emitted('close')).toHaveLength(1);
  });

  it('a CLI that went away while the dialog was open: the offer is refused in the core words and the button appears', async () => {
    let path: string | null = 'C:\\bin\\vercel.exe';
    const w = await dialog(world({ extra: {
      'integrations.list': () => ({ integrations: [cli({ name: 'vercel', path, teams: [] })], pendingAsks: 0 }),
      'integrations.enable': () => { path = null; throw refusal('cli_not_found', 'gone, says the core'); },
    } }));
    expect(w.find(BUTTON).exists()).toBe(false);
    await w.get('[data-test=dialog-all]').trigger('change');
    await flushPromises();
    expect(w.get('[data-test=dialog-error]').text()).toBe('gone, says the core');
    expect(w.find(BUTTON).exists()).toBe(true);
  });
});
