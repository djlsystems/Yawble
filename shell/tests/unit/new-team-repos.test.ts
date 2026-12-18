// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// The New team dialog's Repositories list: GitHub and recent suggestions, several repositories (the first is Main),
// "No repository" as its own choice, and Create team checking the list first (teams.checkRepos) with each refusal on
// its row. A scripted fake core: no git, no gh, no network.
type Answer = (params: any) => unknown;
function fakeApi(answers: Record<string, Answer>, pick: string | null = null) {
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
    pickFolder: async () => pick,
  };
  return { api, calls, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); });

async function dialog(answers: Record<string, Answer>, pick: string | null = null) {
  const f = fakeApi({
    'agentProfiles.list': () => [],
    'teams.githubRepos': () => ({ github: [{ nameWithOwner: 'pat/web', url: 'https://github.com/pat/web' }], recent: ['git@git.example.com:pat/api.git'] }),
    'teams.checkRepos': (p: any) => ({ results: p.repos.map(() => ({ ok: true })) }),
    'teams.create': () => ({ teamId: 'tm-9' }),
    ...answers,
  }, pick);
  const w = mount(NewTeamDialog, { props: { api: f.api }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=team-name]').setValue('alpha');
  return { w, ...f };
}

async function add(w: VueWrapper, text: string) {
  await w.get('[data-test=team-repo]').setValue(text);
  await w.get('[data-test=team-repo-add]').trigger('click');
}

describe('New team dialog: Repositories', () => {
  it('suggests the GitHub repositories and recent addresses, adds several (the first is Main), and sends them after checking', async () => {
    const { w, of } = await dialog({}, 'C:\\src\\tools');
    const options = w.findAll('[data-test=team-repo-suggestions] option').map((o) => [o.attributes('value'), o.text()]);
    expect(options).toEqual([['https://github.com/pat/web', 'pat/web'], ['git@git.example.com:pat/api.git', 'used by a team']]);
    expect(w.find('[data-test=team-source-folder]').exists()).toBe(false); // no more radio buttons

    await add(w, 'https://github.com/pat/web');
    await w.get('[data-test=team-repo-pick]').trigger('click');
    await flushPromises();
    await w.get('[data-test=team-repo]').setValue('git@git.example.com:pat/api.git');
    await w.get('[data-test=team-repo]').trigger('keydown', { key: 'Enter' });

    expect(w.findAll('[data-test^=team-repo-row-]').map((r) => r.get('.text').text()))
      .toEqual(['https://github.com/pat/web', 'C:\\src\\tools', 'git@git.example.com:pat/api.git']);
    expect(w.findAll('[data-test=team-repo-main]')).toHaveLength(1);
    expect(w.get('[data-test=team-repo-row-0]').find('[data-test=team-repo-main]').text()).toBe('Main');
    // A suggestion already in the list is not offered again.
    expect(w.findAll('[data-test=team-repo-suggestions] option')).toHaveLength(0);

    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    const repos = [{ url: 'https://github.com/pat/web' }, { path: 'C:\\src\\tools' }, { url: 'git@git.example.com:pat/api.git' }];
    expect(of('teams.checkRepos')[0].params).toEqual({ name: 'alpha', repos });
    expect(of('teams.create')[0].params).toMatchObject({ name: 'alpha', repos });
    expect(of('teams.create')[0].params.noRepo).toBeUndefined();
    expect(w.emitted('created')).toEqual([['tm-9']]);
  });

  it('an address typed but not added counts; removing the main one makes the next one Main', async () => {
    const { w, of } = await dialog({});
    await add(w, '/home/pat/src/one');
    await add(w, '/home/pat/src/two');
    await w.get('[data-test=team-repo-remove-0]').trigger('click');
    expect(w.get('[data-test=team-repo-row-0]').text()).toContain('Main');
    expect(w.get('[data-test=team-repo-row-0]').text()).toContain('/home/pat/src/two');
    await w.get('[data-test=team-repo]').setValue('https://git.example.com/pat/three.git');
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.repos).toEqual([{ path: '/home/pat/src/two' }, { url: 'https://git.example.com/pat/three.git' }]);
  });

  it('a refused repository is shown on its row and nothing is created', async () => {
    const { w, of } = await dialog({
      'teams.checkRepos': () => ({ results: [{ ok: true }, { ok: false, reason: 'git could not reach https://github.com/pat/wbe: not found' }] }),
    });
    await add(w, 'https://github.com/pat/web');
    await add(w, 'https://github.com/pat/wbe');
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')).toHaveLength(0);
    expect(w.find('[data-test=team-repo-reason-0]').exists()).toBe(false);
    expect(w.get('[data-test=team-repo-reason-1]').text()).toBe('git could not reach https://github.com/pat/wbe: not found');
    expect(w.get('[data-test=team-error]').text()).toContain('Fix or remove the repositories marked below');
    expect(w.emitted('created')).toBeUndefined();
  });

  it('a blank list asks for a repository or No repository; No repository is sent as such', async () => {
    const { w, of } = await dialog({});
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=team-error]').text()).toBe('Add a repository or choose No repository.');
    expect(of('teams.checkRepos')).toHaveLength(0);
    expect(of('teams.create')).toHaveLength(0);

    expect(w.text()).toContain("for teams that don't work on code: the app makes an empty one");
    await w.get('[data-test=team-no-repo]').setValue(true);
    expect(w.find('[data-test=team-repo]').exists()).toBe(false);
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.checkRepos')).toHaveLength(0);
    expect(of('teams.create')[0].params).toMatchObject({ name: 'alpha', noRepo: true });
    expect(of('teams.create')[0].params.repos).toBeUndefined();
  });

  it('with gh missing (or an older core) there are no suggestions and the list still works', async () => {
    const { w, of } = await dialog({ 'teams.githubRepos': () => { throw new Error('unknown method'); } });
    expect(w.findAll('[data-test=team-repo-suggestions] option')).toHaveLength(0);
    await add(w, 'https://git.example.com/pat/web.git');
    await w.get('[data-test=create-team]').trigger('click');
    await flushPromises();
    expect(of('teams.create')[0].params.repos).toEqual([{ url: 'https://git.example.com/pat/web.git' }]);
  });
});
