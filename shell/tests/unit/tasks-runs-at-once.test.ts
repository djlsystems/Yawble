// @vitest-environment happy-dom
// A program's "Runs at once" (the core's runsAtOnce, default 1): the program dialog shows it with one help line, a new
// entry or one left at 1 sends no field, a raised one sends the number, an entry's own number is shown and can go back
// to 1, the box goes from 1 to 16 (the core's range), and anything but a whole number from 1 to 16 holds Save. The entry says "Runs up to N at once" when above 1.
// Recent runs say which run covers a folded request instead of "queued". Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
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

const teams = [{ id: 3, name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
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

describe('a program\'s Runs at once', () => {
  it('a new entry shows 1 and its help line, and saves without the field', async () => {
    const { api, calls } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    expect(valueOf(w, '[data-test=task-runs-at-once]')).toBe('1');
    expect(w.find('[data-test=task-runs-at-once]').attributes('min')).toBe('1');
    expect(w.find('[data-test=task-runs-at-once]').attributes('max')).toBe('16');
    expect(w.find('[data-test=task-runs-at-once-help]').text()).toBe('Raise it only when the task\'s runs are independent of each other.');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('runsAtOnce');
  });

  it('raised to 3, it saves runsAtOnce 3', async () => {
    const { api, calls } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    await w.find('[data-test=task-runs-at-once]').setValue('3');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ runsAtOnce: 3 });
  });

  it('raised to 16, the most the core takes, it saves runsAtOnce 16', async () => {
    const { api, calls } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    await w.find('[data-test=task-runs-at-once]').setValue('16');
    await flushPromises();
    expect(w.find('[data-test=task-runs-at-once-problem]').exists()).toBe(false);
    await save(w);
    expect(lastSave(calls)).toMatchObject({ runsAtOnce: 16 });
  });

  it('the (i) tip still says 1 runs them one at a time', async () => {
    const { api } = setup([]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await openNew(w);
    await w.find('[data-test=tip-runs-at-once]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=tip-runs-at-once-text]').text()).toContain('1 runs them one at a time, the others waiting their turn.');
  });

  it('an entry with 2 shows 2 and says so on its row; set back to 1 it sends 1', async () => {
    const { api, calls } = setup([info({ ...baseDef, runsAtOnce: 2 })]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.find('[data-test=task-runs-at-once-text]').text()).toBe('Runs up to 2 at once.');
    await openEntry(w);
    expect(valueOf(w, '[data-test=task-runs-at-once]')).toBe('2');
    await w.find('[data-test=task-runs-at-once]').setValue('1');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ runsAtOnce: 1 });
  });

  it('read beside the definition when the core sends it there', async () => {
    const { api } = setup([info(baseDef, { runsAtOnce: 4 })]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.find('[data-test=task-runs-at-once-text]').text()).toBe('Runs up to 4 at once.');
    await openEntry(w);
    expect(valueOf(w, '[data-test=task-runs-at-once]')).toBe('4');
  });

  it('an entry from an older core (no runsAtOnce): 1, nothing said on its row, nothing sent', async () => {
    const { api, calls } = setup([info(baseDef)]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.find('[data-test=task-runs-at-once-text]').exists()).toBe(false);
    await openEntry(w);
    expect(valueOf(w, '[data-test=task-runs-at-once]')).toBe('1');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('runsAtOnce');
  });

  for (const bad of ['0', '-1', '1.5', '', '17', '100']) {
    it(`"${bad}" is not saved: Save is held and the field says why`, async () => {
      const { api, calls } = setup([]);
      const w = mount(TasksPanel, { props: { api, teams } });
      await flushPromises();
      await openNew(w);
      await w.find('[data-test=task-runs-at-once]').setValue(bad);
      await flushPromises();
      expect(w.find('[data-test=task-runs-at-once-problem]').text()).toBe('Runs at once is a whole number from 1 to 16.');
      expect((w.find('[data-test=task-save]').element as HTMLButtonElement).disabled).toBe(true);
      expect(calls.some((c) => c.method === 'tasks.save')).toBe(false);
    });
  }
});

describe('Recent runs: a request covered by another run', () => {
  const run = (over: Partial<TaskRun>): TaskRun => ({
    id: 60, task: 'test-ref', teamId: 3, state: 'queued', startedAt: '2026-12-08T10:00:00Z', endedAt: null, commit: null, headAfter: null, definitionHash: null,
    filesHash: null, program: 'pwsh', exitCode: null, timedOut: false, killedBy: null, outputBytes: null, truncated: false, logPath: null, dirtyAfter: null,
    askId: null, requestedBy: null, missingEnv: null, ...over,
  });

  it('says which run covers it and how, for both relations; one without coveredBy says what it said before', async () => {
    const runs = [
      run({ id: 60, coveredBy: { runId: 59, relation: 'ancestor', commit: '1111111aaaa', coveringCommit: '2222222bbbb' } }),
      run({ id: 61, coveredBy: { runId: 59, relation: 'same', commit: null, coveringCommit: null } }),
      run({ id: 62, coveredBy: null }),
    ];
    const plain = setup([], [runs[2]]);
    const before = mount(TasksPanel, { props: { api: plain.api, teams } });
    await flushPromises();
    const plainText = before.find('[data-test=task-run-62] [data-test=run-state]').text();

    const { api } = setup([], runs);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.find('[data-test=task-run-60] [data-test=run-state]').text()).toBe('Covered by run 59 (1111111 is an ancestor of 2222222)');
    expect(w.find('[data-test=task-run-61] [data-test=run-state]').text()).toBe('Covered by run 59 (same task and values)');
    expect(w.find('[data-test=task-run-62] [data-test=run-state]').text()).toBe(plainText);
  });

  it('an entry\'s waiting run covered by another says so, not that it waits', async () => {
    const r = run({ id: 60, coveredBy: { runId: 59, relation: 'same', commit: null, coveringCommit: null } });
    const { api } = setup([info(baseDef, { queuedRunIds: [60] })], [r]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.find('[data-test=task-queued-60] [data-test=task-queued-text]').text()).toBe('Allowed: covered by run 59 (same task and values), so it gets that run\'s result');
  });
});
