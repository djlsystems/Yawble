// @vitest-environment happy-dom
import { asLoose } from './loose-call';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import ScriptMemberPane from '../../src/renderer/src/components/ScriptMemberPane.vue';
import { errorPlace, plainEditor, scriptRequest, startedByText, type ScriptRun, type ScriptSetting, type ScriptSummary, type ScriptTeam } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import type { AgentCard, TeamSummary } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// The Scripts page: the list by team, a new script from a starter, a script from a file, and the designer (the files
// as a tree, typing written to the working files, script.json as a form, Save and what it refuses, Run and the output
// as it is pushed, a test run an assistant started, History, Settings, Copy, Export, Delete, one pane at a time on a phone), and a
// script's tile on its team's page. A fake core only; the editor is the plain text box (the DOM here has no layout).
const teams = [{ id: 'photos-uid', name: 'Photos' }, { id: 'ops-uid', name: 'Ops' }] as TeamSummary[];

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const files: Record<string, string> = { 'main.js': "import { log } from 'yawble';\nlog('hi');\n", 'script.json': '{ "name": "Logger" }' };
  const folders = new Set<string>();
  // The script stands by itself; Photos uses it (its member there is Logger). A test adds or removes teams.
  const useOf = (teamId: string, team: string, memberId: number): ScriptTeam => ({ useId: 30 + teamId.length, teamId, team, memberId, member: 'Logger', timeoutMin: null, maxTells: 20, running: false, lastRun: null });
  const script: ScriptSummary = {
    id: 9, key: 'logger', name: 'Logger', description: 'Logs sessions.',
    saved: true, savedCommit: 'abc', updatedAt: '', teams: [useOf('photos-uid', 'Photos', 21)], running: false, lastRun: null,
  };
  const runs: ScriptRun[] = [];
  const state = { declared: [] as ScriptSetting[], stored: {} as Record<string, unknown>, copy: { saved: true, problems: [] as { message: string }[] },
    /** Whether the script ever ran for real, as scripts.get says it. */
    ranLive: true,
    /** Whether a restore leaves the working files equal to the saved version (a restore of the saved version itself). */
    restoreCleans: false,
    /** The teams a Save would break, as scripts.save says them until the person saves and disables. */
    breaks: [] as { teamId: string; team: string; integrations: string[] }[],
    /** What scripts.enable is refused with, when set. */
    enableRefusal: null as string | null };
  /** The use scripts.get gives: the team asked for, or the only one. */
  const detailUse = (teamId?: string) => {
    const u = teamId != null ? script.teams.find((t) => t.teamId === teamId) : script.teams.length === 1 ? script.teams[0] : undefined;
    return u ? { ...u, settings: state.stored, ranLive: state.ranLive } : null;
  };
  let unsaved = false;
  let saveProblems: { message: string; file: string | null; line: number | null }[] = [];
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.list': return [{ ...script, teams: script.teams.map((t) => ({ ...t, lastRun: runs.find((r) => (r.teamId ?? 'photos-uid') === t.teamId) ?? null })), lastRun: runs[0] ?? null }];
        case 'scripts.integrations': return [{ name: 'Support Inbox', kind: 'email' }, { name: 'Texts', kind: 'api' }];
        case 'scripts.starters': return [{ id: 'blank', name: 'Blank', description: 'A few lines.' }, { id: 'watch-folder', name: 'Watch a folder', description: 'Handles new files.' }];
        case 'scripts.create': return { ...script, id: 10, name: params.name, saved: false };
        case 'scripts.import': return { ...script, id: 11, name: 'Imported', saved: false };
        case 'scripts.get': return { ...script, teams: script.teams.map((t) => ({ ...t })), id: params.id, unsaved, use: detailUse(params.teamId), manifest: { name: 'Logger', description: '', main: 'main.js', settings: state.declared },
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
        case 'scripts.save': {
          if (saveProblems.length) return { saved: false, problems: saveProblems, breaks: state.breaks };
          if (state.breaks.length && !params.disableBroken) return { saved: false, problems: [], breaks: state.breaks };
          const disabled = state.breaks.map((b) => b.team);
          script.teams = script.teams.filter((t) => !state.breaks.some((b) => b.teamId === t.teamId));
          state.breaks = [];
          unsaved = false;
          return { saved: true, commit: 'def', disabled };
        }
        case 'scripts.history': return [
          { commit: 'def', at: '2026-11-28T10:00:00Z', saverKind: 'cloud', who: 'dana@example.test', summary: 'main.js changed' },
          { commit: 'abc', at: '2026-11-27T09:00:00Z', saverKind: 'person', who: 'dana', summary: 'Created' },
        ];
        case 'scripts.restore': files['main.js'] = '// as it was\n'; unsaved = !state.restoreCleans; return { ok: true };
        case 'scripts.settings': {
          const u = script.teams.find((t) => t.teamId === params.teamId)!;
          state.stored = params.values; u.timeoutMin = params.timeoutMin; u.maxTells = params.maxTells;
          return script;
        }
        case 'scripts.duplicate': return { script: { ...script, id: 12, key: 'logger-copy', name: params.name, teams: params.teamId ? [useOf(params.teamId, 'Ops', 41)] : [] }, ...state.copy };
        case 'scripts.enable':
          if (state.enableRefusal) throw Object.assign(new Error(state.enableRefusal), { code: 'refused' });
          script.teams = [...script.teams, useOf(params.teamId, teams.find((t) => t.id === params.teamId)!.name, 40 + params.teamId.length)].sort((a, b) => a.team.localeCompare(b.team));
          return script;
        case 'scripts.disable': script.teams = script.teams.filter((t) => t.teamId !== params.teamId); return script;
        case 'scripts.export': return { yawbleScript: 1, name: 'Logger', description: 'Logs sessions.', fileName: 'logger.yawble-script.json',
          files: Object.keys(files).sort().map((p) => ({ path: p, text: files[p] })), skipped: ['data.bin'] };
        case 'scripts.delete': return { deleted: true };
        case 'scripts.run': {
          const run: ScriptRun = { id: `ENG-S${500 + runs.length}`, scriptId: 9, teamId: params.teamId, startedBy: 'person', status: 'running', exitCode: null, reason: null,
            commit: null, test: false, working: true, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: null, log: '' };
          runs.unshift(run);
          state.ranLive = true;
          return { started: true, runId: run.id, reason: null };
        }
        case 'scripts.runs': return runs.filter((r) => params.teamId == null || (r.teamId ?? 'photos-uid') === params.teamId);
        case 'scripts.runGet': return runs.find((r) => r.id === params.runId);
        case 'scripts.stop': return { stopped: true };
        case 'teams.agents': return [
          { member: { id: 1, teamId: 'photos-uid', name: 'Manager', role: 'manager' }, kind: 'agent' }, { member: { id: 2, teamId: 'photos-uid', name: 'Describer', role: 'member' } },
          { member: { id: 21, teamId: 'photos-uid', name: 'Logger', role: 'member' }, kind: 'script' },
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
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; localStorage.removeItem('yawble.scriptOpen'); });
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

  it('lists every script with the teams that use it and how the last run went', async () => {
    const f = fake();
    f.runs.push({ id: 'ENG-S7', scriptId: 9, startedBy: 'trigger:4', status: 'failed', exitCode: 1, reason: 'TypeError', commit: 'abc', test: false, working: false, restarts: 0,
      startedAt: '2026-11-28T09:00:00Z', endedAt: '2026-11-28T09:00:02Z' });
    const { w } = await page(f);
    expect(w.find('[data-test=scripts-team]').exists()).toBe(false); // one list of scripts, not a list per team
    expect(w.get('[data-test=script-teams-logger]').text()).toBe('Photos');
    const row = w.get('[data-test=script-logger]');
    expect(row.text()).toContain('Logger');
    expect(row.text()).toContain('Logs sessions.');
    expect(row.text()).toContain('Failed');
  });

  it('scripts that share a name, ignoring case and outer spaces, show their key, and the Delete question names it; the others look as before', async () => {
    const f = fake();
    const call = f.api.call;
    Object.assign(f.api, { call: async (method: string, params: Record<string, any>) => (method === 'scripts.list'
      ? [f.script, { ...f.script, id: 12, key: 'logger-2', name: ' logger ' }, { ...f.script, id: 13, key: 'other', name: 'Other' }]
      : asLoose(call)(method, params)) });
    const { w } = await page(f);
    expect(w.findAll('[data-test^=script-key-]').map((k) => k.text())).toEqual(['logger', 'logger-2']);
    expect(w.get('[data-test=script-other]').text()).not.toContain('other');
    await w.get('[data-test=script-logger]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-delete]').trigger('click');
    expect(await answer(false)).toMatch(/^Delete the script Logger \(logger\)\? Its files, versions and chat are removed\. It is used by Photos: /);
  });

  it('a script no team uses is listed as Unassigned, and New script and Import offer Unassigned', async () => {
    const f = fake();
    f.script.teams = [];
    const { w } = await page(f);
    expect(w.get('[data-test=script-teams-logger]').text()).toBe('Unassigned');
    await w.get('[data-test=scripts-new]').trigger('click');
    expect(w.get('[data-test=scripts-create-team]').findAll('option').map((o) => o.text())).toEqual(['Unassigned', 'Photos', 'Ops']);
    // The team the person is offered first is a team, not Unassigned.
    expect((w.get('[data-test=scripts-create-team]').element as HTMLSelectElement).selectedOptions[0]!.text).toBe('Photos');
    await w.get('[data-test=scripts-create-team]').setValue(w.get('[data-test=scripts-create-team]').findAll('option')[0]!.element.value);
    await w.get('[data-test=scripts-create-name]').setValue('Draft');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.create')[0]!.params).toEqual({ name: 'Draft', description: '' }); // no team: Unassigned
  });

  it('New script and Import work with no team at all', async () => {
    const f = fake();
    const w = mount(ScriptsView, { props: { api: f.api, teams: [] }, attachTo: document.body });
    wrappers.push(w);
    await flushPromises();
    for (const t of ['scripts-new', 'scripts-import']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeUndefined();
    await w.get('[data-test=scripts-new]').trigger('click');
    await w.get('[data-test=scripts-create-name]').setValue('Draft');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.create')[0]!.params).toEqual({ name: 'Draft', description: '' });
  });

  it('New script asks for the team and a name, creates it and opens it', async () => {
    const { w, f } = await page();
    await w.get('[data-test=scripts-new]').trigger('click');
    expect(w.get('[data-test=scripts-create-ok]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=scripts-create-team]').setValue('ops-uid');
    await w.get('[data-test=scripts-create-name]').setValue('Build and check');
    await w.get('[data-test=scripts-create]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.create')[0]!.params).toEqual({ teamId: 'ops-uid', name: 'Build and check', description: '' });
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
    expect(f.of('scripts.create')[0]!.params).toEqual({ teamId: 'photos-uid', name: 'Sort photos', description: '', starter: 'watch-folder' });
  });

  it('Import makes a script of the picked team from a script file and opens it as unsaved working files', async () => {
    const { w, f } = await page();
    await w.get('[data-test=scripts-import]').trigger('click');
    await w.get('[data-test=scripts-import-team]').setValue('ops-uid');
    const text = JSON.stringify({ yawbleScript: 1, name: 'Imported', files: [{ path: 'main.js', text: '' }] });
    await choose(w, 'scripts-import-file', [new File([text], 'imported.yawble-script.json')]);
    await flushPromises();
    expect(f.of('scripts.import')[0]!.params).toEqual({ teamId: 'ops-uid', file: text });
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

  it('coming back to the page opens the script left with unsaved changes; one with none, or one closed, shows the list', async () => {
    // Left with nothing changed: the list.
    const first = await opened();
    const f = first.f;
    let w = first.w;
    w.unmount();
    ({ w } = await page(f));
    expect(w.find('[data-test=script-back]').exists()).toBe(false);
    expect(w.find('[data-test=script-logger]').exists()).toBe(true);
    // Left with unsaved changes: back in the script.
    await w.get('[data-test=script-logger]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-editor]').setValue("log('changed');");
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    w.unmount();
    ({ w } = await page(f));
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(true);
    expect(rows(w)).toEqual(['main.js', 'script.json']);
    // Closed by the person (← Scripts): the list next time, changes or not.
    await w.get('[data-test=script-back]').trigger('click');
    await flushPromises();
    w.unmount();
    ({ w } = await page(f));
    expect(w.find('[data-test=script-back]').exists()).toBe(false);
  });

  it('Discard changes asks once, puts the working files back as the saved version and drops what the editor holds', async () => {
    const { w, f } = await opened();
    f.state.restoreCleans = true;
    expect(w.find('[data-test=script-discard]').exists()).toBe(false); // nothing to discard
    await w.get('[data-test=script-editor]').setValue("log('changed');");
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    await w.get('[data-test="script-file-main.js"]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-editor]').setValue("log('typed and not written yet');");
    await w.get('[data-test=script-discard]').trigger('click');
    expect(await answer(false)).toContain('Discard every change to Logger');
    expect(f.of('scripts.restore')).toHaveLength(0);
    await w.get('[data-test=script-discard]').trigger('click');
    await answer(true);
    expect(f.of('scripts.restore').at(-1)!.params).toEqual({ id: 9, commit: 'abc' });
    expect(f.of('scripts.write')).toHaveLength(1); // the unwritten typing was dropped, not written
    expect(editorText(w)).toContain('// as it was');
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(false);
    expect(w.find('[data-test=script-discard]').exists()).toBe(false);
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

    // A name already there is not written over: the New file dialog stays open and says why.
    await w.get('[data-test=script-new-file]').trigger('click');
    await w.get('[data-test=script-new-file-name]').setValue('main.js');
    await w.get('[data-test=script-naming]').trigger('submit');
    await flushPromises();
    expect(w.get('[data-test=script-naming-error]').text()).toBe('There is already a main.js.');
    expect(w.find('[data-test=scripts-error]').exists()).toBe(false);
    expect(f.files['main.js']).toContain("log('hi')");
    await w.get('[data-test=script-naming-cancel]').trigger('click');
    expect(w.find('[data-test=script-naming]').exists()).toBe(false);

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
    expect(asked.message).toBe('Run Logger for real as Photos? Every tell it sends is sent to the agents, and every integration call it makes happens. This is asked once, before the first run of a script on a team.');
    expect(asked.okLabel).toBe('Run for real');
    await answer(false);
    expect(f.of('scripts.run')).toHaveLength(0);

    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    await answer(true);
    expect(f.of('scripts.run').map((c) => c.params)).toEqual([{ id: 9, teamId: 'photos-uid' }]);

    // It ran for real once: Run starts at once from now on, here and after the script is opened again.
    f.runs[0]!.status = 'succeeded';
    f.push('scripts.runChanged', { ...f.runs[0] });
    await flushPromises();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(confirmState.value).toBeNull();
    expect(f.of('scripts.run')).toHaveLength(2);
  });

  it('a test run an assistant started is listed and marked, and does not count as the first real run', async () => {
    const f = fake();
    f.state.ranLive = false;
    const run = (id: number, startedBy: string, test: boolean): ScriptRun => ({ id: `ENG-S${id}`, scriptId: 9, startedBy, status: 'succeeded', exitCode: 0, reason: null, commit: null, test,
      working: true, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: '2026-11-28T10:00:02Z', log: `output of ${id}` });
    f.runs.push(run(503, 'test:concierge', true), run(502, 'test:program:Editor', true), run(501, 'test', true), run(500, 'trigger:4', false));
    const { w } = await opened(f);
    expect(w.get('[data-test=script-run-status]').text()).toBe('Test run by the Concierge ENG-S503 · Succeeded');
    expect(w.get('[data-test=script-log]').text()).toBe('output of 503');
    expect(w.findAll('[data-test=script-runs] option').map((o) => o.text().includes('· test run'))).toEqual([true, true, true, false]);
    await w.get('[data-test=script-runs]').setValue('ENG-S502');
    await flushPromises();
    expect(w.get('[data-test=script-run-status]').text()).toBe('Test run by Editor ENG-S502 · Succeeded');
    await w.get('[data-test=script-runs]').setValue('ENG-S501');
    await flushPromises();
    expect(w.get('[data-test=script-run-status]').text()).toBe('Test run ENG-S501 · Succeeded');

    // The page itself starts no test run: no button, no form.
    expect(w.find('[data-test=script-test-run]').exists()).toBe(false);
    expect(w.find('[data-test=script-test-form]').exists()).toBe(false);
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(confirmState.value?.okLabel).toBe('Run for real');
    expect(confirmState.value?.message).not.toMatch(/test run/i);
    await answer(false);
  });

  it('Run starts a run of the working files and shows its output as it is pushed; Stop is for a going run', async () => {
    const { w, f } = await opened();
    expect(w.get('[data-test=script-log]').text()).toContain('No run yet');
    expect(w.get('[data-test=script-stop]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    expect(w.get('[data-test=script-run-status]').text()).toBe('Run from the editor ENG-S500 · Running');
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
    expect(f.of('scripts.stop')[0]!.params).toEqual({ runId: 'ENG-S500' });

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

  });

  it('a run that is gone when it is picked (an old run is deleted) is said, leaves the list, and the newest run is shown', async () => {
    const f = fake();
    const run = (id: number): ScriptRun => ({ id: `ENG-S${id}`, scriptId: 9, startedBy: 'trigger:4', status: 'succeeded', exitCode: 0, reason: null, commit: 'abc', test: false,
      working: false, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: '2026-11-28T10:00:02Z', log: `output of ${id}` });
    f.runs.push(run(502), run(501), run(500));
    const { w } = await opened(f);
    expect(w.get('[data-test=script-run-status]').text()).toContain('502');
    expect(w.findAll('[data-test=script-runs] option')).toHaveLength(3);

    // The daily prune takes run 500 while the page lists it.
    f.runs.pop();
    const call = asLoose(f.api.call);
    f.api.call = (async (method: string, params: Record<string, any>) => {
      if (method === 'scripts.runGet' && params.runId === 'ENG-S500') throw Object.assign(new Error('there is no script run 500 any more'), { code: 'not_found' });
      return call(method, params);
    }) as typeof f.api.call;
    await w.get('[data-test=script-runs]').setValue('ENG-S500');
    await flushPromises();

    expect(w.find('[data-test=scripts-error]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toContain('Run ENG-S500 is no longer kept');
    expect(w.findAll('[data-test=script-runs] option').map((o) => o.attributes('value'))).toEqual(['ENG-S502', 'ENG-S501']);
    // The run on screen stays the one that was shown.
    expect(w.get('[data-test=script-run-status]').text()).toContain('502');
    expect(w.get('[data-test=script-log]').text()).toBe('output of 502');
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

  it('the more menu holds Settings, Teams…, Duplicate, Export and Delete', async () => {
    const f = fake();
    f.state.declared = [{ name: 'threshold', type: 'float', label: 'Threshold', default: 0.5 }, { name: 'label', type: 'string', label: 'Label' }, { name: 'count', type: 'int', label: 'Count' }];
    const { w } = await opened(f);
    expect(w.find('[data-test=script-menu]').exists()).toBe(false);
    const more = w.get('[data-test=script-more]');
    await more.trigger('click');
    expect(more.attributes('aria-expanded')).toBe('true');
    expect(w.get('[data-test=script-menu]').findAll('[role=menuitem]').map((b) => b.text())).toEqual(['Settings', 'Teams…', 'Duplicate', 'Export', 'Delete']);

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
    expect(f.of('scripts.settings')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid', values: { threshold: 0.8, count: 3 }, timeoutMin: 45, maxTells: 5 });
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

    // Duplicate: a new, separate script, Unassigned unless a team is picked; it is opened, and the note says what it is.
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-duplicate-open]').trigger('click');
    await flushPromises();
    expect((w.get('[data-test=script-duplicate-name]').element as HTMLInputElement).value).toBe('Logger copy');
    expect(w.get('[data-test=script-duplicate-team]').findAll('option').map((o) => o.text())).toEqual(['Unassigned', 'Photos', 'Ops']);
    await w.get('[data-test=script-duplicate]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.duplicate')[0]!.params).toEqual({ id: 9, name: 'Logger copy' });
    expect(f.of('scripts.get').at(-1)!.params.id).toBe(12);
    expect(w.get('[data-test=script-note]').text()).toBe('This is the duplicate. No team uses it yet. Nothing links it to the script it was made from.');
    f.state.copy = { saved: false, problems: [{ message: "Ops has no integration 'Texting'" }] };
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-duplicate-open]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-duplicate-name]').setValue('Ops logger');
    await w.get('[data-test=script-duplicate-team]').setValue('ops-uid');
    await w.get('[data-test=script-duplicate]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.duplicate')[1]!.params).toEqual({ id: 12, name: 'Ops logger', teamId: 'ops-uid' });
    expect(w.get('[data-test=script-note]').text()).toContain("This is the duplicate, enabled on Ops.");
    expect(w.get('[data-test=script-note]').text()).toContain("It is not saved yet: Ops has no integration 'Texting'.");
    await w.get('[data-test=script-back]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-logger]').trigger('click');
    await flushPromises();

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
    expect(await answer(true)).toBe('Delete the script Logger? Its files, versions and chat are removed. It is used by Photos: that team loses its member for it, with its triggers, setting values, saved values and runs.');
    expect(f.of('scripts.delete')[0]!.params).toEqual({ id: 9 });
    expect(w.find('[data-test=script-logger]').exists()).toBe(true);
  });

  it('a script that is not saved yet cannot be exported; it can be duplicated and deleted', async () => {
    const f = fake();
    f.script.saved = false;
    const { w } = await opened(f);
    await w.get('[data-test=script-more]').trigger('click');
    expect(w.get('[data-test=script-export]').attributes('disabled')).toBeDefined();
    for (const t of ['script-duplicate-open', 'script-delete']) expect(w.get(`[data-test=${t}]`).attributes('disabled'), t).toBeUndefined();
  });

  it('an Unassigned script is edited and saved, and Run, Debug and Settings are off with a line saying to enable it on a team first', async () => {
    const f = fake();
    f.script.teams = [];
    const { w } = await opened(f);
    expect(w.get('[data-test=script-unassigned]').text()).toBe('Unassigned');
    expect(w.get('[data-test=script-unassigned-note]').text()).toContain('No team uses this script yet. You can edit, check and save it; to run it, enable it on a team first');
    expect(w.find('[data-test=script-run-as]').exists()).toBe(false);
    expect(w.get('[data-test=script-run]').attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=script-run]').attributes('title')).toContain('Enable it on a team first');
    expect(w.get('[data-test=script-debug]').attributes('disabled')).toBeDefined();
    expect(f.of('scripts.runs')).toHaveLength(0); // it has no runs to ask for
    expect(w.get('[data-test=script-log]').text()).toContain('No team uses this script yet, so it has no runs.');
    await w.get('[data-test=script-more]').trigger('click');
    expect(w.get('[data-test=script-settings-open]').attributes('disabled')).toBeDefined();
    // It is edited and saved like any other.
    await w.get('[data-test=script-editor]').setValue('// draft\n');
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    expect(f.files['main.js']).toBe('// draft\n');
    expect(w.get('[data-test=script-note]').text()).toBe('Saved. No team uses this script yet: enable it on a team (Teams…) to run it.');
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')).toHaveLength(0);

    // The line's link opens Teams…; enabled on a team, Run is on and runs as that team.
    await w.get('[data-test=script-unassigned-teams]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-team-switch-ops-uid]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.enable')[0]!.params).toEqual({ id: 9, teamId: 'ops-uid' });
    await w.get('[data-test=script-teams-close]').trigger('click');
    expect(w.find('[data-test=script-unassigned-note]').exists()).toBe(false);
    expect(w.get('[data-test=script-teams]').text()).toBe('Ops');
    expect(w.get('[data-test=script-run]').attributes('disabled')).toBeUndefined();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, teamId: 'ops-uid' });
  });

  it('Teams… enables the script on a team and, after asking once, disables it; a refusal is shown in the dialog', async () => {
    const { w, f } = await opened();
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-teams-open]').trigger('click');
    await flushPromises();
    const on = (id: string) => (w.get(`[data-test=script-team-switch-${id}]`).element as HTMLInputElement).checked;
    expect([on('photos-uid'), on('ops-uid')]).toEqual([true, false]);

    // The team lacks an integration the script names: the core's words, with the names, and nothing changes.
    f.state.enableRefusal = "Ops has no integration 'Texting', which Logger calls";
    await w.get('[data-test=script-team-switch-ops-uid]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-teams-error]').text()).toBe("Ops has no integration 'Texting', which Logger calls");
    expect(on('ops-uid')).toBe(false);
    f.state.enableRefusal = null;
    await w.get('[data-test=script-team-switch-ops-uid]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=script-teams-error]').exists()).toBe(false);
    expect([on('photos-uid'), on('ops-uid')]).toEqual([true, true]);
    expect(w.get('[data-test=script-teams]').text()).toBe('OpsPhotos');

    // Turning one off asks once and says what goes with it; Cancel changes nothing.
    await w.get('[data-test=script-team-switch-photos-uid]').trigger('click');
    expect(await answer(false)).toBe("Disable Logger on Photos? The team's member for it is removed with its triggers, its setting values, its saved values and its runs on Photos. "
      + 'Its data folder stays on disk. The script itself and the other teams that use it are not changed.');
    expect(f.of('scripts.disable')).toHaveLength(0);
    await w.get('[data-test=script-team-switch-photos-uid]').trigger('click');
    await answer(true);
    expect(f.of('scripts.disable')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    expect([on('photos-uid'), on('ops-uid')]).toEqual([false, true]);
    expect(w.get('[data-test=script-teams]').text()).toBe('Ops');
  });

  it('with more than one team, Run as picks the team: its settings, its runs and Run are that team\'s, and the pick is kept', async () => {
    localStorage.removeItem('yawble.scriptRunAs.9');
    const f = fake();
    f.script.teams = [{ ...f.script.teams[0]!, useId: 34, teamId: 'ops-uid', team: 'Ops', memberId: 44 }, f.script.teams[0]!];
    f.runs.push({ id: 'ENG-S7', scriptId: 9, teamId: 'photos-uid', startedBy: 'trigger:4', status: 'failed', exitCode: 1, reason: 'TypeError', commit: 'abc', test: false, working: false, restarts: 0, startedAt: '', endedAt: '', log: 'photos failed' });
    const { w } = await opened(f);
    // Hidden with exactly one team; here it lists both, and starts on the first.
    const runAs = () => w.get('[data-test=script-run-as]');
    expect(runAs().findAll('option').map((o) => o.text())).toEqual(['Ops', 'Photos']);
    expect((runAs().element as HTMLSelectElement).value).toBe('ops-uid');
    expect(f.of('scripts.get').at(-1)!.params).toEqual({ id: 9, teamId: 'ops-uid' });
    expect(f.of('scripts.runs').at(-1)!.params).toEqual({ id: 9, teamId: 'ops-uid', limit: 20 });
    expect(w.get('[data-test=script-log]').text()).toBe('No run as Ops yet. Run starts this script as the editor shows it.');

    await runAs().setValue('photos-uid');
    await flushPromises();
    expect(localStorage.getItem('yawble.scriptRunAs.9')).toBe('photos-uid');
    expect(f.of('scripts.get').at(-1)!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    expect(f.of('scripts.runs').at(-1)!.params).toEqual({ id: 9, teamId: 'photos-uid', limit: 20 });
    expect(w.get('[data-test=script-log]').text()).toBe('photos failed');
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    await w.get('[data-test=script-more]').trigger('click');
    await w.get('[data-test=script-settings-open]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-settings-team]').text()).toContain("These are Photos's values.");
    await w.get('[data-test=script-settings]').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.settings')[0]!.params.teamId).toBe('photos-uid');

    // The pick is remembered for the script.
    await w.get('[data-test=script-back]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-logger]').trigger('click');
    await flushPromises();
    expect((runAs().element as HTMLSelectElement).value).toBe('photos-uid');
    localStorage.removeItem('yawble.scriptRunAs.9');
  });

  it('a Save that would break a team lists the teams and offers Cancel, or Save and disable on those teams', async () => {
    const f = fake();
    f.script.teams = [{ ...f.script.teams[0]!, useId: 34, teamId: 'ops-uid', team: 'Ops', memberId: 44 }, f.script.teams[0]!];
    f.state.breaks = [{ teamId: 'ops-uid', team: 'Ops', integrations: ['Texting', 'Billing'] }];
    const { w } = await opened(f);
    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.save')[0]!.params).toEqual({ id: 9 });
    expect(w.get('[data-test=script-break-ops-uid]').text()).toBe("Ops has no integration 'Texting', 'Billing'");
    expect(w.get('[data-test=script-breaks]').text()).toContain('Nothing was saved.');
    expect(w.find('[data-test=script-note]').exists()).toBe(false);

    // Cancel saves nothing and disables nothing.
    await w.get('[data-test=script-breaks-cancel]').trigger('click');
    expect(w.find('[data-test=script-breaks]').exists()).toBe(false);
    expect(f.of('scripts.save')).toHaveLength(1);
    expect(f.script.teams.map((t) => t.team)).toEqual(['Ops', 'Photos']);

    await w.get('[data-test=script-save]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=script-breaks-disable]').text()).toBe('Save and disable on Ops');
    await w.get('[data-test=script-breaks-disable]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.save').at(-1)!.params).toEqual({ id: 9, disableBroken: true });
    expect(w.find('[data-test=script-breaks]').exists()).toBe(false);
    expect(w.get('[data-test=script-note]').text()).toBe('Saved, and disabled on Ops: that team no longer uses this script.');
    expect(w.get('[data-test=script-teams]').text()).toBe('Photos');
    expect(w.find('[data-test=script-run-as]').exists()).toBe(false); // one team again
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
    for (const t of ['script-run', 'script-save', 'script-delete', 'script-duplicate-open', 'script-export', 'script-new-file', 'script-new-folder', 'script-upload',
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
    for (const t of ['script-run', 'script-save', 'script-history-open', 'script-settings-open', 'script-duplicate-open', 'script-export', 'script-delete',
      'script-new-file', 'script-new-folder', 'script-upload'])
      expect(w.get(`[data-test="${t}"]`).attributes('disabled'), t).toBeUndefined();
    expect(w.get('[data-test=script-editor]').attributes('readonly')).toBeUndefined();
    await w.get('[data-test=script-run]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.run')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    f.push('scripts.output', { runId: 500, text: 'over the link\n' });
    await flushPromises();
    expect(w.get('[data-test=script-log]').text()).toContain('over the link');
  });

  it('a request to open a script (from its tile) opens it; leaving the page stops listening', async () => {
    const f = fake();
    scriptRequest.value = { id: 9, teamId: 'photos-uid', seq: 1 };
    const { w } = await page(f);
    expect(w.find('[data-test=script-editor]').exists()).toBe(true);
    expect(w.get('[data-test=script-teams]').text()).toBe('Photos');
    w.unmount();
    wrappers = [];
    expect(f.listeners).toHaveLength(0);
  });
});

describe('a script\'s tile on its team\'s page', () => {
  it('shows the last run and opens the script on the Scripts page', async () => {
    const f = fake();
    f.runs.push({ id: 'ENG-S7', scriptId: 9, startedBy: 'trigger:4', status: 'succeeded', exitCode: 0, reason: null, commit: 'abc', test: false, working: false, restarts: 0,
      startedAt: '', endedAt: '' });
    const card = { member: { id: 21, teamId: 'photos-uid', name: 'Logger', role: 'member' }, kind: 'script' } as unknown as AgentCard;
    const w = mount(ScriptMemberPane, { props: { card, api: f.api } });
    wrappers.push(w);
    await flushPromises();
    expect(f.of('scripts.list')[0]!.params).toEqual({ teamId: 'photos-uid' });
    expect(w.get('[data-test=script-member-last]').text()).toContain('Last run ENG-S7: Succeeded');
    expect(w.find('[data-test=script-member-shared]').exists()).toBe(false);
    await w.get('[data-test=script-member-open]').trigger('click');
    expect([scriptRequest.value?.id, scriptRequest.value?.teamId]).toEqual([9, 'photos-uid']); // the designer opens it as this team
  });

  it('shows what this team\'s runs reported, newest first with their time, a Test run\'s marked; nothing reported shows no list', async () => {
    const f = fake();
    const today = new Date(); today.setHours(14, 41, 0, 0);
    f.script.teams[0]!.reports = [
      { id: 2, runId: 'ENG-S8', text: 'Released 2026.12.05.1 for linux', test: false, at: today.toISOString() },
      { id: 1, runId: 'ENG-S6', text: 'would release', test: true, at: '2026-11-03T10:05:00.000Z' },
    ];
    const card = { member: { id: 21, teamId: 'photos-uid', name: 'Logger', role: 'member' }, kind: 'script' } as unknown as AgentCard;
    const w = mount(ScriptMemberPane, { props: { card, api: f.api } });
    wrappers.push(w);
    await flushPromises();
    const lines = w.findAll('[data-test=script-member-report]');
    expect(lines.map((l) => l.get('.report-text').text())).toEqual(['Released 2026.12.05.1 for linux', 'would release']);
    expect(lines[0]!.get('time').text()).toBe(today.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' }));
    expect(lines[1]!.get('time').text()).toContain(new Date('2026-11-03T10:05:00.000Z').toLocaleDateString([], { month: 'short', day: 'numeric' }));
    expect(lines[1]!.text()).toContain('Test run');
    expect(lines[0]!.text()).not.toContain('Test run');

    f.script.teams[0]!.reports = [];
    const quiet = mount(ScriptMemberPane, { props: { card, api: f.api } });
    wrappers.push(quiet);
    await flushPromises();
    expect(quiet.find('[data-test=script-member-reports]').exists()).toBe(false);
  });

  it('shows this team\'s own last run of a script other teams use too, and says who else uses it', async () => {
    const f = fake();
    f.script.teams = [{ ...f.script.teams[0]!, useId: 34, teamId: 'ops-uid', team: 'Ops', memberId: 44 }, f.script.teams[0]!];
    f.runs.push({ id: 'ENG-S8', scriptId: 9, teamId: 'ops-uid', startedBy: 'person', status: 'failed', exitCode: 1, reason: 'Ops failed', commit: 'abc', test: false, working: false, restarts: 0, startedAt: '', endedAt: '' });
    f.runs.push({ id: 'ENG-S7', scriptId: 9, teamId: 'photos-uid', startedBy: 'trigger:4', status: 'succeeded', exitCode: 0, reason: null, commit: 'abc', test: false, working: false, restarts: 0, startedAt: '', endedAt: '' });
    const card = { member: { id: 21, teamId: 'photos-uid', name: 'Logger', role: 'member' }, kind: 'script' } as unknown as AgentCard;
    const w = mount(ScriptMemberPane, { props: { card, api: f.api } });
    wrappers.push(w);
    await flushPromises();
    expect(w.get('[data-test=script-member-last]').text()).toContain('Last run ENG-S7: Succeeded');
    expect(w.get('[data-test=script-member-shared]').text()).toContain('Also used by Ops');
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
    expect(['person', 'test', 'test:concierge', 'test:program:Editor', 'tell', 'trigger:4', 'agent:Tester', 'concierge', 'program:Editor'].map(startedByText))
      .toEqual(['Run from the editor', 'Test run', 'Test run by the Concierge', 'Test run by Editor', 'A tell', 'A trigger', 'Run by Tester', 'Run by the Concierge', 'Run by Editor']);
  });
});
