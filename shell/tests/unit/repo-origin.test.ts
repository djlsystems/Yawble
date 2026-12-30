// @vitest-environment happy-dom
// A repository without an address in Team settings > Repositories, against a fake core on the core's contract:
// teams.repos entries gain origin (extras) and suggestedOrigin; teams.setRepoOrigin {teamId, name?, url} ->
// { repo, reached, reason }, or a refusal (invalid, has_origin, git_failed) with its message.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import type { YawbleApi } from '../../src/shared/ipc';

const NO_ADDRESS = 'This repository has no address. The team can commit in it, but cannot fetch, push or open pull requests.';

type Repo = Record<string, unknown>;
const main = (over: Repo = {}): Repo => ({ path: 'C:/r', baseBranch: 'main', managed: false, origin: null, suggestedOrigin: null, name: null, ...over });
const extra = (name: string, over: Repo = {}): Repo => ({ name, path: `C:/${name}`, writable: true, baseBranch: 'main', source: null, origin: null, suggestedOrigin: null, ...over });

function fakeCore(state: { main: Repo; extras: Repo[] }, set: (p: any) => unknown = () => ({ reached: true, reason: null })) {
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, (p: any) => unknown> = {
    'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
    'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [], 'teams.syncToBase': () => ({ on: true, note: null }),
    'teams.deliverableExpiry': () => ({ days: 3 }),
    'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [], 'integrations.apiList': () => [],
    'teams.repos': () => structuredClone(state),
    'teams.setRepoOrigin': (p: any) => {
      const r = set(p) as object;
      const target = p.name ? state.extras.find((e) => e.name === p.name)! : state.main;
      target.origin = p.url;
      target.suggestedOrigin = null;
      return { repo: target, ...r };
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
  return { api, calls };
}

async function open(api: YawbleApi) {
  const w = mount(TeamManageDialog, { props: { team: { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }, api },
    global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
  await flushPromises();
  await w.find('[data-test=manage-tab-repos]').trigger('click');
  await flushPromises();
  return w;
}
const at = (w: Awaited<ReturnType<typeof open>>, id: string) => w.find(`[data-test=${id}]`);
const typed = (w: Awaited<ReturnType<typeof open>>, id: string) => (at(w, `${id}-origin-url`).element as HTMLInputElement).value;
const sent = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'teams.setRepoOrigin').map((c) => c.params);

afterEach(() => { document.body.innerHTML = ''; });

describe('Team settings > Repositories: a repository without an address', () => {
  it('main and each writable repository say so, neutrally, with a field and Set address; a read-only one does not', async () => {
    const { api } = fakeCore({ main: main({ managed: true }), extras: [extra('tools'), extra('docs', { writable: false })] });
    const w = await open(api);
    for (const id of ['repo-main', 'repo-tools']) {
      expect(at(w, `${id}-no-origin`).text()).toBe(NO_ADDRESS);
      expect(at(w, `${id}-no-origin`).classes()).toContain('muted');
      expect(at(w, `${id}-origin-set`).text()).toBe('Set address');
      expect(typed(w, id)).toBe('');
      expect(at(w, `${id}-origin-set`).attributes('disabled')).toBeDefined();
    }
    expect(at(w, 'repo-docs-no-origin').exists()).toBe(false);
    expect(at(w, 'repo-docs-origin-url').exists()).toBe(false);
    expect(at(w, 'repo-main').text()).not.toContain('(no origin)');
    expect(w.find('[data-test=manage-error]').exists()).toBe(false);
  });

  it('the field starts with the suggested address, an extra with a source does not say "Cloned from", and nothing is sent before the button', async () => {
    const source = 'https://git.example.com/acme/tools.git';
    const { api, calls } = fakeCore({ main: main(), extras: [extra('tools', { source, suggestedOrigin: source })] });
    const w = await open(api);
    expect(typed(w, 'repo-tools')).toBe(source);
    expect(at(w, 'repo-tools-source').text()).toBe(`Added from ${source}`);
    expect(at(w, 'repo-tools').text()).not.toContain('Cloned from');
    expect(sent(calls)).toEqual([]);
  });

  it('reached: sends the trimmed address, reads teams.repos again and confirms; main has no name, an extra has one', async () => {
    const { api, calls } = fakeCore({ main: main(), extras: [extra('tools', { suggestedOrigin: 'https://git.example.com/acme/tools.git' })] });
    const w = await open(api);
    const reads = () => calls.filter((c) => c.method === 'teams.repos').length;
    const before = reads();
    await at(w, 'repo-main-origin-url').setValue('  https://git.example.com/acme/svc.git  ');
    await at(w, 'repo-main-origin-set').trigger('click');
    await flushPromises();
    expect(sent(calls)).toEqual([{ teamId: 'tm3', url: 'https://git.example.com/acme/svc.git' }]);
    expect(reads()).toBe(before + 1);
    expect(at(w, 'repo-main-origin-result').text()).toBe('The address is set, and it answered.');
    expect(at(w, 'repo-main-origin-result').classes()).toContain('ok');
    expect(at(w, 'repo-main-origin').text()).toBe('Cloned from https://git.example.com/acme/svc.git');
    expect(at(w, 'repo-main-origin-url').exists()).toBe(false);
    expect(w.emitted('changed')).toBeTruthy();

    await at(w, 'repo-tools-origin-set').trigger('click');
    await flushPromises();
    expect(sent(calls)[1]).toEqual({ teamId: 'tm3', name: 'tools', url: 'https://git.example.com/acme/tools.git' });
  });

  it('not reached: the address is set, and the block says it did not answer, with the reason', async () => {
    const { api } = fakeCore({ main: main(), extras: [] }, () => ({ reached: false, reason: 'could not resolve host' }));
    const w = await open(api);
    await at(w, 'repo-main-origin-url').setValue('https://nowhere.example/x.git');
    await at(w, 'repo-main-origin-set').trigger('click');
    await flushPromises();
    expect(at(w, 'repo-main-origin-result').text()).toBe('The address is set, but it did not answer: could not resolve host');
    expect(at(w, 'repo-main-origin-result').classes()).toContain('warn');
    expect(at(w, 'repo-main-origin-url').exists()).toBe(false);
  });

  it('a refusal shows the core\'s text in that repository\'s block and keeps what was typed', async () => {
    const why = 'The address holds a token. Give it without one.';
    const { api, calls } = fakeCore({ main: main(), extras: [extra('tools')] }, () => { throw Object.assign(new Error(why), { code: 'invalid' }); });
    const w = await open(api);
    const reads = calls.filter((c) => c.method === 'teams.repos').length;
    await at(w, 'repo-tools-origin-url').setValue('https://someone@git.example.com/x.git');
    await at(w, 'repo-tools-origin-set').trigger('click');
    await flushPromises();
    expect(at(w, 'repo-tools-origin-result').text()).toBe(why);
    expect(at(w, 'repo-tools-origin-result').classes()).toContain('error');
    expect(typed(w, 'repo-tools')).toBe('https://someone@git.example.com/x.git');
    expect(at(w, 'repo-main-origin-result').exists()).toBe(false);
    expect(calls.filter((c) => c.method === 'teams.repos').length).toBe(reads);
    expect(at(w, 'repo-tools-origin-set').attributes('disabled')).toBeUndefined();
  });

  it('while it is being set the button says so and is held', async () => {
    let done!: (v: unknown) => void;
    const { api } = fakeCore({ main: main(), extras: [] });
    const call = api.call.bind(api) as (m: string, p?: unknown) => Promise<unknown>;
    (api as any).call = (m: string, p?: unknown) => m === 'teams.setRepoOrigin' ? new Promise((r) => { done = r; }) : call(m, p);
    const w = await open(api);
    await at(w, 'repo-main-origin-url').setValue('https://git.example.com/x.git');
    await at(w, 'repo-main-origin-set').trigger('click');
    expect(at(w, 'repo-main-origin-set').text()).toContain('Setting…');
    expect(at(w, 'repo-main-origin-set').attributes('disabled')).toBeDefined();
    done({ reached: true, reason: null });
    await flushPromises();
  });

  it('an older core (no suggestedOrigin, no origin on extras) shows nothing new', async () => {
    const old = ({ origin: _o, suggestedOrigin: _s, ...r }: Repo) => r;
    const source = 'https://git.example.com/acme/tools.git';
    const { api } = fakeCore({ main: { ...old(main({ managed: true })), origin: null }, extras: [old(extra('tools', { source }))] });
    const w = await open(api);
    expect(at(w, 'repo-main').text()).toContain('A repository the app made for the team (no origin).');
    expect(at(w, 'repo-tools-source').text()).toBe(`Cloned from ${source}`);
    expect(w.text()).not.toContain('has no address');
    expect(w.text()).not.toContain('Set address');
  });

  it('with an address nothing new shows', async () => {
    const source = 'https://git.example.com/acme/tools.git';
    const { api } = fakeCore({ main: main({ origin: 'https://git.example.com/acme/svc.git' }), extras: [extra('tools', { origin: source, source })] });
    const w = await open(api);
    expect(at(w, 'repo-main-origin').text()).toBe('Cloned from https://git.example.com/acme/svc.git');
    expect(at(w, 'repo-tools-source').text()).toBe(`Cloned from ${source}`);
    expect(w.text()).not.toContain('has no address');
    expect(w.text()).not.toContain('Set address');
  });
});
