// @vitest-environment happy-dom
// Team settings > Programs: the same TasksPanel as app Settings > Integrations, for the one team, with no Team picker.
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import { stopConfirmStubs, stubConfirm } from './confirm-stub';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AlwaysAllowAnswer, HostTaskInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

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

const team = { id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 };
const entry = (extra: Partial<HostTaskInfo> = {}, def: Partial<HostTaskInfo['def']> = {}): HostTaskInfo => ({
  id: 1, def: { name: 'release', repo: 'main', program: 'node', args: ['release.mjs'], workdir: '.', timeoutSeconds: 900, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false, ...def },
  commandLine: 'node release.mjs', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: 'C:\\node.exe', commit: 'abcdef1234567890', pinned: ['release.mjs'], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-02T19:00:00Z', updatedBy: 'me', allowed: true, ...extra,
});
const cover: AlwaysAllowAnswer = { on: false, changed: false, key: 'k1', covers: { lines: ['The command: node release.mjs'], command: 'node release.mjs', commit: 'abcdef12', scripts: [], files: [], secrets: [] } };

const answers = (list: () => HostTaskInfo[]) => ({
  'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
  'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [], 'teams.syncToBase': () => ({ on: true, note: null }),
  'teams.deliverableExpiry': () => ({ days: 3 }),
  'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [], 'integrations.apiList': () => [],
  'teams.repos': () => ({ main: { path: 'C:/r', baseBranch: 'main', managed: true, origin: null, name: null }, extras: [] }),
  'tasks.list': () => ({ tasks: list(), repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
  'tasks.alwaysAllow': (p: any) => (p.on === true ? { ...cover, on: true } : cover),
  'tasks.runNow': () => ({ kind: 'started' }), 'tasks.delete': () => ({}),
});
const mountIt = (api: YawbleApi) => mount(TeamManageDialog, { props: { team, api },
  global: { stubs: { IntegrationDialog: true, Modal: { template: '<div><slot /></div>' } } } });
async function openTab(api: YawbleApi) {
  const w = mountIt(api);
  await flushPromises();
  await w.find('[data-test=manage-tab-programs]').trigger('click');
  await flushPromises();
  return w;
}

afterEach(() => { stopConfirmStubs(); applyRemoteAccess('full'); document.body.innerHTML = ''; });

describe('Team settings > Programs', () => {
  it('is a tab after Scripts that lists the team\'s programs with no Team picker, asking for that team only', async () => {
    const { api, calls } = fakeApi(answers(() => [entry()]));
    const w = await openTab(api);
    const ids = w.findAll('[data-test=manage-tabs] button').map((b) => b.attributes('data-test'));
    expect(ids.indexOf('manage-tab-programs')).toBe(ids.indexOf('manage-tab-scripts') + 1);
    expect(w.find('[data-test=team-programs-tab]').exists()).toBe(true);
    expect(w.find('[data-test=tasks-team]').exists()).toBe(false);
    expect(w.find('[data-test=task-release] [data-test=task-command]').text()).toBe('node release.mjs');
    expect(calls.filter((c) => c.method === 'tasks.list').every((c) => c.params.teamId === 'tm3')).toBe(true);
    expect(calls.some((c) => c.method === 'tasks.list')).toBe(true);
  });

  it('the all-teams panel keeps its Team picker', async () => {
    const { api } = fakeApi(answers(() => []));
    const w = mount(TasksPanel, { props: { api, teams: [team] } });
    await flushPromises();
    expect(w.find('[data-test=tasks-team]').exists()).toBe(true);
  });

  it('Always allow, Run now and Revoke call the same routes with that team', async () => {
    stubConfirm(() => true);
    const { api, calls } = fakeApi(answers(() => [entry()]));
    const w = await openTab(api);
    const row = () => w.find('[data-test=task-release]');
    await row().find('[data-test=task-always-switch]').trigger('click');
    await flushPromises();
    await row().find('[data-test=task-always-confirm]').trigger('click');
    await flushPromises();
    await row().find('[data-test=task-run-now]').trigger('click');
    await flushPromises();
    await row().find('[data-test=task-revoke]').trigger('click');
    await flushPromises();
    const sent = (m: string) => calls.filter((c) => c.method === m).map((c) => c.params);
    expect(sent('tasks.alwaysAllow')).toEqual([{ teamId: 'tm3', name: 'release' }, { teamId: 'tm3', name: 'release', on: true, key: 'k1' }]);
    expect(sent('tasks.runNow')).toEqual([{ teamId: 'tm3', name: 'release' }]);
    expect(sent('tasks.delete')).toEqual([{ teamId: 'tm3', name: 'release' }]);
  });

  it('a read-only remote view hides Always allow and holds Run now for an entry the person never confirmed', async () => {
    applyRemoteAccess('read');
    const { api } = fakeApi(answers(() => [entry({ confirmed: false })]));
    const w = await openTab(api);
    expect(w.find('[data-test=task-always]').exists()).toBe(false);
    expect(w.find('[data-test=task-run-now]').attributes('disabled')).toBeDefined();
  });

  it('the entry line shows the stored description over the request\'s reason, and the reason only without one', async () => {
    const asked = { origin: 'request' as const, askedBy: 'manager', reason: 'Ship the build' };
    const { api } = fakeApi(answers(() => [
      entry({ ...asked }, { description: 'Builds and signs the release' }),
      entry({ ...asked, id: 2 }, { name: 'plain' }),
    ]));
    const w = await openTab(api);
    expect(w.find('[data-test=task-release] [data-test=task-asked]').text()).toBe('Builds and signs the release');
    const plain = w.find('[data-test=task-plain] [data-test=task-asked]').text();
    expect(plain).toContain('Asked by');
    expect(plain).toContain('Ship the build');
  });
});
