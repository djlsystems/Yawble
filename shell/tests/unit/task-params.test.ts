// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TaskAskCard from '../../src/renderer/src/components/TaskAskCard.vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import {
  alwaysAllowParamsLine, markedArgs, orList, paramKindWords, paramsOf, paramValueShort, runValuesText,
} from '../../src/renderer/src/programAsks';
import type { HostTaskInfo, IntegrationAsk, TaskAskDetail, TaskParam, TaskRun } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A program with checked parameters (commit, int, choice): its request shows the command with each value filled in and
// marked, and one plain line on what Always allow lets the team do; the Tasks list keeps one entry for it, with each
// run's values. A program without parameters looks as before.

const SHA = '1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d7e8f9a0b';
const commit: TaskParam = { name: 'commit', kind: 'commit' };
const jobs: TaskParam = { name: 'jobs', kind: 'int', min: 1, max: 8 };
const config: TaskParam = { name: 'config', kind: 'choice', choices: ['debug', 'release'] };

const detail = (over: Partial<TaskAskDetail> = {}): TaskAskDetail => ({
  commit: 'abcdef1234567890', program: 'C:\\Program Files\\PowerShell\\7\\pwsh.exe', workdir: 'Z:\\work\\site', args: ['-File', 'scripts/test-ref.ps1', '-Ref', SHA],
  timeout_s: 600, env_names: [], pin_mode: 'files', pinned: ['scripts/test-ref.ps1'], warnings: [], standingApproval: false,
  asker: 'manager', origin: 'person', confirmed: true, place: 'repo', repo: 'main', branch: 'main', scripts: ['scripts/test-ref.ps1'], secrets: [], ...over,
});
const ask = (d: Partial<TaskAskDetail> = {}, over: Partial<IntegrationAsk> = {}): IntegrationAsk => ({
  id: 7, at: '2026-12-05T10:00:00Z', integration: 'task:test-ref', teamId: 'tm3', member: 'Site/Manager', command: 'task test-ref', reason: 'Test the commit of card 12.',
  deliverable: 'ENG-D0', task: true, taskName: 'test-ref', commit: 'abcdef1234567890', team: 'Site', asker: 'manager', detail: detail(d), ...over,
});

describe('the words of a parameter', () => {
  it('says what each kind takes, and a run\'s values in the order of the parameters', () => {
    expect(paramKindWords(commit)).toBe('a commit of the repository');
    expect(paramKindWords(jobs)).toBe('a whole number from 1 to 8');
    expect(paramKindWords(config)).toBe('one of debug or release');
    expect(orList(['a', 'b', 'c'])).toBe('a, b or c');
    expect(paramValueShort(commit, SHA)).toBe('1a2b3c4…');
    // A branch name, a short sha and a non-commit value are shown as they are.
    expect(paramValueShort(commit, 'team/site')).toBe('team/site');
    expect(paramValueShort(commit, '1a2b3c4')).toBe('1a2b3c4');
    expect(paramValueShort(jobs, '123456789012345')).toBe('123456789012345');
    expect(runValuesText({ jobs: '4', commit: SHA }, [commit, jobs])).toBe('commit 1a2b3c4…, jobs 4');
    expect(runValuesText({ extra: 'x' }, [])).toBe('extra x');
    expect(runValuesText(null, [commit])).toBe('');
    expect(runValuesText({}, [commit])).toBe('');
  });

  it('reads only well-formed parameters: an older core or an unknown kind gives none', () => {
    expect(paramsOf(undefined)).toEqual([]);
    expect(paramsOf(null)).toEqual([]);
    const odd = [commit, { name: '', kind: 'int' }, { name: 'free', kind: 'text' }] as unknown as TaskParam[];
    expect(paramsOf(odd)).toEqual([commit]);
  });

  it('the Always allow line: commit, int range, choice list, several at once, none', () => {
    expect(alwaysAllowParamsLine([commit])).toBe('Always allow lets the team run this on any commit it makes, as you.');
    expect(alwaysAllowParamsLine([jobs])).toBe('Always allow lets the team run this with any jobs in 1 to 8, as you.');
    expect(alwaysAllowParamsLine([config])).toBe('Always allow lets the team run this with any config in debug or release, as you.');
    expect(alwaysAllowParamsLine([jobs, commit])).toBe('Always allow lets the team run this on any commit it makes and with any jobs in 1 to 8, as you.');
    expect(alwaysAllowParamsLine([])).toBeNull();
  });

  it('marks the filled-in arguments by index in the order of the parameters, or by name; a bad index marks nothing', () => {
    const args = ['-Ref', SHA, '-Jobs', '4'];
    const byList = markedArgs(args, [commit, jobs], [1, 3]);
    expect(byList.map((a) => a.param?.name ?? null)).toEqual([null, 'commit', null, 'jobs']);
    const byName = markedArgs(args, [commit, jobs], { jobs: 3, commit: 1 });
    expect(byName.map((a) => a.param?.name ?? null)).toEqual([null, 'commit', null, 'jobs']);
    for (const bad of [[9], [-1], [1.5], ['1'] as unknown as number[]]) {
      expect(markedArgs(args, [commit], bad).every((a) => a.param === null)).toBe(true);
    }
    expect(markedArgs(args, [], [1]).every((a) => a.param === null)).toBe(true);
    expect(markedArgs(args, [commit], null).map((a) => a.text)).toEqual(args);
  });
});

describe('the request card of a program with a parameter', () => {
  it('shows the command filled in with the commit marked as a chip, its kind in title and aria-label', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ params: [commit], paramArgs: [3] }) } });
    const args = w.findAll('[data-test=task-ask-arg]');
    expect(args.map((a) => a.text())).toEqual(['-File', 'scripts/test-ref.ps1', '-Ref', 'commit: 1a2b3c4…']);
    const marked = args[3];
    expect(marked.attributes('data-param')).toBe('commit');
    expect(marked.attributes('title')).toBe(`The commit parameter, a commit of the repository: ${SHA}`);
    expect(marked.attributes('aria-label')).toBe(`The commit parameter, a commit of the repository: ${SHA}`);
    expect(w.findAll('[data-test=task-ask-param]')).toHaveLength(1);
    // The other arguments are not marked.
    expect(args.slice(0, 3).every((a) => a.attributes('data-param') === undefined)).toBe(true);
  });

  it('says in one plain line, before the answers, that Always allow covers any commit it makes', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ params: [commit], paramArgs: [3] }) } });
    const line = w.get('[data-test=task-ask-params-line]');
    expect(line.text()).toBe('Always allow lets the team run this on any commit it makes, as you.');
    const html = w.html();
    expect(html.indexOf('data-test="task-ask-params-line"')).toBeLessThan(html.indexOf('data-test="task-ask-buttons"'));
    expect(w.get('[data-test=task-ask-remembers]').text()).toBe(
      'Always allow remembers this command, what each parameter may take, and the contents of scripts/test-ref.ps1. If any of them changes, you are asked again.');
  });

  it('an int and a choice parameter: each marked with its value, the line names the range and the list', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ args: ['build', '--jobs', '4', 'release'], params: [jobs, config], paramArgs: { jobs: 2, config: 3 }, pinned: [] }) } });
    expect(w.findAll('[data-test=task-ask-param]').map((c) => c.text())).toEqual(['jobs: 4', 'config: release']);
    expect(w.findAll('[data-test=task-ask-arg]')[3].attributes('aria-label')).toBe('The config parameter, one of debug or release: release');
    expect(w.get('[data-test=task-ask-params-line]').text()).toBe('Always allow lets the team run this with any jobs in 1 to 8 and with any config in debug or release, as you.');
    expect(w.get('[data-test=task-ask-remembers]').text()).toBe('Always allow remembers this command and what each parameter may take. If either changes, you are asked again.');
  });

  it('reads the parameters sent beside the detail as well', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({}, { params: [commit], paramArgs: [3] }) } });
    expect(w.get('[data-test=task-ask-param]').text()).toBe('commit: 1a2b3c4…');
    expect(w.find('[data-test=task-ask-params-line]').exists()).toBe(true);
  });

  it('a program without parameters looks as before: no chip, no line, the same words', () => {
    for (const d of [{}, { params: [], paramArgs: [] }, { params: null, paramArgs: null }]) {
      const w = mount(TaskAskCard, { props: { ask: ask(d) } });
      expect(w.findAll('[data-test=task-ask-arg]').map((a) => a.text())).toEqual(['-File', 'scripts/test-ref.ps1', '-Ref', SHA]);
      expect(w.find('[data-test=task-ask-param]').exists()).toBe(false);
      expect(w.find('[data-test=task-ask-params-line]').exists()).toBe(false);
      expect(w.get('[data-test=task-ask-remembers]').text()).toBe(
        'Always allow remembers this exact command and the contents of scripts/test-ref.ps1. If either changes, you are asked again.');
    }
  });

  it('shows the agent\'s value as plain text, never as markup', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ args: ['<b>x</b>'], params: [config], paramArgs: [0] }) } });
    expect(w.get('[data-test=task-ask-param]').text()).toBe('config: <b>x</b>');
    expect(w.find('[data-test=task-ask-param] b').exists()).toBe(false);
  });
});

describe('the test names kind', () => {
  const tests: TaskParam = { name: 'tests', kind: 'names', max: 50 };
  const words = 'one or more test names joined by |: letters, digits, _ and ., each starting with a letter; at most 50 names and 4000 characters';

  it('is kept by paramsOf and says what it accepts, with the default 50 and a bad max falling back to it', () => {
    expect(paramsOf([tests])).toEqual([tests]);
    expect(paramKindWords(tests)).toBe(words);
    expect(paramKindWords({ name: 't', kind: 'names' })).toBe(words);
    expect(paramKindWords({ name: 't', kind: 'names', max: 7 })).toContain('at most 7 names');
    expect(paramKindWords({ name: 't', kind: 'names', max: 200 })).toContain('at most 200 names');
    for (const bad of [0, 201, 1.5, -3, null]) expect(paramKindWords({ name: 't', kind: 'names', max: bad })).toContain('at most 50 names');
  });

  it('the Always allow line says up to {max} test names as the parameter', () => {
    expect(alwaysAllowParamsLine([tests])).toBe('Always allow lets the team run this with any list of up to 50 test names as tests, as you.');
    expect(alwaysAllowParamsLine([commit, { name: 'tests', kind: 'names', max: 5 }])).toBe(
      'Always allow lets the team run this on any commit it makes and with any list of up to 5 test names as tests, as you.');
  });

  it('the request shows the value marked with its kind and limits, and the Always allow line', () => {
    const w = mount(TaskAskCard, { props: { ask: ask({ args: ['-Filter', 'A.B|C_d'], params: [tests], paramArgs: { tests: 1 }, pinned: [] }) } });
    const chip = w.get('[data-test=task-ask-param]');
    expect(chip.text()).toBe('tests: A.B|C_d');
    expect(w.findAll('[data-test=task-ask-arg]')[1].attributes('aria-label')).toBe(`The tests parameter, ${words}: A.B|C_d`);
    expect(w.get('[data-test=task-ask-params-line]').text()).toBe('Always allow lets the team run this with any list of up to 50 test names as tests, as you.');
  });

  it('the program page lists it under Takes, and Save keeps it', async () => {
    const withNames: HostTaskInfo = { ...testRef, def: { ...testRef.def, params: [tests] } };
    const { api, calls } = fakeApi({
      'tasks.list': () => ({ tasks: [withNames], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [], 'integrations.connections': () => [],
      'tasks.preview': () => ({ problem: null, programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], commandLineOnly: false }),
      'tasks.save': () => ({ ok: true, id: 1 }),
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.get('[data-test=task-test-ref] [data-test=task-params]').text()).toBe(`Takes: tests (${words})`);
    await w.get('[data-test=task-test-ref] [data-test=task-advanced]').trigger('click');
    await flushPromises();
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'tasks.save')!.params!.def).toMatchObject({ params: [tests] });
  });
});

function fakeApi(answers: Record<string, (params: Record<string, unknown> | undefined) => unknown>) {
  const calls: { method: string; params: Record<string, unknown> | undefined }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as never;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const teams = [{ id: 'tm3', name: 'ops', repoPath: null, members: 2, running: 0, queued: 0 }];
const runOf = (id: number, over: Partial<TaskRun> = {}): TaskRun => ({
  id, task: 'test-ref', teamId: 'tm3', state: 'done', startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:02:00Z', commit: 'abcdef1234567890', headAfter: null,
  definitionHash: null, filesHash: null, program: 'C:\\pwsh.exe', exitCode: 0, timedOut: false, killedBy: null, outputBytes: 10, truncated: false, logPath: null,
  dirtyAfter: null, askId: null, requestedBy: 'ops/Manager', missingEnv: null, ...over,
});
const runs = [
  runOf(42, { values: { commit: SHA }, exitCode: 1 }),
  runOf(41, { values: { commit: 'ffffeeeeddddccccbbbbaaaa9999888877776666' } }),
  runOf(40, { task: 'e2e', values: null }),
];
const testRef: HostTaskInfo = {
  id: 1, def: { name: 'test-ref', repo: 'main', program: 'pwsh', args: ['-File', 'scripts/test-ref.ps1', '-Ref', '{commit}'], workdir: '.', timeoutSeconds: 600,
    envNames: [], watch: [], pinMode: 'files', commandLineOnly: false, params: [commit] },
  commandLine: 'pwsh -File scripts/test-ref.ps1 -Ref {commit}', approval: 'always', approvedAt: '2026-12-05T09:00:00Z', approvedCommit: null, approvedBy: 'me',
  programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: ['scripts/test-ref.ps1'], warnings: [], problem: null, runningRunId: null, pendingAskId: null,
  lastRun: runs[0], updatedAt: '2026-12-05T09:00:00Z', updatedBy: null, origin: 'request', askedBy: 'ops/Manager', reason: 'Test each commit.', allowed: true,
};
const e2e: HostTaskInfo = {
  ...testRef, id: 2, def: { ...testRef.def, name: 'e2e', program: 'npm', args: ['run', 'test:e2e'], params: undefined }, commandLine: 'npm run test:e2e', lastRun: runs[2],
};

describe('the Tasks list of a program with a parameter', () => {
  it('one entry with "{commit}" in its command, what it takes, and its last runs each with the commit used', async () => {
    const { api } = fakeApi({ 'tasks.list': () => ({ tasks: [testRef, e2e], repos: ['main'] }), 'tasks.runs': () => runs, 'tasks.asks': () => [] });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    expect(w.findAll('[data-test=task-test-ref]')).toHaveLength(1);
    const entry = w.get('[data-test=task-test-ref]');
    expect(entry.get('[data-test=task-command]').text()).toBe('pwsh -File scripts/test-ref.ps1 -Ref {commit}');
    expect(entry.get('[data-test=task-params]').text()).toBe('Takes: commit (a commit of the repository)');
    const lines = entry.findAll('[data-test=task-param-runs] li').map((l) => l.text());
    expect(lines).toHaveLength(2);
    expect(lines[0]).toMatch(/^Run #42 · commit 1a2b3c4… · failed \(exit 1\)/);
    expect(lines[1]).toMatch(/^Run #41 · commit ffffeee… · ended well \(exit 0\)/);
    // Recent runs names the value beside the program.
    expect(w.get('[data-test=task-run-42]').get('[data-test=run-values]').text()).toBe('(commit 1a2b3c4…)');
  });

  it('a program without parameters looks as before: no Takes line, no run list, no values in Recent runs', async () => {
    const { api } = fakeApi({ 'tasks.list': () => ({ tasks: [testRef, e2e], repos: ['main'] }), 'tasks.runs': () => runs, 'tasks.asks': () => [] });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    const entry = w.get('[data-test=task-e2e]');
    expect(entry.find('[data-test=task-params]').exists()).toBe(false);
    expect(entry.find('[data-test=task-param-runs]').exists()).toBe(false);
    expect(w.get('[data-test=task-run-40]').find('[data-test=run-values]').exists()).toBe(false);
  });

  it('Advanced and Save keep the parameters, so the "{commit}" argument stays declared', async () => {
    const { api, calls } = fakeApi({
      'tasks.list': () => ({ tasks: [testRef], repos: ['main'] }), 'tasks.runs': () => [], 'tasks.asks': () => [], 'integrations.connections': () => [],
      'tasks.preview': () => ({ problem: null, programResolved: 'C:\\pwsh.exe', commit: 'abcdef1234567890', pinned: [], warnings: [], commandLineOnly: false }),
      'tasks.save': () => ({ ok: true, id: 1 }),
    });
    const w = mount(TasksPanel, { props: { api, teams } });
    await flushPromises();
    await w.get('[data-test=task-test-ref] [data-test=task-advanced]').trigger('click');
    await flushPromises();
    await w.get('[data-test=task-save]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'tasks.save')!.params!.def).toMatchObject({ args: ['-File', 'scripts/test-ref.ps1', '-Ref', '{commit}'], params: [commit] });
  });
});
