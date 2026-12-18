// @vitest-environment happy-dom
// A program's "Different command on…": the program dialog offers it as a Modal (no inline fields), a program with none
// saves without the field, the commands set in the dialog are saved with the program, a program with only other systems'
// commands can be saved with no main program, and clearing them sends an empty set. Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import type { HostTaskDef, HostTaskInfo } from '../../src/shared/coreTypes';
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
const baseDef: HostTaskDef = { name: 'build', repo: 'main', program: 'fake-tool', args: ['one'], workdir: '.', timeoutSeconds: 600, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false };
const info = (def: HostTaskDef): HostTaskInfo => ({
  id: 1, def, commandLine: 'fake-tool one', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: 'C:\\fake-tool.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-08T10:00:00Z', updatedBy: 'me',
});
const preview = () => ({ problem: null, programResolved: 'C:\\fake-tool.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], commandLineOnly: false });

function setup(tasks: HostTaskInfo[]) {
  return fakeApi({
    'tasks.list': () => ({ tasks, repos: ['main'] }),
    'tasks.runs': () => [],
    'tasks.asks': () => [],
    'tasks.preview': preview,
    'tasks.save': () => ({ ok: true, id: 1 }),
    'integrations.connections': () => [],
  });
}
const lastSave = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'tasks.save').at(-1)!.params.def;

async function openEntry(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-advanced]').trigger('click');
  await flushPromises();
}
async function mountEntry(def: HostTaskDef) {
  const { api, calls } = setup([info(def)]);
  const w = mount(TasksPanel, { props: { api, teams } });
  await flushPromises();
  await openEntry(w);
  return { w, calls };
}
async function save(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-save]').trigger('click');
  await flushPromises();
}

describe('a program\'s Different command on…', () => {
  it('is a button that opens a dialog; nothing is set inline, and a program with none saves without the field', async () => {
    const { w, calls } = await mountEntry(baseDef);
    expect(w.find('[data-test=task-os-open]').exists()).toBe(true);
    expect(w.find('[data-test=os-windows-program]').exists()).toBe(false);
    await save(w);
    expect(lastSave(calls).osCommands).toBeUndefined();
  });

  it('saves the commands set in the dialog, blank systems left out, and shows them in the form', async () => {
    const { w, calls } = await mountEntry(baseDef);
    await w.find('[data-test=task-os-open]').trigger('click');
    await w.find('[data-test=os-linux-program]').setValue('fake-l');
    await w.find('[data-test=os-linux-args]').setValue('a\n\nb');
    await w.find('[data-test=os-apply]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=os-linux-program]').exists()).toBe(false);
    expect(w.find('[data-test=task-os-summary]').text()).toBe('Linux: fake-l a b');
    await save(w);
    expect(lastSave(calls).osCommands).toEqual({ linux: { program: 'fake-l', args: ['a', 'b'] } });
  });

  it('holds Done while a system has arguments but no program, and Cancel changes nothing', async () => {
    const { w, calls } = await mountEntry(baseDef);
    await w.find('[data-test=task-os-open]').trigger('click');
    await w.find('[data-test=os-macos-args]').setValue('x');
    expect(w.find('[data-test=os-macos-problem]').exists()).toBe(true);
    expect((w.find('[data-test=os-apply]').element as HTMLButtonElement).disabled).toBe(true);
    await w.find('[data-test=os-cancel]').trigger('click');
    await save(w);
    expect(lastSave(calls).osCommands).toBeUndefined();
  });

  it('an entry\'s own commands are shown, a program with no main command can be saved, and clearing them sends an empty set', async () => {
    const { w, calls } = await mountEntry({ ...baseDef, program: '', args: [], osCommands: { windows: { program: 'fake.cmd', args: [] } } });
    expect(w.find('[data-test=task-os-summary]').text()).toBe('Windows: fake.cmd');
    expect((w.find('[data-test=task-save]').element as HTMLButtonElement).disabled).toBe(false);
    await w.find('[data-test=task-os-open]').trigger('click');
    expect((w.find('[data-test=os-windows-program]').element as HTMLInputElement).value).toBe('fake.cmd');
    await w.find('[data-test=os-windows-program]').setValue('');
    await w.find('[data-test=os-apply]').trigger('click');
    await flushPromises();
    expect((w.find('[data-test=task-save]').element as HTMLButtonElement).disabled).toBe(true); // no command left at all
    await w.find('[data-test=task-program]').setValue('fake-tool');
    await save(w);
    expect(lastSave(calls).osCommands).toEqual({});
  });
});
