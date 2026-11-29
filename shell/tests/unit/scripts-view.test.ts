// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import ScriptMemberPane from '../../src/renderer/src/components/ScriptMemberPane.vue';
import { errorPlace, plainEditor, scriptRequest, startedByText, type ScriptRun, type ScriptSetting, type ScriptSummary } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import type { AgentCard, CoreEvent, TeamSummary, YawbleApi } from '../../src/shared/api';

// The Scripts page: the list by team, a new script from a starter, a script from a file, and the designer (the files
// as a tree, typing written to the working files, script.json as a form, Save and what it refuses, Run and the output
// as it is pushed, the Test run form, History, Settings, Copy, Export, Delete, one pane at a time on a phone), and a
// script's tile on its team's page. A fake core only; the editor is the plain text box (the DOM here has no layout).
const teams = [{ id: 3, name: 'Photos' }, { id: 4, name: 'Ops' }] as TeamSummary[];

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const files: Record<string, string> = { 'main.js': "import { log } from 'yawble';\nlog('hi');\n", 'script.json': '{ "name": "Logger" }' };
  const folders = new Set<string>();
  const script: ScriptSummary = {
    id: 9, teamId: 3, team: 'Photos', key: 'logger', name: 'Logger', description: 'Logs sessions.', memberId: 21, member: 'Logger',
    saved: true, savedCommit: 'abc', timeoutMin: null, maxTells: 20, updatedAt: '', running: false, lastRun: null,
  };
  const runs: ScriptRun[] = [];
  const state = { declared: [] as ScriptSetting[], stored: {} as Record<string, unknown>, copy: { saved: true, problems: [] as { message: string }[] },
    /** Whether the script ever ran for real, as scripts.get says it. */
    ranLive: true };
  let unsaved = false;
  let saveProblems: { message: string; file: string | null; line: number | null }[] = [];
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.list': return [{ ...script, lastRun: runs[0] ?? null }];
        case 'scripts.starters': return [{ id: 'blank', name: 'Blank', description: 'A few lines.' }, { id: 'watch-folder', name: 'Watch a folder', description: 'Handles new files.' }];
        case 'scripts.create': return { ...script, id: 10, name: params.name, saved: false };
        case 'scripts.import': return { ...script, id: 11, name: 'Imported', saved: false };
        case 'scripts.get': return { ...script, id: params.id, unsaved, ranLive: state.ranLive, settings: state.stored, manifest: { name: 'Logger', description: '', main: 'main.js', settings: state.declared },
          files: [...[...folders].map((p) => ({ path: p, size: 0, folder: true })), ...Object.keys(files).map((p) => ({ path: p, size: files[p]!.length, folder: false }))]
            .sort((a, b) => a.path.localeCompare(b.path)) };
        case 'scripts.read': return { path: params.path, text: files[params.path] };
        case 'scripts.write': files[params.path] = params.text; unsaved = true; return { ok: true };
        case 'scripts.newFolder': folders.add(params.path); return { ok: true };
        case 'scripts.renameFile':
          for (const p of Object.keys(files)) if (p === params.path || p.startsWith(params.path + '/')) { files[params.to + p.slice(params.path.length)] = files[p]!; delete files[p]; }
          return { ok: true };
        case 'scripts.deleteFile':
          for (const p of Object.keys(files)) if (p === params.path || p.startsWith(params.path + '/')) delete files[p];
          folders.delete(params.path);
          return { ok: true };
        case 'scripts.save': if (saveProblems.length) return { saved: false, problems: saveProblems }; unsaved = false; return { saved: true, commit: 'def' };
        case 'scripts.history': return [
          { commit: 'def', at: '2026-11-28T10:00:00Z', saverKind: 'cloud', who: 'dana@example.test', summary: 'main.js changed' },
          { commit: 'abc', at: '2026-11-27T09:00:00Z', saverKind: 'person', who: 'dana', summary: 'Created' },
        ];
        case 'scripts.restore': files['main.js'] = '// as it was\n'; unsaved = true; return { ok: true };
        case 'scripts.settings': state.stored = params.values; script.timeoutMin = params.timeoutMin; script.maxTells = params.maxTells; return script;
        case 'scripts.copy': return { script: { ...script, id: 12, teamId: params.teamId }, ...state.copy };
        case 'scripts.export': return { yawbleScript: 1, name: 'Logger', description: 'Logs sessions.', fileName: 'logger.yawble-script.json',
          files: Object.keys(files).sort().map((p) => ({ path: p, text: files[p] })), skipped: ['data.bin'] };
        case 'scripts.delete': return { deleted: true };
        case 'scripts.run': {
          const run: ScriptRun = { id: 500 + runs.length, scriptId: 9, startedBy: params.test ? 'test' : 'person', status: 'running', exitCode: null, reason: null,
            commit: null, test: !!params.test, working: true, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: null, log: '' };
          runs.unshift(run);
          if (!params.test) state.ranLive = true;
          return { started: true, runId: run.id, reason: null };
        }
        case 'scripts.runs': return runs;
        case 'scripts.runGet': return runs.find((r) => r.id === params.runId);
        case 'scripts.stop': return { stopped: true };
        case 'teams.agents': return [
          { member: { id: 1, teamId: 3, name: 'Manager', role: 'manager' }, kind: 'agent' }, { member: { id: 2, teamId: 3, name: 'Describer', role: 'member' } },
          { member: { id: 21, teamId: 3, name: 'Logger', role: 'member' }, kind: 'script' },
        ];
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return {
    api, calls, files, runs, script, state,
    push: (event: string, data: unknown) => listeners.forEach((l) => l({ event, data })),
    of: (method: string) => calls.filter((c) => c.method === method),
    refuseSave: (p: typeof saveProblems) => { saveProblems = p; },
    listeners,
  };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; confirmState.value?.resolve(false); vi.unstubAllGlobals(); vi.restoreAllMocks(); });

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
/** Answers the question on screen (confirm.ts) and lets what waited on it run. */
async function answer(ok: boolean) {
  const asked = confirmState.value!.message;
  confirmState.value!.resolve(ok);
  await flushPromises();
  return asked;
}
const rows = (w: VueWrapper) => w.findAll('[data-test=script-files] li').map((li) => li.get('.name').text());
const editorText = (w: VueWrapper) => (w.get('[data-test=script-editor]').element as HTMLTextAreaElement).value;
function choose(w: VueWrapper, test: string, list: File[]) {
  const input = w.get(`[data-test=${test}]`);
  Object.defineProperty(input.element, 'files', { value: list, configurable: true });
  return input.trigger('change');
}

describe('the Scripts page', () => {
  it('the editor here is the plain text box', () => { expect(plainEditor.value).toBe(true); });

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

  it('New script offers the starters the core lists, blank first, and creates from the one picked', async () => {
    const { w, f } = await page();
    await w.get('[data-test=scripts-new]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=scripts-create-starters]').text()).toContain('Watch a folder');
    expect((w.get('[data-test=scripts-create-starter-blank]').element as HTMLInputElement).checked).toBe(true);
    await w.get('[data-test=scripts-create-starter-watch-folder]').setValue(true);
    await w.get('[data-test=scripts-create-name]').setValue('Sort photos');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.create')[0]!.params).toEqual({ teamId: 3, name: 'Sort photos', description: '', starter: 'watch-folder' });
  });

  it('Import makes a script of the picked team from a script file and opens it as unsaved working files', async () => {
    const { w, f } = await page();
    await w.get('[data-test=scripts-import]').trigger('click');
    await w.get('[data-test=scripts-import-team]').setValue('4');
    const text = JSON.stringify({ yawbleScript: 1, name: 'Imported', files: [{ path: 'main.js', text: '' }] });
    await choose(w, 'scripts-import-file', [new File([text], 'imported.yawble-script.json')]);
    await flushPromises();
    expect(f.of('scripts.import')[0]!.params).toEqual({ teamId: 4, file: text });
    expect(f.of('scripts.get').at(-1)!.params).toEqual({ id: 11 });
    expect(w.get('[data-test=script-note]').text()).toContain('not saved yet');
  });

  it('opens a script on its main file; what is typed is written to the working files and marks it unsaved', async () => {
    const { w, f } = await opened();
    expect(rows(w)).toEqual(['main.js', 'script.json']);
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
    // script.json opens as a form; its text is one click away.
    expect(w.find('[data-test=script-manifest-form]').exists()).toBe(true);
    expect(w.find('[data-test=script-editor]').exists()).toBe(false);
    await w.get('[data-test=script-manifest-toggle]').trigger('click');
    expect(editorText(w)).toBe('{ "name": "Logger" }');
  });

  it('what is typed is written after a short pause', async () => {
    vi.useFakeTimers();
    try {
      const { w, f } = await opened();
      await w.get('[data-test=script-editor]').setValue('// typed\n');
      await vi.advanceTimersByTimeAsync(400);
      expect(f.of('scripts.write')).toHaveLength(0);
      await vi.advanceTimersByTimeAsync(200);
      expect(f.of('scripts.write').map((c) => c.params.text)).toEqual(['// typed\n']);
    } finally { vi.useRealTimers(); }
  });

  it('script.json as a form writes script.json through the working files, keeping what the form does not show', async () => {
    const f = fake();
    f.files['script.json'] = JSON.stringify({ name: 'Logger', description: '', main: 'main.js', triggers: ['folder', 'tell'], settings: [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }], integrations: [], extra: { kept: true } });
    const { w } = await opened(f);
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=manifest-name]').element as HTMLInputElement).value).toBe('Logger');
    expect((w.get('[data-test=manifest-trigger-folder]').element as HTMLInputElement).checked).toBe(true);
    expect((w.get('[data-test=manifest-trigger-every]').element as HTMLInputElement).checked).toBe(false);
    expect((w.get('[data-test=manifest-setting-default-0]').element as HTMLInputElement).value).toBe('0.5');

    await w.get('[data-test=manifest-description]').setValue('Logs smoke sessions.');
    await w.get('[data-test=manifest-trigger-every]').setValue(true);
    await w.get('[data-test=manifest-setting-add]').trigger('click');
    await w.get('[data-test=manifest-setting-name-1]').setValue('dryRun');
    await w.get('[data-test=manifest-setting-type-1]').setValue('bool');
    await w.get('[data-test=manifest-setting-label-1]').setValue('Only say what it would do');
    await w.get('[data-test=manifest-integration-add]').trigger('click');
    await w.get('[data-test=manifest-integration-0]').setValue('Support Inbox');
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();

    const written = f.of('scripts.write').at(-1)!.params;
    expect(written.path).toBe('script.json');
    expect(JSON.parse(written.text)).toEqual({
      name: 'Logger', description: 'Logs smoke sessions.', main: 'main.js', triggers: ['every', 'folder', 'tell'],
      settings: [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }, { name: 'dryRun', type: 'bool', label: 'Only say what it would do', default: false }],
      integrations: ['Support Inbox'], extra: { kept: true },
    });

    // Text that is not a JSON object cannot be a form: the page says so, and the text is one click away.
    await w.get('[data-test=script-manifest-toggle]').trigger('click');
    await w.get('[data-test=script-editor]').setValue('{ not json');
    await w.get('[data-test=script-manifest-toggle]').trigger('click');
    expect(w.find('[data-test=script-manifest-form]').exists()).toBe(false);
    expect(w.get('[data-test=script-manifest-unreadable]').text()).toContain('Edit as text');
  });

  it('the files are a tree: folders open and close, and a new file, a new folder, a rename, a delete and an upload go to the working files', async () => {
    const f = fake();
    f.files['lib/pipes.js'] = 'export const pipes = 3;\n';
    f.files['lib/deep/a.js'] = '';
    const { w } = await opened(f);
    expect(rows(w)).toEqual(['▾lib', '▾deep', 'a.js', 'pipes.js', 'main.js', 'script.json']);
    await w.get('[data-test="script-folder-lib/deep"]').trigger('click');
    expect(rows(w)).toEqual(['▾lib', '▸deep', 'pipes.js', 'main.js', 'script.json']);
    expect(w.get('[data-test="script-folder-lib/deep"]').attributes('aria-expanded')).toBe('false');

    // A new file starts in the folder of the open file.
    await w.get('[data-test="script-file-lib/pipes.js"]').trigger('click');
    await flushPromises();
    await w.get('[data-test="script-folder-lib/deep"]').trigger('click');
    await w.get('[data-test="script-folder-lib"]').trigger('click');
    await w.get('[data-test="script-folder-lib"]').trigger('click');
    await w.get('[data-test=script-new-file]').trigger('click');
    expect((w.get('[data-test=script-new-file-name]').element as HTMLInputElement).value).toBe('lib/');
    await w.get('[data-test=script-new-file-name]').setValue('lib/tools.js');
    await w.get('[data-test=script-naming]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.write').at(-1)!.params).toEqual({ id: 9, path: 'lib/tools.js', text: '' });
    expect(w.get('[data-test=script-files] li.on .name').text()).toBe('tools.js');

    // A name already there is not written over.
    await w.get('[data-test=script-new-file]').trigger('click');
    await w.get('[data-test=script-new-file-name]').setValue('main.js');
    await w.get('[data-test=script-naming]').trigger('submit');
    await flushPromises();
    expect(w.get('[data-test=scripts-error]').text()).toBe('There is already a main.js.');
    expect(f.files['main.js']).toContain("log('hi')");

    await w.get('[data-test=script-new-folder]').trigger('click');
    await w.get('[data-test=script-new-file-name]').setValue('data');
    await w.get('[data-test=script-naming]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.newFolder')[0]!.params).toEqual({ id: 9, path: 'data' });
    expect(rows(w)).toContain('▾data');

    // Renaming the folder of the open file keeps the file open under its new path.
    await w.get('[data-test="script-file-rename-lib"]').trigger('click');
    await w.get('[data-test=script-rename-name]').setValue('parts');
    await w.get('[data-test=script-rename-ok]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.renameFile')[0]!.params).toEqual({ id: 9, path: 'lib', to: 'parts' });
    expect(w.get('[data-test="script-file-parts/tools.js"]').attributes('aria-current')).toBe('true');
    await w.get('[data-test=script-editor]').setValue('// tools\n');

    // Deleting a folder asks first, names everything in it, and leaves the editor on another file.
    await w.get('[data-test="script-file-delete-parts"]').trigger('click');
    expect(await answer(true)).toContain('the folder parts and everything in it');
    expect(f.of('scripts.deleteFile')[0]!.params).toEqual({ id: 9, path: 'parts' });
    expect(Object.keys(f.files).sort()).toEqual(['main.js', 'script.json']);
    expect(w.get('[data-test=script-files] li.on .name').text()).toBe('main.js');

    // Upload: text files up to 1 MB; a file already there is replaced only on a yes.
    await choose(w, 'script-upload-file', [new File(['a,b\n1,2\n'], 'table.csv'), new File(['x'.repeat(1024 * 1024 + 1)], 'big.txt'), new File(['a\u0000b'], 'photo.bin'),
      new File(['// new main\n'], 'main.js')]);
    await flushPromises();
    expect(await answer(true)).toBe('Replace main.js with the uploaded file?');
    expect(f.files['table.csv']).toBe('a,b\n1,2\n');
    expect(f.files['main.js']).toBe('// new main\n');
    expect(editorText(w)).toBe('// new main\n');
    expect(w.get('[data-test=scripts-error]').text()).toBe('Not uploaded: big.txt is larger than 1 MB; photo.bin is not a text file.');
    expect(Object.keys(f.files)).not.toContain('big.txt');
  });

  it('Save shows what it refuses, each a link to its line, and says so when it saved', async () => {
    const { w, f } = await opened();
    f.refuseSave([{ message: 'main.js:2 Unexpected token', file: 'main.js', line: 2 }, { message: "Photos has no integration 'Texting'", file: 'script.json', line: null }]);
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    const problems = w.get('[data-test=script-problems]');
    expect(problems.findAll('li').map((li) => li.text())).toEqual(['main.js:2 Unexpected token', "Photos has no integration 'Texting'"]);
    expect(w.find('[data-test=script-note]').exists()).toBe(false);
    // The open file has a problem line: the editor is marked, and the link selects the line.
    expect(w.get('[data-test=script-editor]').classes()).toContain('problem');
    await problems.findAll('a')[0]!.trigger('click');
    await flushPromises();
    const box = w.get('[data-test=script-editor]').element as HTMLTextAreaElement;
    expect(box.value.slice(box.selectionStart, box.selectionEnd)).toBe("log('hi');");
    await problems.findAll('a')[1]!.trigger('click');
    await flushPromises();
    expect(w.get('[data-test="script-files"] li.on .name').text()).toBe('script.json');

    f.refuseSave([]);
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=script-problems]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toContain('Saved.');
  });

  it('the first Run for real of a script asks once, in plain words; Cancel runs nothing, and later runs do not ask', async () => {
    const f = fake();
    f.state.ranLive = false;
    const { w } = await opened(f);
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')).toHaveLength(0);
    const asked = confirmState.value!;
    expect(asked.message).toContain('Run Logger for real?');
    expect(asked.message).toContain('every tell it sends is sent to the agents, and every integration call it makes happens');
    expect(asked.okLabel).toBe('Run for real');
    await answer(false);
    expect(f.of('scripts.run')).toHaveLength(0);

    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    await answer(true);
    expect(f.of('scripts.run').map((c) => c.params)).toEqual([{ id: 9, test: false }]);

    // It ran for real once: Run starts at once from now on, here and after the script is opened again.
    f.runs[0]!.status = 'succeeded';
    f.push('scripts.runChanged', { ...f.runs[0] });
    await flushPromises();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(confirmState.value).toBeNull();
    expect(f.of('scripts.run')).toHaveLength(2);
  });

  it('a Test run never asks, and does not count as the first real run', async () => {
    const f = fake();
    f.state.ranLive = false;
    const { w } = await opened(f);
    await w.get('[data-test=script-test-run]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-test-start]').trigger('click');
    await flushPromises();
    expect(confirmState.value).toBeNull();
    expect(f.of('scripts.run').map((c) => c.params.test)).toEqual([true]);
    f.runs[0]!.status = 'succeeded';
    f.push('scripts.runChanged', { ...f.runs[0] });
    await flushPromises();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(confirmState.value?.okLabel).toBe('Run for real');
    await answer(false);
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
    expect(w.find('[data-test=script-running]').exists()).toBe(true);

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
    await w.get('[data-test=script-error-place]').trigger('click');
    await flushPromises();
    const box = w.get('[data-test=script-editor]').element as HTMLTextAreaElement;
    expect(box.value.slice(box.selectionStart, box.selectionEnd)).toBe("log('hi');");

    // A Test run asks first what to run it on; with nothing changed it is a run started by the person, simulated.
    await w.get('[data-test=script-test-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')).toHaveLength(1);
    await w.get('[data-test=script-test-form]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.run')[1]!.params).toEqual({ id: 9, test: true, input: { kind: 'person' } });
    expect(w.get('[data-test=script-run-status]').text()).toBe('Test run 501 · Running');
    expect(w.find('[data-test=script-test-form]').exists()).toBe(false);
  });

  it('a run that is gone when it is picked (an old run is deleted) is said, leaves the list, and the newest run is shown', async () => {
    const f = fake();
    const run = (id: number): ScriptRun => ({ id, scriptId: 9, startedBy: 'trigger:4', status: 'succeeded', exitCode: 0, reason: null, commit: 'abc', test: false,
      working: false, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: '2026-11-28T10:00:02Z', log: `output of ${id}` });
    f.runs.push(run(502), run(501), run(500));
    const { w } = await opened(f);
    expect(w.get('[data-test=script-run-status]').text()).toContain('502');
    expect(w.findAll('[data-test=script-runs] option')).toHaveLength(3);

    // The daily prune takes run 500 while the page lists it.
    f.runs.pop();
    const call = f.api.call;
    f.api.call = (async (method: string, params: Record<string, any>) => {
      if (method === 'scripts.runGet' && params.runId === 500) throw Object.assign(new Error('there is no script run 500 any more'), { code: 'not_found' });
      return call(method, params);
    }) as typeof f.api.call;
    await w.get('[data-test=script-runs]').setValue('500');
    await flushPromises();

    expect(w.find('[data-test=scripts-error]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toContain('Run 500 is no longer kept');
    expect(w.findAll('[data-test=script-runs] option').map((o) => o.attributes('value'))).toEqual(['502', '501']);
    // The run on screen stays the one that was shown.
    expect(w.get('[data-test=script-run-status]').text()).toContain('502');
    expect(w.get('[data-test=script-log]').text()).toBe('output of 502');
  });

  it('the Test run form says what is real, and sends the sample input, this run\'s settings and the made-up replies', async () => {
    const f = fake();
    f.state.declared = [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }, { name: 'dryRun', type: 'bool', label: 'Dry run' }];
    f.state.stored = { threshold: 0.7 };
    const { w } = await opened(f);
    await w.get('[data-test=script-test-run]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-test-warning]').text()).toBe(
      'Tells and integration calls that change something are simulated. What the script itself writes to files or runs as commands is real.');
    // One reply per agent of the team: the script itself is not told.
    expect(w.get('[data-test=script-test-replies]').findAll('label').map((l) => l.text())).toEqual(['Manager', 'Describer']);
    expect((w.get('[data-test=script-test-setting-threshold]').element as HTMLInputElement).value).toBe('0.7');

    await w.get('[data-test=script-test-kind]').setValue('json');
    await w.get('[data-test=script-test-json]').setValue('[1]');
    await w.get('[data-test=script-test-form]').trigger('submit');
    expect(w.get('[data-test=script-test-error]').text()).toContain('must be a JSON object');
    expect(f.of('scripts.run')).toHaveLength(0);

    await w.get('[data-test=script-test-kind]').setValue('folder');
    await w.get('[data-test=script-test-files]').setValue('a.jpg\n\n b.heic \n');
    await w.get('[data-test=script-test-setting-threshold]').setValue('0.9');
    await w.get('[data-test=script-test-setting-dryRun]').setValue(true);
    await w.get('[data-test=script-test-reply-0]').setValue('Looks fine.');
    await w.get('[data-test=script-test-reply-1]').setValue('{ "summary": "a pipe", "needsAttention": false }');
    await w.get('[data-test=script-test-form]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({
      id: 9, test: true, input: { kind: 'folder', root: '', added: ['a.jpg', 'b.heic'], removed: [], changed: [] },
      settings: { threshold: 0.9, dryRun: true },
      tellReplies: { Manager: 'Looks fine.', Describer: { summary: 'a pipe', needsAttention: false } },
    });
    // The stored settings are as they were: the form's values are for this run only.
    expect(f.of('scripts.settings')).toHaveLength(0);
  });

  it('History lists the saved versions with who saved each and from where; Restore asks, and changes the working files only', async () => {
    const { w, f } = await opened();
    await w.get('[data-test=script-history-open]').trigger('click');
    await flushPromises();
    const versions = w.findAll('[data-test=script-version]');
    expect(versions).toHaveLength(2);
    expect(versions[0]!.text()).toContain('dana@example.test, from the cloud view');
    expect(versions[0]!.text()).toContain('main.js changed');
    expect(versions[0]!.text()).toContain('the saved version');
    expect(versions[1]!.text()).toContain('dana, at this computer');

    await w.get('[data-test=script-restore-1]').trigger('click');
    expect(await answer(false)).toContain('This changes the working files only');
    expect(f.of('scripts.restore')).toHaveLength(0);
    await w.get('[data-test=script-restore-1]').trigger('click');
    await answer(true);
    expect(f.of('scripts.restore')[0]!.params).toEqual({ id: 9, commit: 'abc' });
    expect(w.find('[data-test=script-history]').exists()).toBe(false);
    expect(editorText(w)).toBe('// as it was\n');
    expect(w.get('[data-test=script-note]').text()).toContain('Save makes it the version that runs');
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(true);
    expect(f.of('scripts.write')).toHaveLength(0);
  });

  it('the more menu holds Settings, Copy to another team, Export and Delete', async () => {
    const f = fake();
    f.state.declared = [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }, { name: 'label', type: 'string', label: 'Label' }, { name: 'count', type: 'int', label: 'Count' }];
    const { w } = await opened(f);
    expect(w.find('[data-test=script-menu]').exists()).toBe(false);
    const more = w.get('[data-test=script-more]');
    await more.trigger('click');
    expect(more.attributes('aria-expanded')).toBe('true');
    expect(w.get('[data-test=script-menu]').findAll('[role=menuitem]').map((b) => b.text())).toEqual(['Settings', 'Copy to another team', 'Export', 'Delete']);

    // Settings: a field per declared setting, the timeout (empty: none) and the most tells.
    await w.get('[data-test=script-settings-open]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=script-menu]').exists()).toBe(false);
    expect((w.get('[data-test=script-setting-threshold]').element as HTMLInputElement).value).toBe('0.5');
    expect((w.get('[data-test=script-settings-timeout]').element as HTMLInputElement).value).toBe('');
    await w.get('[data-test=script-setting-count]').setValue('1.5');
    await w.get('[data-test=script-settings]').trigger('submit');
    expect(w.get('[data-test=script-settings-error]').text()).toBe('Count needs a whole number.');
    await w.get('[data-test=script-setting-count]').setValue('3');
    await w.get('[data-test=script-setting-threshold]').setValue('0.8');
    await w.get('[data-test=script-settings-timeout]').setValue('45');
    await w.get('[data-test=script-settings-max-tells]').setValue('5');
    await w.get('[data-test=script-settings]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.settings')[0]!.params).toEqual({ id: 9, values: { threshold: 0.8, count: 3 }, timeoutMin: 45, maxTells: 5 });
    expect(w.find('[data-test=script-settings]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toBe('Settings saved.');

    // An empty timeout is none.
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-settings-open]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=script-settings-timeout]').element as HTMLInputElement).value).toBe('45');
    await w.get('[data-test=script-settings-timeout]').setValue('');
    await w.get('[data-test=script-settings]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.settings')[1]!.params.timeoutMin).toBeNull();

    // Copy: to a team it is not in; the answer says when that team lacks something.
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-copy-open]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-copy-team]').findAll('option').map((o) => o.text())).toEqual(['Ops']);
    await w.get('[data-test=script-copy]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.copy')[0]!.params).toEqual({ id: 9, teamId: 4 });
    expect(w.get('[data-test=script-note]').text()).toBe('Copied to Ops as a script of its own. Nothing links the two.');
    f.state.copy = { saved: false, problems: [{ message: "Ops has no integration 'Texting'" }] };
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-copy-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-copy]').trigger('submit');
    await flushPromises();
    expect(w.get('[data-test=script-note]').text()).toContain("not saved there yet: Ops has no integration 'Texting'");

    // Export: the saved version as one .yawble-script.json file, saved by the browser.
    let blob: Blob | null = null;
    vi.stubGlobal('URL', Object.assign(URL, { createObjectURL: (b: Blob) => { blob = b; return 'blob:x'; }, revokeObjectURL: () => {} }));
    const clicked: string[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { clicked.push(this.download); });
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-export]').trigger('click');
    await flushPromises();
    expect(clicked).toEqual(['logger.yawble-script.json']);
    const saved = JSON.parse(await blob!.text());
    expect(saved).toEqual({ yawbleScript: 1, name: 'Logger', description: 'Logs sessions.',
      files: [{ path: 'main.js', text: f.files['main.js'] }, { path: 'script.json', text: f.files['script.json'] }] });
    expect(w.get('[data-test=script-note]').text()).toBe('Exported the saved version as logger.yawble-script.json. Left out, as not text: data.bin.');

    // Delete asks first, then goes back to the list.
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-delete]').trigger('click');
    expect(await answer(true)).toContain('Delete the script Logger?');
    expect(f.of('scripts.delete')[0]!.params).toEqual({ id: 9 });
    expect(w.find('[data-test=script-logger]').exists()).toBe(true);
  });

  it('a script that is not saved yet cannot be copied or exported', async () => {
    const f = fake();
    f.script.saved = false;
    const { w } = await opened(f);
    await w.get('[data-test=script-more]').trigger('click');
    for (const t of ['script-copy-open', 'script-export']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
    expect(w.get('[data-test=script-delete]').attributes('disabled')).toBeUndefined();
  });

  it('the output is resized with the keyboard, within its limits', async () => {
    const { w } = await opened();
    const split = w.get('[data-test=script-split]');
    const before = Number(split.attributes('aria-valuenow'));
    await split.trigger('keydown', { key: 'ArrowUp' });
    expect(Number(split.attributes('aria-valuenow'))).toBe(before + 16);
    expect((w.get('[data-test=script-output]').element as HTMLElement).style.height).toBe(`${before + 16}px`);
    for (let i = 0; i < 60; i++) await split.trigger('keydown', { key: 'ArrowDown' });
    expect(Number(split.attributes('aria-valuenow'))).toBe(80);
  });

  it('a phone shows one pane at a time, with a switcher', async () => {
    vi.stubGlobal('matchMedia', () => ({ matches: true, addEventListener() {}, removeEventListener() {} }));
    const { w } = await opened();
    const shown = () => ['script-files', 'script-edit', 'script-output'].filter((t) => w.get(`[data-test=${t}]`).isVisible());
    expect(w.get('[data-test=script-panes]').findAll('[role=tab]').map((b) => b.text())).toEqual(['Files', 'Editor', 'Output', 'Concierge']);
    expect(shown()).toEqual(['script-edit']);
    expect(w.find('[data-test=script-split]').exists()).toBe(false);
    await w.get('[data-test=script-pane-files]').trigger('click');
    expect(shown()).toEqual(['script-files']);
    expect(w.get('[data-test=script-pane-files]').attributes('aria-selected')).toBe('true');
    // Picking a file shows the editor; starting a run shows the output.
    await w.get('[data-test="script-file-main.js"]').trigger('click');
    await flushPromises();
    expect(shown()).toEqual(['script-edit']);
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(shown()).toEqual(['script-output']);
  });

  it('on a wide window the files, the editor and the output are all on screen, with no switcher', async () => {
    const { w } = await opened();
    expect(w.find('[data-test=script-panes]').exists()).toBe(false);
    for (const t of ['script-files', 'script-edit', 'script-output']) expect(w.get(`[data-test=${t}]`).isVisible(), t).toBe(true);
  });

  it('a Visitor reads and changes nothing', async () => {
    applyRemoteAccess('read');
    const { w } = await opened();
    await w.get('[data-test=script-more]').trigger('click');
    for (const t of ['script-run', 'script-test-run', 'script-save', 'script-delete', 'script-copy-open', 'script-export', 'script-new-file', 'script-new-folder', 'script-upload',
      'script-file-rename-main.js', 'script-file-delete-main.js'])
      expect(w.get(`[data-test="${t}"]`).attributes('disabled'), t).toBeDefined();
    expect(w.get('[data-test=script-editor]').attributes('readonly')).toBeDefined();
    // Reading stays: the versions, and the settings without their Save.
    expect(w.get('[data-test=script-history-open]').attributes('disabled')).toBeUndefined();
    await w.get('[data-test=script-history-open]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-restore-0]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=modal-close]').trigger('click');
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-settings-open]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-settings-save]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=modal-close]').trigger('click');
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    for (const t of ['manifest-name', 'manifest-trigger-every', 'manifest-setting-add', 'manifest-integration-add'])
      expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
    await w.get('[data-test=script-back]').trigger('click');
    await flushPromises();
    for (const t of ['scripts-new', 'scripts-import']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeDefined();
  });

  it('a remote view with full access has the whole page: nothing is hidden, typing is written and Run starts a run', async () => {
    const f = fake();
    (f.api as { remote?: boolean }).remote = true;
    const { w } = await page(f);
    for (const t of ['scripts-new', 'scripts-import']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeUndefined();
    await w.get('[data-test=script-logger]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-more]').trigger('click');
    for (const t of ['script-run', 'script-test-run', 'script-save', 'script-history-open', 'script-settings-open', 'script-copy-open', 'script-export', 'script-delete',
      'script-new-file', 'script-new-folder', 'script-upload'])
      expect(w.get(`[data-test="${t}"]`).attributes('disabled'), t).toBeUndefined();
    expect(w.get('[data-test=script-editor]').attributes('readonly')).toBeUndefined();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, test: false });
    f.push('scripts.output', { runId: 500, text: 'over the link\n' });
    await flushPromises();
    expect(w.get('[data-test=script-log]').text()).toContain('over the link');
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
    expect(['person', 'test', 'tell', 'trigger:4', 'agent:Tester', 'concierge', 'program:Editor'].map(startedByText))
      .toEqual(['Run from the editor', 'Test run', 'A tell', 'A trigger', 'Run by Tester', 'Run by the Concierge', 'Run by Editor']);
  });
});
