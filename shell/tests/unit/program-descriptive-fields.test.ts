// @vitest-environment happy-dom
// A program's files it reads (inputs) and descriptive fields (usual duration, results file, prints progress, exit codes): the
// Advanced form edits, saves, clears and keeps them, the approval dialog shows each one that is set, and a program card in
// Settings > Programs is titled with the program's name. Fakes only.
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import TaskAskCard from '../../src/renderer/src/components/TaskAskCard.vue';
import type { HostTaskDef, HostTaskInfo, IntegrationAsk } from '../../src/shared/coreTypes';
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
const baseDef: HostTaskDef = { name: 'desktop-e2e-ref', repo: 'main', program: 'pwsh', args: ['-File', 'scripts/test.ps1'], workdir: '.', timeoutSeconds: 1800, envNames: [], watch: [], pinMode: 'files', commandLineOnly: false };
const info = (def: HostTaskDef): HostTaskInfo => ({
  id: 1, def, commandLine: 'pwsh -File scripts/test.ps1', approval: 'asks', approvedAt: null, approvedCommit: null, approvedBy: null,
  programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], problem: null, runningRunId: null, pendingAskId: null, lastRun: null,
  updatedAt: '2026-12-08T10:00:00Z', updatedBy: 'me',
});
const preview = () => ({ problem: null, programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], commandLineOnly: false });
function setup(tasks: HostTaskInfo[]) {
  return fakeApi({
    'tasks.list': () => ({ tasks, repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [], 'tasks.preview': preview,
    'tasks.save': () => ({ ok: true, id: 1 }), 'integrations.connections': () => [],
  });
}
const lastSave = (calls: { method: string; params: any }[]) => calls.filter((c) => c.method === 'tasks.save').at(-1)!.params.def;
const valueOf = (w: ReturnType<typeof mount>, sel: string) => (w.find(sel).element as HTMLInputElement).value;
async function openEntry(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-advanced]').trigger('click');
  await flushPromises();
}
async function save(w: ReturnType<typeof mount>) {
  await w.find('[data-test=task-save]').trigger('click');
  await flushPromises();
}
async function entryWith(over: Partial<HostTaskDef>) {
  const s = setup([info({ ...baseDef, ...over })]);
  const w = mount(TasksPanel, { props: { api: s.api, teams } });
  await flushPromises();
  await openEntry(w);
  return { w, calls: s.calls };
}

describe('the program card', () => {
  it('is titled with the name, the command line is the secondary text', async () => {
    const { api } = setup([info(baseDef)]);
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    const card = w.find('[data-test=task-desktop-e2e-ref]');
    expect(card.find('[data-test=task-title]').text()).toBe('desktop-e2e-ref');
    expect(card.find('[data-test=task-command]').text()).toBe('pwsh -File scripts/test.ps1');
    expect(card.find('[data-test=task-command]').classes()).toContain('muted');
    expect(card.text()).not.toContain('named desktop-e2e-ref');
  });
});

describe('Files it reads (inputs)', () => {
  it('shows an entry\'s globs one per line, with a tip', async () => {
    const { w } = await entryWith({ inputs: ['shell/**', '!**/*.md'] });
    expect(valueOf(w, '[data-test=task-inputs]')).toBe('shell/**\n!**/*.md');
    await w.find('[data-test=tip-inputs]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=tip-inputs-text]').text()).toContain('whole tree');
  });

  it('saves what is typed, one glob per line, blank lines dropped', async () => {
    const { w, calls } = await entryWith({});
    expect(valueOf(w, '[data-test=task-inputs]')).toBe('');
    await w.find('[data-test=task-inputs]').setValue('core/**\n\n  !core/**/*.md  \n');
    await save(w);
    expect(lastSave(calls).inputs).toEqual(['core/**', '!core/**/*.md']);
  });

  it('clearing the box clears the inputs (the whole tree)', async () => {
    const { w, calls } = await entryWith({ inputs: ['core/**'] });
    await w.find('[data-test=task-inputs]').setValue('');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('inputs');
  });

  it('a description-only save keeps them', async () => {
    const { w, calls } = await entryWith({ inputs: ['core/**', '!core/docs/**'], reusePassedOf: ['suite'] });
    await w.find('[data-test=task-description]').setValue('Runs the end to end tests');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ description: 'Runs the end to end tests', inputs: ['core/**', '!core/docs/**'], reusePassedOf: ['suite'] });
  });

  it('a glob outside the repository holds Save', async () => {
    const { w } = await entryWith({});
    for (const bad of ['../x/**', '/etc/**', 'C:/x', 'a\\b']) {
      await w.find('[data-test=task-inputs]').setValue(bad);
      await flushPromises();
      expect(w.find('[data-test=task-inputs-problem]').exists()).toBe(true);
      expect(w.find('[data-test=task-save]').attributes('disabled')).toBeDefined();
    }
    await w.find('[data-test=task-inputs]').setValue('x/**');
    await flushPromises();
    expect(w.find('[data-test=task-inputs-problem]').exists()).toBe(false);
  });
});

describe('the descriptive fields of the form', () => {
  it('a new-looking entry saves none of them when left empty', async () => {
    const { w, calls } = await entryWith({});
    await save(w);
    const def = lastSave(calls);
    for (const k of ['usualDurationSec', 'resultsFile', 'printsProgress', 'exitCodes']) expect(def).not.toHaveProperty(k);
  });

  it('shows the entry\'s values: the usual duration in minutes', async () => {
    const { w } = await entryWith({ usualDurationSec: 720, resultsFile: 'results/junit.xml', printsProgress: false, exitCodes: '0 passed, 1 failed' });
    expect(valueOf(w, '[data-test=task-usual-minutes]')).toBe('12');
    expect(valueOf(w, '[data-test=task-results-file]')).toBe('results/junit.xml');
    expect(valueOf(w, '[data-test=task-prints-progress]')).toBe('no');
    expect(valueOf(w, '[data-test=task-exit-codes]')).toBe('0 passed, 1 failed');
    for (const t of ['usual', 'results-file', 'prints-progress', 'exit-codes']) expect(w.find(`[data-test=tip-${t}]`).exists()).toBe(true);
  });

  it('the usual duration is sent in seconds; 0, a day and a bit, and words hold Save', async () => {
    const { w, calls } = await entryWith({});
    for (const bad of ['0', '1441', '-3']) {
      await w.find('[data-test=task-usual-minutes]').setValue(bad);
      await flushPromises();
      expect(w.find('[data-test=task-usual-problem]').exists()).toBe(true);
      expect(w.find('[data-test=task-save]').attributes('disabled')).toBeDefined();
    }
    await w.find('[data-test=task-usual-minutes]').setValue('1440');
    await flushPromises();
    expect(w.find('[data-test=task-usual-problem]').exists()).toBe(false);
    await w.find('[data-test=task-usual-minutes]').setValue('1.5');
    await save(w);
    expect(lastSave(calls).usualDurationSec).toBe(90);
  });

  it('the results file is saved trimmed; an absolute path, .. and a backslash hold Save; over 200 characters too', async () => {
    const { w, calls } = await entryWith({});
    for (const bad of ['/abs/r.xml', 'C:/r.xml', '../r.xml', 'a\\r.xml', 'x'.repeat(201)]) {
      await w.find('[data-test=task-results-file]').setValue(bad);
      await flushPromises();
      expect(w.find('[data-test=task-results-file-problem]').exists()).toBe(true);
      expect(w.find('[data-test=task-save]').attributes('disabled')).toBeDefined();
    }
    await w.find('[data-test=task-results-file]').setValue('  out/*.trx ');
    await save(w);
    expect(lastSave(calls).resultsFile).toBe('out/*.trx');
  });

  it('prints progress sends true or false, and Unknown leaves it out', async () => {
    const { w, calls } = await entryWith({ printsProgress: true });
    expect(valueOf(w, '[data-test=task-prints-progress]')).toBe('yes');
    await save(w);
    expect(lastSave(calls).printsProgress).toBe(true);
    await openEntry(w);
    await w.find('[data-test=task-prints-progress]').setValue('no');
    await save(w);
    expect(lastSave(calls).printsProgress).toBe(false);
    await openEntry(w);
    await w.find('[data-test=task-prints-progress]').setValue('');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('printsProgress');
  });

  it('exit codes are saved trimmed, emptied they are left out, and over 500 characters hold Save', async () => {
    const { w, calls } = await entryWith({ exitCodes: '0 ok' });
    await w.find('[data-test=task-exit-codes]').setValue('x'.repeat(501));
    await flushPromises();
    expect(w.find('[data-test=task-exit-codes-problem]').text()).toContain('500');
    expect(w.find('[data-test=task-save]').attributes('disabled')).toBeDefined();
    await w.find('[data-test=task-exit-codes]').setValue(' 0 passed, 1 failed ');
    await save(w);
    expect(lastSave(calls).exitCodes).toBe('0 passed, 1 failed');
    await openEntry(w);
    await w.find('[data-test=task-exit-codes]').setValue('');
    await save(w);
    expect(lastSave(calls)).not.toHaveProperty('exitCodes');
  });

  it('a description-only save keeps all four', async () => {
    const { w, calls } = await entryWith({ usualDurationSec: 600, resultsFile: 'r.xml', printsProgress: true, exitCodes: '0 ok' });
    await w.find('[data-test=task-description]').setValue('x');
    await save(w);
    expect(lastSave(calls)).toMatchObject({ usualDurationSec: 600, resultsFile: 'r.xml', printsProgress: true, exitCodes: '0 ok' });
  });
});

describe('the approval dialog', () => {
  const ask = (detail: Record<string, unknown>): IntegrationAsk => ({
    id: 5, at: '2026-12-20T10:00:00Z', integration: 'tasks', teamId: 'tm3', member: 'Wren', command: 'x', reason: 'to test', deliverable: 'D1', task: true, taskName: 'suite',
    detail: { commit: 'abcdef1234567890', program: 'C:\\pwsh.exe', workdir: 'C:\\repo', args: [], timeout_s: 600, env_names: [], pin_mode: 'files', pinned: [], warnings: [], standingApproval: false, ...detail },
  } as IntegrationAsk);
  const shown = (detail: Record<string, unknown>) => mount(TaskAskCard, { props: { ask: ask(detail), team: 'ops' } });

  it('shows each field that is set', () => {
    const w = shown({ inputs: ['shell/**', '!**/*.md'], usualDurationSec: 720, resultsFile: 'results/junit.xml', printsProgress: true, exitCodes: '0 passed, 1 tests failed' });
    expect(w.findAll('[data-test=task-ask-input]').map((e) => e.text())).toEqual(['shell/**', '!**/*.md']);
    expect(w.find('[data-test=task-ask-usual]').text()).toBe('about 12 minutes');
    expect(w.find('[data-test=task-ask-results-file]').text()).toBe('results/junit.xml');
    expect(w.find('[data-test=task-ask-prints-progress]').text()).toBe('Yes');
    expect(w.find('[data-test=task-ask-exit-codes]').text()).toBe('0 passed, 1 tests failed');
  });

  it('shows nothing for a field that is not set, but prints progress "No" when it is false', () => {
    const none = shown({});
    for (const t of ['inputs', 'usual', 'results-file', 'prints-progress', 'exit-codes']) expect(none.find(`[data-test=task-ask-${t}]`).exists()).toBe(false);
    const no = shown({ printsProgress: false, inputs: [], usualDurationSec: null, exitCodes: '' });
    expect(no.find('[data-test=task-ask-prints-progress]').text()).toBe('No');
    for (const t of ['inputs', 'usual', 'exit-codes']) expect(no.find(`[data-test=task-ask-${t}]`).exists()).toBe(false);
  });

  it('says a short duration in seconds and a minute in the singular', () => {
    expect(shown({ usualDurationSec: 30 }).find('[data-test=task-ask-usual]').text()).toBe('30 seconds');
    expect(shown({ usualDurationSec: 60 }).find('[data-test=task-ask-usual]').text()).toBe('about 1 minute');
  });
});
