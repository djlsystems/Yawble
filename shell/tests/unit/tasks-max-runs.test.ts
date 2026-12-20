// @vitest-environment happy-dom
// A program's cap on runs per deliverable (the core's maxRunsPerDeliverable): the dialog shows the field with a tip, empty sends nothing,
// 1 to 100 is sent, anything else holds Save, an entry's own cap is shown and kept, and inputs and reusePassedOf the form does not offer are kept. Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { isProxy } from 'vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import type { HostTaskDef, HostTaskInfo, TaskRun } from '../../src/shared/coreTypes';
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
const baseDef: HostTaskDef = { name: 'test-ref', repo: 'main', program: 'pwsh', args: ['-File', 'scripts/test.ps1'], workdir: '.', timeoutSeconds: 1800, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false };
const info = (def: HostTaskDef, over: Partial<HostTaskInfo> = {}): HostTaskInfo => ({
  id: 1, def, commandLine: 'pwsh -File scripts/test.ps1', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-08T10:00:00Z', updatedBy: 'me', ...over,
});
const preview = () => ({ problem: null, programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], commandLineOnly: false });

function setup(tasks: HostTaskInfo[], runs: TaskRun[] = []) {
  return fakeApi({
    'tasks.list': () => ({ tasks, repos: ['main'] }),
    'tasks.runs': () => runs,
    'tasks.asks': () => [],
    'tasks.preview': preview,
    'tasks.save': () => ({ ok: true, id: 1 }),
    'integrations.connections': () => [],
  });
}
const lastSave = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'tasks.save').at(-1)!.params.def;
const valueOf = (w: ReturnType<typeof mount>, sel: string) => (w.find(sel).element as HTMLInputElement).value;

async function openNew(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-add]').trigger('click');
  await flushPromises();
  await w.find('[data-test=task-program]').setValue('pwsh');
  await flushPromises();
}
async function openEntry(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-advanced]').trigger('click');
  await flushPromises();
}
async function save(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-save]').trigger('click');
  await flushPromises();
}
describe('the cap on runs per deliverable of a program', () => {
  it('a new entry shows an empty box with a tip, and saves without the field', async () => {
    const { api, calls } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    expect(valueOf(w, '[data-test=task-max-runs]')).toBe('');
    expect(w.find('[data-test=task-max-runs]').attributes('max')).toBe('100');
    await w.find('[data-test=tip-max-runs]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=tip-max-runs-text]').text()).toContain('only your yes runs it');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('maxRunsPerDeliverable');
  });

  it('3 and 100 are sent; 0, 101 and a fraction hold Save with a problem line', async () => {
    const { api, calls } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    for (const bad of ['0', '101', '-2', '1.5']) {
      await w.find('[data-test=task-max-runs]').setValue(bad);
      await flushPromises();
      expect(w.find('[data-test=task-max-runs-problem]').text()).toContain('1 to 100');
      expect(w.find('[data-test=task-save]').attributes('disabled')).toBeDefined();
    }
    await w.find('[data-test=task-max-runs]').setValue('100');
    await flushPromises();
    expect(w.find('[data-test=task-max-runs-problem]').exists()).toBe(false);
    await w.find('[data-test=task-max-runs]').setValue('3');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ maxRunsPerDeliverable: 3 });
  });

  it('an entry shows its cap, keeps its inputs and reusePassedOf, and clearing the cap leaves it out', async () => {
    const { api, calls } = setup([info({ ...baseDef, maxRunsPerDeliverable: 2, inputs: ['core/**'], reusePassedOf: ['suite'] })]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openEntry(w);
    expect(valueOf(w, '[data-test=task-max-runs]')).toBe('2');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ maxRunsPerDeliverable: 2, inputs: ['core/**'], reusePassedOf: ['suite'] });
    await openEntry(w);
    await w.find('[data-test=task-max-runs]').setValue('');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('maxRunsPerDeliverable');
    expect(lastSave(calls)).toMatchObject({ inputs: ['core/**'] });
  });

  it('an entry with a parameter saves a plain object the bridge can clone (no Vue proxies)', async () => {
    const { api, calls } = setup([info({ ...baseDef, args: ['-Ref', '{commit}'], params: [{ name: 'commit', kind: 'commit' }], inputs: ['shell/**'] })]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openEntry(w);
    await w.find('[data-test=task-max-runs]').setValue('1');
    await save(w);
    const def = lastSave(calls);
    expect(isProxy(def.params)).toBe(false);
    expect(isProxy(def.inputs)).toBe(false);
    expect(() => structuredClone(def)).not.toThrow();
    expect(def).toMatchObject({ maxRunsPerDeliverable: 1, params: [{ name: 'commit', kind: 'commit' }], inputs: ['shell/**'] });
  });
});

