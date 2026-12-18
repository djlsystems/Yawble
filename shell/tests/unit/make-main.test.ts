// @vitest-environment happy-dom
// Make main (Team settings > Repositories) and the unused app-made main in the Git dialog, against a fake core on the
// core's contract: teams.makeMainPreview {teamId, name} -> {lines}; teams.makeMain {teamId, name} -> {main, oldName,
// oldRemoved, ...}, refused with code running or unmerged; teams.repos main.hidden.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import GitDialog from '../../src/renderer/src/components/GitDialog.vue';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import type { TeamGitStatus } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { CORE_METHODS } from '../../src/shared/methods';

function fakeApi(answers: Record<string, (p: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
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

/** A refusal as the core sends one: an Error with its code. */
const refusal = (code: string, message: string) => Object.assign(new Error(message), { code });

const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 };
const status = (repoPath: string): TeamGitStatus => ({
  repoPath, managed: false, baseBranch: 'main', checkedOut: 'main', dirty: false, origin: null,
  baseSha: 'aaaaaaaaaaaa', originBaseSha: null, baseAheadOfOrigin: 0, baseBehindOrigin: 0,
  teamBranch: 'team/ops', teamSha: null, teamAheadOfBase: 0, teamBehindBase: 0, merge: 'none', conflictFiles: [], members: [],
});

afterEach(() => { document.body.innerHTML = ''; });

describe('Team settings > Repositories: Make main', () => {
  const PREVIEW = [
    'cloud (C:/cloud) becomes the main repository: members\' runs work in it, from its base branch main.',
    'The current main repository (C:/app/teams/ops/repo) is the empty one the app made, with no work of its own: it is removed.',
  ];
  const answers = (state: { main: string; extras: { name: string; writable: boolean }[] }, makeMain: (p: any) => unknown) => ({
    'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
    'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [], 'teams.syncToBase': () => ({ on: true, note: null }),
    'teams.deliverableExpiry': () => ({ days: 3 }),
    'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [], 'integrations.apiList': () => [],
    'teams.repos': () => ({
      main: { path: state.main, baseBranch: 'main', managed: true, origin: null, name: null },
      extras: state.extras.map((e) => ({ ...e, path: `C:/${e.name}`, baseBranch: 'main', source: null })),
    }),
    'teams.makeMainPreview': () => ({ lines: PREVIEW }),
    'teams.makeMain': makeMain,
  });
  const mountIt = (api: YawbleApi) => mount(TeamManageDialog, { props: { team, api },
    global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });

  it('offers Make main on a writable added repository only, asks first with the preview, then switches and reads the repositories again', async () => {
    const state = { main: 'C:/app/teams/ops/repo', extras: [{ name: 'cloud', writable: true }, { name: 'docs', writable: false }] };
    const { api, calls } = fakeApi(answers(state, () => {
      state.main = 'C:/cloud';
      state.extras = state.extras.filter((e) => e.name !== 'cloud');
      return { main: 'cloud', path: 'C:/cloud', oldName: null, oldPath: 'C:/app/teams/ops/repo', oldRemoved: true, left: [] };
    }));
    const w = mountIt(api);
    await flushPromises();
    await w.find('[data-test=manage-tab-repos]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=repo-make-main-cloud]').text()).toBe('Make main');
    expect(w.find('[data-test=repo-make-main-docs]').exists()).toBe(false); // a read-only reference cannot be main

    await w.find('[data-test=repo-make-main-cloud]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.makeMainPreview')!.params).toEqual({ teamId: 'tm3', name: 'cloud' });
    expect(calls.some((c) => c.method === 'teams.makeMain')).toBe(false); // asked first
    const preview = w.find('[data-test=repo-make-main-preview-cloud]');
    expect(preview.text()).toContain('Make cloud the team\'s main repository?');
    for (const line of PREVIEW) expect(preview.text()).toContain(line);

    // Cancel changes nothing; asking again and saying yes switches.
    await w.find('[data-test=repo-make-main-cancel-cloud]').trigger('click');
    expect(w.find('[data-test=repo-make-main-preview-cloud]').exists()).toBe(false);
    await w.find('[data-test=repo-make-main-cloud]').trigger('click');
    await flushPromises();
    const reads = calls.filter((c) => c.method === 'teams.repos').length;
    await w.find('[data-test=repo-make-main-confirm-cloud]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'teams.makeMain')!.params).toEqual({ teamId: 'tm3', name: 'cloud' });
    expect(w.find('[data-test=repo-note]').text()).toBe('cloud is the main repository now. The empty repository the app made is removed. Members work in it from their next run.');
    expect(calls.filter((c) => c.method === 'teams.repos').length).toBeGreaterThan(reads);
    expect(w.find('[data-test=repo-cloud]').exists()).toBe(false);
  });

  it('shows a refusal (a member running, a clone with work not brought in) and keeps the preview', async () => {
    const state = { main: 'C:/svc', extras: [{ name: 'cloud', writable: true }] };
    const { api } = fakeApi(answers(state, () => { throw refusal('unmerged', 'Ada\'s clone of cloud has commits on members/ops/ada that are not in the team\'s repository. Nothing changed.'); }));
    const w = mountIt(api);
    await flushPromises();
    await w.find('[data-test=manage-tab-repos]').trigger('click');
    await flushPromises();
    await w.find('[data-test=repo-make-main-cloud]').trigger('click');
    await flushPromises();
    await w.find('[data-test=repo-make-main-confirm-cloud]').trigger('click');
    await flushPromises();
    expect(w.text()).toContain('Ada\'s clone of cloud has commits on members/ops/ada');
    expect(w.find('[data-test=repo-make-main-preview-cloud]').exists()).toBe(true);
    expect(w.find('[data-test=repo-note]').exists()).toBe(false);
  });

  it('both methods are in the window\'s method list', () => {
    expect('teams.makeMain' in CORE_METHODS).toBe(true);
    expect('teams.makeMainPreview' in CORE_METHODS).toBe(true);
  });
});

describe('Git dialog: the unused app-made main', () => {
  const answers = (hidden: boolean) => ({
    'git.status': (p: any) => status(p.repo ? `C:/${p.repo}` : 'C:/app/teams/ops/repo'),
    'teams.repos': () => ({ main: { name: null, hidden }, extras: [{ name: 'cloud', writable: true }, { name: 'docs', writable: false }] }),
  });

  it('opens on the added repository, and shows the empty app-made one only behind its button', async () => {
    const { api, calls } = fakeApi(answers(true));
    const w = mount(GitDialog, { props: { api, team } });
    await flushPromises();
    const reads = calls.filter((c) => c.method === 'git.status');
    expect(reads.map((c) => c.params)).toEqual([{ teamId: 'tm3', repo: 'cloud' }]); // never the empty main
    expect(w.find('[data-test=git-repo-main]').exists()).toBe(false);
    expect(w.find('[data-test=git-empty-main-note]').text()).toContain('The team works in cloud');

    await w.find('[data-test=git-show-empty-main]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'git.status').at(-1)!.params).toEqual({ teamId: 'tm3' });
    expect(w.find('[data-test=git-repo-main]').classes()).toContain('on');
    expect(w.find('[data-test=git-repo-cloud]').exists()).toBe(true);
    expect(w.find('[data-test=git-empty-main-note]').exists()).toBe(false);
  });

  it('a main in use is shown first, as before', async () => {
    const { api, calls } = fakeApi(answers(false));
    const w = mount(GitDialog, { props: { api, team } });
    await flushPromises();
    expect(calls.find((c) => c.method === 'git.status')!.params).toEqual({ teamId: 'tm3' });
    expect(w.find('[data-test=git-repo-main]').classes()).toContain('on');
    expect(w.find('[data-test=git-show-empty-main]').exists()).toBe(false);
  });
});
