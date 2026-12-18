// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AlwaysAllowAnswer, HostTaskInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answers: Record<string, (params: any) => unknown>) {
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
  };
  return { api, calls };
}

const teams = [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
const entry = (approval: HostTaskInfo['approval'], extra: Partial<HostTaskInfo> = {}): HostTaskInfo => ({
  id: 1, def: { name: 'release', repo: 'main', program: 'node', args: ['scripts/release-platform.mjs'], workdir: '.', timeoutSeconds: 900, envNames: [], watch: ['scripts/lib/**'], pinMode: 'files', commandLineOnly: false,
    envFromConnections: [{ name: 'GH_TOKEN', connectionId: '7', field: 'githubToken', connectionName: 'Release keys (Mac)' }] },
  commandLine: 'node scripts/release-platform.mjs', approval, approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: 'C:\\node.exe', commit: 'abcdef1234567890', pinned: ['scripts/release-platform.mjs'], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-02T19:00:00Z', updatedBy: 'me', allowed: true, ...extra,
});
const cover = (key: string, commit = 'abcdef12'): AlwaysAllowAnswer => ({
  on: false, changed: false, key,
  covers: {
    lines: [
      'The command: node scripts/release-platform.mjs',
      `Where: the repository main, on main at commit ${commit}`,
      `The script: scripts/release-platform.mjs as it is at commit ${commit}`,
      `Extra files: scripts/lib/sign.mjs as they are at commit ${commit}`,
      "A secret: GH_TOKEN from the field githubToken of your Connection 'Release keys (Mac)'",
      'A change to any of these asks you again. Replacing a value inside a Connection does not.',
    ],
    command: 'node scripts/release-platform.mjs', commit, scripts: ['scripts/release-platform.mjs'], files: ['scripts/lib/sign.mjs'],
    secrets: [{ env: 'GH_TOKEN', connection: 'Release keys (Mac)', field: 'githubToken' }],
  },
});

afterEach(() => applyRemoteAccess('full'));

describe('Programs agents may run: the Always allow switch', () => {
  it('sits beside Revoke; turning it on shows exactly what it covers first, and confirming turns it on without a run', async () => {
    const list = [entry('asks')];
    const { api, calls } = fakeApi({
      'tasks.list': () => ({ tasks: [...list], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
      'tasks.alwaysAllow': (p) => {
        if (p.on === true) { list[0] = entry('always'); return { ...cover('k1'), on: true }; }
        return cover('k1');
      },
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    const row = w.find('[data-test=task-release]');
    const buttons = row.findAll('header > button, header > label').map((b) => b.attributes('data-test'));
    expect(buttons.slice(-2)).toEqual(['task-always', 'task-revoke']);
    const toggle = row.find('[data-test=task-always-switch]');
    expect(toggle.attributes('role')).toBe('switch');
    expect((toggle.element as HTMLInputElement).checked).toBe(false);
    expect(row.find('[data-test=task-always]').text()).toBe('Always allow');

    await toggle.trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'tasks.alwaysAllow').map((c) => c.params)).toEqual([{ teamId: 'tm3', name: 'release' }]);
    const shown = w.find('[data-test=task-always-cover]');
    expect(shown.find('[data-test=task-always-cover-intro]').text()).toBe('Always allow lets agents run it without asking you, as long as all of this stays the same:');
    expect(shown.findAll('[data-test=task-always-line]').map((l) => l.text())).toEqual(cover('k1').covers!.lines);
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(false); // nothing is on yet

    await shown.find('[data-test=task-always-confirm]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'tasks.alwaysAllow').at(-1)!.params).toEqual({ teamId: 'tm3', name: 'release', on: true, key: 'k1' });
    expect(calls.some((c) => c.method === 'tasks.runNow')).toBe(false);
    expect(w.find('[data-test=tasks-notice]').text()).toBe('Always allowed for this team. Nothing ran.');
    expect(w.find('[data-test=task-always-cover]').exists()).toBe(false);
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(true);
    expect(w.find('[data-test=task-approval]').text()).toBe('Always allowed');
  });

  it('Cancel stores nothing; a cover that changed before confirming is shown again and nothing is turned on', async () => {
    let shownKey = 'k1';
    const { api, calls } = fakeApi({
      'tasks.list': () => ({ tasks: [entry('always-but-changed')], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
      'tasks.alwaysAllow': (p) => {
        if (p.on === true) { shownKey = 'k2'; return { ...cover('k2', '99998888'), on: false, changed: true }; }
        return cover(shownKey);
      },
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    // Always allow that no longer covers what would run is off: you are asked the next time.
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(false);
    await w.find('[data-test=task-always-switch]').trigger('click');
    await flushPromises();
    await w.find('[data-test=task-always-cancel]').trigger('click');
    expect(w.find('[data-test=task-always-cover]').exists()).toBe(false);
    expect(calls.filter((c) => c.method === 'tasks.alwaysAllow' && c.params.on !== undefined)).toEqual([]);

    await w.find('[data-test=task-always-switch]').trigger('click');
    await flushPromises();
    await w.find('[data-test=task-always-confirm]').trigger('click');
    await flushPromises();
    const again = w.find('[data-test=task-always-cover]');
    expect(again.find('[data-test=task-always-cover-intro]').text()).toBe('What would run changed since you looked, so nothing was turned on. Always allow would now cover:');
    expect(again.text()).toContain('at commit 99998888');
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(false);
    await again.find('[data-test=task-always-confirm]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.params?.on === true).map((c) => c.params.key)).toEqual(['k1', 'k2']); // the new cover is the one confirmed
  });

  it('turning it off asks before each run again, without showing a cover', async () => {
    const list = [entry('always')];
    const { api, calls } = fakeApi({
      'tasks.list': () => ({ tasks: [...list], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
      'tasks.alwaysAllow': (p) => { if (p.on === false) list[0] = entry('asks'); return { on: false }; },
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(true);
    await w.find('[data-test=task-always-switch]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'tasks.alwaysAllow').map((c) => c.params)).toEqual([{ teamId: 'tm3', name: 'release', on: false }]);
    expect(w.find('[data-test=task-always-cover]').exists()).toBe(false);
    expect(w.find('[data-test=tasks-notice]').text()).toBe('You are asked before each run of it.');
    expect(w.find('[data-test=task-approval]').text()).toBe('You are asked each time');
  });

  it('a read-only (Visitor) view does not show the switch; a full view does', async () => {
    const { api } = fakeApi({ 'tasks.list': () => ({ tasks: [entry('always')], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [] });
    applyRemoteAccess('read');
    const read = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(read.find('[data-test=task-revoke]').exists()).toBe(true);
    expect(read.find('[data-test=task-always]').exists()).toBe(false);
    applyRemoteAccess('full');
    await flushPromises();
    expect(read.find('[data-test=task-always]').exists()).toBe(true);
  });

  it('the core refusing it is said in its words and nothing is shown as on', async () => {
    const { api } = fakeApi({
      'tasks.list': () => ({ tasks: [entry('asks')], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [],
      'tasks.alwaysAllow': () => { throw new Error('Always allow cannot be turned on: the checkout has no commit'); },
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await w.find('[data-test=task-always-switch]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=tasks-error]').text()).toContain('Always allow cannot be turned on: the checkout has no commit');
    expect(w.find('[data-test=task-always-cover]').exists()).toBe(false);
    expect((w.find('[data-test=task-always-switch]').element as HTMLInputElement).checked).toBe(false);
  });
});
