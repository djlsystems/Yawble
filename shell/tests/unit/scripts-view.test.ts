// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import ScriptMemberPane from '../../src/renderer/src/components/ScriptMemberPane.vue';
import { errorPlace, scriptRequest, startedByText, type ScriptRun, type ScriptSummary } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AgentCard, CoreEvent, TeamSummary, YawbleApi } from '../../src/shared/api';

// The Scripts page: the list by team, a new script, the editor (files, typing written to the working files, Save and
// what it refuses, Run and the output as it is pushed, the link to an error's line), and a script's tile on its team's
// page. A fake core only.
const teams = [{ id: 3, name: 'Photos' }, { id: 4, name: 'Ops' }] as TeamSummary[];

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const files: Record<string, string> = { 'main.js': "import { log } from 'yawble';\nlog('hi');\n", 'script.json': '{ "name": "Logger" }' };
  const script: ScriptSummary = {
    id: 9, teamId: 3, team: 'Photos', key: 'logger', name: 'Logger', description: 'Logs sessions.', memberId: 21, member: 'Logger',
    saved: true, savedCommit: 'abc', timeoutMin: null, maxTells: 20, updatedAt: '', running: false, lastRun: null,
  };
  const runs: ScriptRun[] = [];
  let unsaved = false;
  let saveProblems: { message: string; file: string | null; line: number | null }[] = [];
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.list': return [{ ...script, lastRun: runs[0] ?? null }];
        case 'scripts.create': return { ...script, id: 10, name: params.name, saved: false };
        case 'scripts.get': return { ...script, id: params.id, unsaved, settings: {}, manifest: { name: 'Logger', description: '', main: 'main.js', settings: [] },
          files: Object.keys(files).sort().map((p) => ({ path: p, size: files[p]!.length, folder: false })) };
        case 'scripts.read': return { path: params.path, text: files[params.path] };
        case 'scripts.write': files[params.path] = params.text; unsaved = true; return { ok: true };
        case 'scripts.deleteFile': delete files[params.path]; return { ok: true };
        case 'scripts.save': if (saveProblems.length) return { saved: false, problems: saveProblems }; unsaved = false; return { saved: true, commit: 'def' };
        case 'scripts.run': {
          const run: ScriptRun = { id: 500 + runs.length, scriptId: 9, startedBy: params.test ? 'test' : 'person', status: 'running', exitCode: null, reason: null,
            commit: null, test: !!params.test, working: true, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: null, log: '' };
          runs.unshift(run);
          return { started: true, runId: run.id, reason: null };
        }
        case 'scripts.runs': return runs;
        case 'scripts.runGet': return runs.find((r) => r.id === params.runId);
        case 'scripts.stop': return { stopped: true };
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return {
    api, calls, files, runs, script,
    push: (event: string, data: unknown) => listeners.forEach((l) => l({ event, data })),
    of: (method: string) => calls.filter((c) => c.method === method),
    refuseSave: (p: typeof saveProblems) => { saveProblems = p; },
    listeners,
  };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; });

async function page(f = fake()) {
  const w = mount(ScriptsView, { props: { api: f.api, teams }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return { w, f };
}
async function opened(f = fake()) {
  const { w } = await page(f);
  await w.get('[data-test=script-logger]').trigger('click');
  await flushPromises();
  return { w, f };
}

describe('the Scripts page', () => {
  it('lists scripts by team with how the last run went', async () => {
    const f = fake();
    f.runs.push({ id: 7, scriptId: 9, startedBy: 'trigger:4', status: 'failed', exitCode: 1, reason: 'TypeError', commit: 'abc', test: false, working: false, restarts: 0,
      startedAt: '2026-11-28T09:00:00Z', endedAt: '2026-11-28T09:00:02Z' });
    const { w } = await page(f);
    expect(w.findAll('[data-test=scripts-team]').map((t) => t.get('h3').text())).toEqual(['Photos']);
    const row = w.get('[data-test=script-logger]');
    expect(row.text()).toContain('Logger');
    expect(row.text()).toContain('Logs sessions.');
    expect(row.text()).toContain('Failed');
  });

  it('New script asks for the team and a name, creates it and opens it', async () => {
    const { w, f } = await page();
    await w.get('[data-test=scripts-new]').trigger('click');
    expect(w.get('[data-test=scripts-create-ok]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=scripts-create-team]').setValue('4');
    await w.get('[data-test=scripts-create-name]').setValue('Build and check');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.create')[0]!.params).toEqual({ teamId: 4, name: 'Build and check', description: '' });
    expect(f.of('scripts.get').at(-1)!.params).toEqual({ id: 10 });
    expect(w.find('[data-test=script-editor]').exists()).toBe(true);
  });

  it('opens a script on its main file; what is typed is written to the working files and marks it unsaved', async () => {
    const { w, f } = await opened();
    expect(w.findAll('[data-test=script-files] li').map((li) => li.get('.name').text())).toEqual(['main.js', 'script.json']);
    const editor = w.get('[data-test=script-editor]');
    expect((editor.element as HTMLTextAreaElement).value).toContain("log('hi')");
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(false);
    await editor.setValue("log('changed');\n");
    // Leaving the file writes at once (no waiting for the typing pause).
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.write')).toHaveLength(1);
    expect(f.of('scripts.write')[0]!.params).toEqual({ id: 9, path: 'main.js', text: "log('changed');\n" });
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(true);
    expect((w.get('[data-test=script-editor]').element as HTMLTextAreaElement).value).toBe('{ "name": "Logger" }');
  });

  it('Save shows what it refuses, each a link to its line, and says so when it saved', async () => {
    const { w, f } = await opened();
    f.refuseSave([{ message: 'main.js:2 Unexpected token', file: 'main.js', line: 2 }, { message: "Photos has no integration 'Texting'", file: 'script.json', line: null }]);
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    const problems = w.get('[data-test=script-problems]');
    expect(problems.findAll('li').map((li) => li.text())).toEqual(['main.js:2 Unexpected token', "Photos has no integration 'Texting'"]);
    expect(w.find('[data-test=script-note]').exists()).toBe(false);
    await problems.findAll('a')[1]!.trigger('click');
    await flushPromises();
    expect(w.get('[data-test="script-files"] li.on .name').text()).toBe('script.json');

    f.refuseSave([]);
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=script-problems]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toContain('Saved.');
  });

  it('Run starts a run of the working files and shows its output as it is pushed; Stop is for a going run', async () => {
    const { w, f } = await opened();
    expect(w.get('[data-test=script-log]').text()).toContain('No run yet');
    expect(w.get('[data-test=script-stop]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, test: false });
    expect(w.get('[data-test=script-run-status]').text()).toBe('Run from the editor 500 · Running');
    expect(w.get('[data-test=script-run]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=script-stop]').attributes('disabled')).toBeUndefined();

    f.push('scripts.output', { runId: 500, text: 'checking 1 file\n' });
    f.push('scripts.output', { runId: 999, text: 'another run\n' });
    f.push('scripts.output', { runId: 500, text: 'done\n' });
    await flushPromises();
    expect(w.get('[data-test=script-log]').text()).toBe('checking 1 file\ndone');

    await w.get('[data-test=script-stop]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.stop')[0]!.params).toEqual({ runId: 500 });

    Object.assign(f.runs[0]!, { status: 'failed', exitCode: 1, reason: "TypeError: Cannot read properties of undefined (reading 'trim')", endedAt: '2026-11-28T10:00:03Z',
      log: 'checking 1 file\nfile:///C:/x/.yawble-script/r-1/main.js:2\nTypeError: Cannot read properties of undefined\n    at file:///C:/x/.yawble-script/r-1/main.js:2:5\n' });
    f.push('scripts.runChanged', { ...f.runs[0], log: undefined });
    await flushPromises();
    expect(w.get('[data-test=script-run-status]').text()).toContain('Failed');
    expect(w.get('[data-test=script-run-reason]').text()).toContain('TypeError');
    expect(w.get('[data-test=script-error-place]').text()).toBe('Go to main.js:2');
    expect(w.get('[data-test=script-run]').attributes('disabled')).toBeUndefined();

    await w.get('[data-test=script-test-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[1]!.params).toEqual({ id: 9, test: true });
    expect(w.get('[data-test=script-run-status]').text()).toBe('Test run 501 · Running');
  });

  it('a Visitor reads and changes nothing', async () => {
    applyRemoteAccess('read');
    const { w } = await opened();
    for (const t of ['script-run', 'script-test-run', 'script-save', 'script-delete', 'script-new-file'])
      expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
  });

  it('a request to open a script (from its tile) opens it; leaving the page stops listening', async () => {
    const f = fake();
    scriptRequest.value = { id: 9, seq: 1 };
    const { w } = await page(f);
    expect(w.find('[data-test=script-editor]').exists()).toBe(true);
    w.unmount();
    wrappers = [];
    expect(f.listeners).toHaveLength(0);
  });
});

describe('a script\'s tile on its team\'s page', () => {
  it('shows the last run and opens the script on the Scripts page', async () => {
    const f = fake();
    f.runs.push({ id: 7, scriptId: 9, startedBy: 'trigger:4', status: 'succeeded', exitCode: 0, reason: null, commit: 'abc', test: false, working: false, restarts: 0,
      startedAt: '', endedAt: '' });
    const card = { member: { id: 21, teamId: 3, name: 'Logger', role: 'member' }, kind: 'script' } as unknown as AgentCard;
    const w = mount(ScriptMemberPane, { props: { card, api: f.api } });
    wrappers.push(w);
    await flushPromises();
    expect(f.of('scripts.list')[0]!.params).toEqual({ teamId: 3 });
    expect(w.get('[data-test=script-member-last]').text()).toContain('Last run 7: Succeeded');
    await w.get('[data-test=script-member-open]').trigger('click');
    expect(scriptRequest.value?.id).toBe(9);
  });
});

describe('script helpers', () => {
  it('finds the file and line an error names, among the script\'s files', () => {
    const files = ['main.js', 'lib/pipes.js'];
    expect(errorPlace('file:///C:/a/.yawble-script/r-1/lib/pipes.js:14\nTypeError', files)).toEqual({ file: 'lib/pipes.js', line: 14 });
    expect(errorPlace('at node:internal/modules/run_main.js:98:5\n   at file:///x/main.js:3:1', files)).toEqual({ file: 'main.js', line: 3 });
    expect(errorPlace('SyntaxError: nothing named', files)).toBeNull();
  });

  it('says what started a run', () => {
    expect(['person', 'test', 'tell', 'trigger:4', 'agent:Tester'].map(startedByText)).toEqual(['Run from the editor', 'Test run', 'A tell', 'A trigger', 'Run by Tester']);
  });
});
