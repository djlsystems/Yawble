// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { EditorView, runScopeHandlers } from '@codemirror/view';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import ScriptEditor from '../../src/renderer/src/scripts/ScriptEditor.vue';
import ScriptDebugPanel from '../../src/renderer/src/scripts/ScriptDebugPanel.vue';
import { createCodeEditor } from '../../src/renderer/src/scripts/codeEditor';
import {
  debugMoveOf, foldFrames, holdsBreakpoints, pausedText, plainEditor, scopeText, scriptRequest,
  type Breakpoint, type DebugFrame, type DebugPaused, type DebugState, type ScriptRun, type ScriptSummary,
} from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { confirmState } from '../../src/renderer/src/confirm';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

// Breakpoints and a Debug run in the window: the editor's breakpoint gutter and paused-line mark (CodeMirror), the
// Debug button, the panel of a paused run (stack, variables one level at a time, the
// expression box), Continue and the steps with their keys, and what a remote view sees. A fake core only.

const source = "import { log } from 'yawble';\nconst a = 1;\nlog('hi', a);\n";

function editor(options: { breakpoints?: number[]; canSet?: boolean; pausedLine?: number | null } = {}) {
  const parent = document.createElement('div');
  document.body.append(parent);
  const told: number[][] = [];
  const typed: string[] = [];
  const made = createCodeEditor(parent, {
    text: source, path: 'main.js', readOnly: false, problemLines: [], onChange: (t) => typed.push(t),
    ...(options.breakpoints ? { breakpoints: options.breakpoints } : {}),
    ...(options.canSet === false ? {} : { onBreakpoints: (lines: number[]) => told.push(lines) }),
    pausedLine: options.pausedLine ?? null,
  });
  const view = EditorView.findFromDOM(parent.querySelector('.cm-editor') as HTMLElement)!;
  return { parent, editor: made, view, told, typed };
}

afterEach(() => { plainEditor.value = true; });

describe('breakpoints in the CodeMirror editor', () => {
  it('a file that holds breakpoints has a gutter for them left of the line numbers; another file has none', () => {
    const { parent, editor: e } = editor({ breakpoints: [2] });
    const gutters = [...parent.querySelectorAll('.cm-gutters > .cm-gutter')].map((g) => g.className);
    expect(gutters[0]).toContain('cm-breakpoint-gutter');
    expect(gutters.findIndex((c) => c.includes('cm-lineNumbers'))).toBeGreaterThan(0);
    expect(e.breakpoints()).toEqual([2]);
    expect(parent.querySelectorAll('.cm-breakpoint-dot')).toHaveLength(1);

    const none = editor();
    expect(none.parent.querySelector('.cm-breakpoint-gutter')).toBeNull();
    expect(none.editor.breakpoints()).toEqual([]);
    expect([['main.js', 'lib/a.mjs', 'old.cjs', 'script.json', 'README.md'].map(holdsBreakpoints)]).toEqual([[true, true, true, false, false]]);
  });

  it('F9 sets and clears the breakpoint of the cursor\'s line, and each change is told', () => {
    const { editor: e, view, told } = editor({ breakpoints: [] });
    const f9 = () => runScopeHandlers(view, new KeyboardEvent('keydown', { key: 'F9', keyCode: 120 } as KeyboardEventInit), 'editor');
    view.dispatch({ selection: { anchor: view.state.doc.line(3).from + 2 } });
    expect(f9()).toBe(true);
    expect(e.breakpoints()).toEqual([3]);
    view.dispatch({ selection: { anchor: view.state.doc.line(1).from } });
    f9();
    expect(e.breakpoints()).toEqual([1, 3]);
    view.dispatch({ selection: { anchor: view.state.doc.line(3).to } });
    f9();
    expect(e.breakpoints()).toEqual([1]);
    expect(told).toEqual([[3], [1, 3], [1]]);
  });

  it('a breakpoint moves with its line as the text is typed, and lines joined into one keep one', () => {
    const { editor: e, view, told, typed } = editor({ breakpoints: [2, 3] });
    view.dispatch({ changes: { from: 0, insert: '// a line above\n' } });
    expect(e.breakpoints()).toEqual([3, 4]);
    expect(told).toEqual([[3, 4]]);
    // Typing inside a line moves nothing: nothing is told.
    view.dispatch({ changes: { from: view.state.doc.line(3).to, insert: ' // more' } });
    expect(told).toHaveLength(1);
    // Lines 3 and 4 become one line: one breakpoint.
    view.dispatch({ changes: { from: view.state.doc.line(3).to, to: view.state.doc.line(4).from, insert: ' ' } });
    expect(e.breakpoints()).toEqual([3]);
    expect(told.at(-1)).toEqual([3]);
    expect(typed).toHaveLength(3);
  });

  it('breakpoints the app sets are shown and not told back; lines the file does not have are dropped', () => {
    const { editor: e, told, parent } = editor({ breakpoints: [1] });
    e.setBreakpoints([3, 99, 0, 3]);
    expect(e.breakpoints()).toEqual([3]);
    expect(parent.querySelectorAll('.cm-breakpoint-dot')).toHaveLength(1);
    // The whole text replaced from outside: the breakpoints stay on their line numbers.
    e.setText('one\ntwo\nthree\nfour\n');
    expect(e.breakpoints()).toEqual([3]);
    expect(told).toEqual([]);
  });

  it('a gutter that only shows breakpoints takes no F9', () => {
    const { editor: e, view } = editor({ breakpoints: [2], canSet: false });
    expect(runScopeHandlers(view, new KeyboardEvent('keydown', { key: 'F9', keyCode: 120 } as KeyboardEventInit), 'editor')).toBe(false);
    expect(e.breakpoints()).toEqual([2]);
  });

  it('marks the line a Debug run is paused on, and clears the mark', () => {
    const { editor: e, parent } = editor({ breakpoints: [2], pausedLine: 2 });
    expect(parent.querySelectorAll('.cm-paused-line')).toHaveLength(1);
    expect(parent.querySelector('.cm-paused-line')!.textContent).toBe('const a = 1;');
    e.setPausedLine(3);
    expect(parent.querySelector('.cm-paused-line')!.textContent).toBe("log('hi', a);");
    e.setPausedLine(null);
    expect(parent.querySelector('.cm-paused-line')).toBeNull();
    e.setPausedLine(99); // not a line of the file
    expect(parent.querySelector('.cm-paused-line')).toBeNull();
  });

  it('the editor component passes breakpoints and the paused line on, and emits what the gutter changes', async () => {
    plainEditor.value = false;
    const w = mount(ScriptEditor, { props: { modelValue: source, path: 'main.js', breakpoints: [2], setBreakpoints: true, pausedLine: 2 }, attachTo: document.body });
    await vi.waitFor(() => expect(w.find('.cm-editor').exists()).toBe(true));
    expect(w.findAll('.cm-breakpoint-dot')).toHaveLength(1);
    expect(w.findAll('.cm-paused-line')).toHaveLength(1);
    const view = EditorView.findFromDOM(w.get('.cm-editor').element as HTMLElement)!;
    view.dispatch({ selection: { anchor: view.state.doc.line(3).from } });
    runScopeHandlers(view, new KeyboardEvent('keydown', { key: 'F9', keyCode: 120 } as KeyboardEventInit), 'editor');
    expect(w.emitted('breakpoints')).toEqual([[[2, 3]]]);
    await w.setProps({ breakpoints: [1], pausedLine: null });
    expect(w.findAll('.cm-breakpoint-dot')).toHaveLength(1);
    expect(w.findAll('.cm-paused-line')).toHaveLength(0);
    expect(w.emitted('breakpoints')).toHaveLength(1); // what its owner set is not emitted back
    w.unmount();

    // A file that holds no breakpoints, and the plain text box, have no gutter for them.
    const json = mount(ScriptEditor, { props: { modelValue: '{}', path: 'script.json', breakpoints: null }, attachTo: document.body });
    await vi.waitFor(() => expect(json.find('.cm-editor').exists()).toBe(true));
    expect(json.find('.cm-breakpoint-gutter').exists()).toBe(false);
    json.unmount();
    plainEditor.value = true;
    const plain = mount(ScriptEditor, { props: { modelValue: source, path: 'main.js', breakpoints: [2], setBreakpoints: true } });
    await flushPromises();
    expect(plain.find('textarea').exists()).toBe(true);
    expect(plain.find('.cm-breakpoint-gutter').exists()).toBe(false);
    plain.unmount();
  });
});

describe('what the window works out about a paused run', () => {
  const key = (k: string, more: Partial<KeyboardEvent> = {}) => debugMoveOf({ key: k, shiftKey: false, ctrlKey: false, altKey: false, metaKey: false, ...more });

  it('F5 continues, F10 steps over, F11 steps into, Shift+F11 steps out; nothing else moves', () => {
    expect([key('F5'), key('F10'), key('F11'), key('F11', { shiftKey: true })]).toEqual(['resume', 'stepOver', 'stepInto', 'stepOut']);
    expect([key('F9'), key('F5', { shiftKey: true }), key('F5', { ctrlKey: true }), key('F10', { altKey: true }), key('F11', { metaKey: true }), key('a')]).toEqual([null, null, null, null, null, null]);
  });

  it('says where it is paused, and names a group of variables', () => {
    expect(pausedText({ reason: 'breakpoint', file: 'main.js', line: 12, error: null })).toBe('Paused at main.js:12');
    expect(pausedText({ reason: 'error', file: 'lib/a.js', line: 3, error: 'TypeError' })).toBe('Paused on an uncaught error at lib/a.js:3');
    expect(pausedText({ reason: 'step', file: null, line: 0, error: null })).toBe('Paused');
    expect(scopeText({ type: 'local', name: 'sort', ref: 'o1' })).toBe('Local (sort)');
    expect(scopeText({ type: 'module', name: null, ref: 'o2' })).toBe('Module');
    expect(scopeText({ type: 'closure', name: null, ref: 'o3' })).toBe('Closure');
  });

  it('folds each run of frames that are not the script\'s own into one row', () => {
    const f = (index: number, own: boolean): DebugFrame => ({ index, function: `f${index}`, file: own ? 'main.js' : null, line: 1, column: 1, own, scopes: [] });
    const rows = foldFrames([f(0, false), f(1, true), f(2, true), f(3, false), f(4, false), f(5, true), f(6, false)]);
    expect(rows.map((r) => ('frame' in r ? `own ${r.frame.index}` : `folded ${r.folded.map((x) => x.index).join()}`)))
      .toEqual(['folded 0', 'own 1', 'own 2', 'folded 3,4', 'own 5', 'folded 6']);
  });
});

// ---------------------------------------------------------------- the page

const teams = [{ id: 'photos-uid', name: 'Photos' }] as TeamSummary[];

const frames: DebugFrame[] = [
  { index: 0, function: 'request', file: null, line: 30, column: 1, own: false, scopes: [] },
  { index: 1, function: 'sort', file: 'lib/pipes.js', line: 2, column: 3, own: true, scopes: [{ type: 'local', name: 'sort', ref: 'scope-sort' }, { type: 'module', name: null, ref: 'scope-module' }] },
  { index: 2, function: '(top level)', file: 'main.js', line: 3, column: 1, own: true, scopes: [{ type: 'module', name: null, ref: 'scope-main' }] },
  { index: 3, function: 'run', file: null, line: 500, column: 1, own: false, scopes: [] },
  { index: 4, function: 'processTicksAndRejections', file: null, line: 104, column: 1, own: false, scopes: [] },
];
const pausedAt = (more: Partial<DebugPaused> = {}): DebugPaused => ({
  reason: 'breakpoint', file: 'lib/pipes.js', line: 2, error: null, since: '2026-11-29T10:00:00.000Z', holding: ['one of the 4 script run slots', 'the heavy-work lease'], frames, ...more,
});

function fake() {
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const files: Record<string, string> = { 'main.js': source, 'lib/pipes.js': 'export function sort(list) {\n  return list;\n}\n', 'script.json': '{ "name": "Logger" }' };
  const script: ScriptSummary = {
    id: 9, key: 'logger', name: 'Logger', description: '', teams: [{ useId: 33, teamId: 'photos-uid', team: 'Photos', memberId: 21, member: 'Logger', timeoutMin: null, maxTells: 20, running: false, lastRun: null }],
    saved: true, savedCommit: 'abc', updatedAt: '', running: false, lastRun: null,
  };
  const runs: ScriptRun[] = [];
  const state = { ranLive: true, breakpoints: [{ path: 'main.js', line: 2 }] as Breakpoint[], debug: { runId: null, paused: null } as DebugState, refuse: null as string | null };
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.list': return [script];
        case 'scripts.get': return { ...script, unsaved: false, use: { ...script.teams[0]!, settings: {}, ranLive: state.ranLive }, manifest: { name: 'Logger', description: '', main: 'main.js', settings: [] },
          files: Object.keys(files).sort().map((p) => ({ path: p, size: files[p]!.length, folder: false })) };
        case 'scripts.read': return { path: params.path, text: files[params.path] };
        case 'scripts.write': files[params.path] = params.text; return { ok: true };
        case 'scripts.runs': return runs;
        case 'scripts.runGet': return runs.find((r) => r.id === params.runId);
        case 'scripts.stop': return { stopped: true };
        case 'scripts.breakpoints': return state.breakpoints;
        case 'scripts.breakpointsSet':
          state.breakpoints = [...state.breakpoints.filter((b) => b.path !== params.path), ...(params.lines as number[]).map((line) => ({ path: params.path as string, line }))];
          return state.breakpoints;
        case 'scripts.debugState': return state.debug;
        case 'scripts.debugStart': {
          const run: ScriptRun = { id: `ENG-S${700 + runs.length}`, scriptId: 9, startedBy: 'person', status: 'running', exitCode: null, reason: null,
            commit: null, test: false, working: true, restarts: 0, startedAt: '2026-11-29T10:00:00Z', endedAt: null, log: '', debug: true };
          runs.unshift(run);
          state.debug = { runId: run.id, paused: null };
          return { started: true, runId: run.id, reason: null };
        }
        case 'scripts.debugCommand': if (state.refuse) throw new Error(state.refuse); return { ok: true };
        case 'scripts.debugProperties':
          if (params.ref === 'scope-sort') return { properties: [{ name: 'list', value: { type: 'object', subtype: 'array', text: 'Array(2)', ref: 'obj-list' } }, { name: 'n', value: { type: 'number', text: '4' } }], more: 0 };
          if (params.ref === 'obj-list') return { properties: [{ name: '0', value: { type: 'string', text: '"a.jpg"' } }, { name: '1', value: { type: 'string', text: '"b.jpg"' } }], more: 3 };
          if (params.ref === 'scope-main') return { properties: [{ name: 'a', value: { type: 'number', text: '1' } }], more: 0 };
          return { properties: [], more: 0 };
        case 'scripts.debugEvaluate':
          if (params.expression === 'nope.x') return { error: 'ReferenceError: nope is not defined' };
          return { value: params.expression === 'list' ? { type: 'object', subtype: 'array', text: 'Array(2)', ref: 'obj-list' } : { type: 'number', text: '8' } };
        case 'teams.agents': return [];
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return {
    api, calls, files, runs, state,
    push: (event: string, data: unknown) => listeners.forEach((l) => l({ event, data })),
    of: (method: string) => calls.filter((c) => c.method === method),
    /** The run pauses: the core's state changes and it pushes the place. */
    async pause(paused: DebugPaused = pausedAt()) {
      state.debug = { runId: state.debug.runId, paused };
      listeners.forEach((l) => l({ event: 'scripts.debugPaused', data: { id: 9, runId: state.debug.runId, reason: paused.reason, file: paused.file, line: paused.line, error: paused.error } }));
      await flushPromises();
    },
    async resume() {
      state.debug = { runId: state.debug.runId, paused: null };
      listeners.forEach((l) => l({ event: 'scripts.debugResumed', data: { id: 9, runId: state.debug.runId } }));
      await flushPromises();
    },
  };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { applyRemoteAccess('full'); scriptRequest.value = null; try { localStorage.clear(); } catch { /* none */ } });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; confirmState.value?.resolve(false); vi.restoreAllMocks(); });

async function opened(f = fake()) {
  const w = mount(ScriptsView, { props: { api: f.api, teams }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=script-logger]').trigger('click');
  await flushPromises();
  return { w, f };
}
async function debugging(f = fake()) {
  const o = await opened(f);
  await o.w.get('[data-test=script-debug]').trigger('click');
  await flushPromises();
  return o;
}
const press = (key: string, more: KeyboardEventInit = {}) => {
  const e = new KeyboardEvent('keydown', { key, bubbles: true, cancelable: true, ...more });
  document.dispatchEvent(e);
  return e;
};

describe('breakpoints on the Scripts page', () => {
  it('reads the script\'s breakpoints, gives the open file\'s to the editor, and keeps what the gutter changes', async () => {
    const { w, f } = await opened();
    expect(f.of('scripts.breakpoints')[0]!.params).toEqual({ id: 9 });
    const ed = w.getComponent(ScriptEditor);
    expect(ed.props('breakpoints')).toEqual([2]);
    expect(ed.props('setBreakpoints')).toBe(true);

    ed.vm.$emit('breakpoints', [2, 3]);
    await flushPromises();
    expect(f.of('scripts.breakpointsSet')[0]!.params).toEqual({ id: 9, path: 'main.js', lines: [2, 3] });
    expect(w.getComponent(ScriptEditor).props('breakpoints')).toEqual([2, 3]);

    // The core says they changed (a Debug run moved one, a file was renamed, another window): shown as it says.
    f.push('scripts.breakpointsChanged', { id: 9, breakpoints: [{ path: 'main.js', line: 3 }, { path: 'lib/pipes.js', line: 2 }] });
    await flushPromises();
    expect(w.getComponent(ScriptEditor).props('breakpoints')).toEqual([3]);
    f.push('scripts.breakpointsChanged', { id: 77, breakpoints: [] }); // another script's
    await flushPromises();
    expect(w.getComponent(ScriptEditor).props('breakpoints')).toEqual([3]);

    // A file that is not JavaScript holds none.
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await flushPromises();
    await w.get('[data-test=script-manifest-toggle]').trigger('click');
    await flushPromises();
    expect(w.getComponent(ScriptEditor).props('breakpoints')).toBeNull();
  });
});

describe('Debug on the Scripts page', () => {
  it('Debug starts a Debug run of the working files for real, after what is typed is written', async () => {
    const { w, f } = await opened();
    await w.get('[data-test=script-editor]').setValue('// typed\n');
    await w.get('[data-test=script-debug]').trigger('click');
    await flushPromises();
    expect(f.files['main.js']).toBe('// typed\n');
    expect(f.of('scripts.debugStart')[0]!.params).toEqual({ id: 9, teamId: 'photos-uid' });
    expect(f.of('scripts.run')).toHaveLength(0);
    expect(w.get('[data-test=script-run-debug]').text()).toBe('Debug run');
    expect(w.get('[data-test=script-debug]').attributes('disabled')).toBeDefined(); // one run at a time
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(false);          // going, not paused
  });

  it('the first run for real of a script asks before it debugs, as Run does', async () => {
    const f = fake();
    f.state.ranLive = false;
    const { w } = await opened(f);
    await w.get('[data-test=script-debug]').trigger('click');
    await flushPromises();
    expect(confirmState.value!.message).toBe('Debug Logger for real as Photos? Every tell it sends is sent to the agents, and every integration call it makes happens. This is asked once, before the first run of a script on a team.');
    confirmState.value!.resolve(false);
    await flushPromises();
    expect(f.of('scripts.debugStart')).toHaveLength(0);
    await w.get('[data-test=script-debug]').trigger('click');
    await flushPromises();
    confirmState.value!.resolve(true);
    await flushPromises();
    expect(f.of('scripts.debugStart')).toHaveLength(1);
  });

  it('Debug is one plain button: it has no menu and no way to make its run a test run', async () => {
    const { w } = await opened();
    expect(w.find('[data-test=script-debug-options]').exists()).toBe(false);
    expect(w.find('[data-test=script-debug-menu]').exists()).toBe(false);
    expect(w.find('[data-test=script-debug-test]').exists()).toBe(false);
    expect(w.get('[data-test=script-debug]').attributes('title')).toContain('for real');
  });

  it('a pause opens the paused file, marks the line and shows the panel; Continue and the steps go to the run, by button and by key', async () => {
    const { w, f } = await debugging();
    await f.pause();
    // The editor is on the paused file with its line marked; the page says where.
    expect(w.getComponent(ScriptEditor).props('path')).toBe('lib/pipes.js');
    expect(w.getComponent(ScriptEditor).props('pausedLine')).toBe(2);
    expect(w.get('[data-test=script-paused]').text()).toBe('paused at lib/pipes.js:2');
    expect(w.get('[data-test=script-run-paused]').text()).toBe('Paused at lib/pipes.js:2');
    const panel = w.get('[data-test=script-debug-panel]');
    expect(panel.get('[data-test=debug-why]').text()).toBe('Paused at lib/pipes.js:2, on a breakpoint');
    expect(panel.get('[data-test=debug-holding]').text()).toContain('this run holds one of the 4 script run slots; the heavy-work lease');
    expect(panel.get('[data-test=debug-holding]').text()).toContain('30 minutes');

    await panel.get('[data-test=debug-stepOver]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.debugCommand').at(-1)!.params).toEqual({ runId: 'ENG-S700', command: 'stepOver' });
    // Until the run answers with its next pause, no second move is sent.
    expect(press('F5').defaultPrevented).toBe(true);
    await flushPromises();
    expect(f.of('scripts.debugCommand')).toHaveLength(1);

    await f.resume();
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(false);
    expect(w.getComponent(ScriptEditor).props('pausedLine')).toBeNull();
    await f.pause(pausedAt({ reason: 'step', line: 3 }));
    expect(w.get('[data-test=debug-why]').text()).toBe('Paused at lib/pipes.js:3');

    for (const [key, more, move] of [['F5', {}, 'resume'], ['F10', {}, 'stepOver'], ['F11', {}, 'stepInto'], ['F11', { shiftKey: true }, 'stepOut']] as const) {
      expect(press(key, more).defaultPrevented).toBe(true);
      await flushPromises();
      expect(f.of('scripts.debugCommand').at(-1)!.params).toEqual({ runId: 'ENG-S700', command: move });
      await f.resume();
      await f.pause(pausedAt({ reason: 'step', line: 3 }));
    }
    // A key that is not a move, and any key once the run goes on, is left alone.
    expect(press('F9').defaultPrevented).toBe(false);
    await f.resume();
    const before = f.of('scripts.debugCommand').length;
    expect(press('F5').defaultPrevented).toBe(false);
    expect(f.of('scripts.debugCommand')).toHaveLength(before);
  });

  it('a move the run refuses says why and leaves the buttons usable', async () => {
    const { w, f } = await debugging();
    await f.pause();
    f.state.refuse = 'the run did not answer';
    await w.get('[data-test=debug-resume]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=scripts-error]').text()).toContain('the run did not answer');
    expect(w.get('[data-test=debug-resume]').attributes('disabled')).toBeUndefined();
  });

  it('Stop in the panel ends the paused run, and the run\'s end takes the panel away', async () => {
    const { w, f } = await debugging();
    await f.pause();
    await w.get('[data-test=debug-stop]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.stop').at(-1)!.params).toEqual({ runId: 'ENG-S700' });
    f.runs[0] = { ...f.runs[0]!, status: 'stopped', reason: 'stopped', endedAt: '2026-11-29T10:01:00Z' };
    f.state.debug = { runId: null, paused: null };
    f.push('scripts.runChanged', f.runs[0]);
    await flushPromises();
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(false);
    expect(w.find('[data-test=script-paused]').exists()).toBe(false);
    expect(w.get('[data-test=script-debug]').attributes('disabled')).toBeUndefined();
  });

  it('a run-ended push that still carries the bare run number clears the paused state of the run named "ENG-S700"', async () => {
    const { w, f } = await debugging();
    await f.pause();
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(true);
    f.runs[0] = { ...f.runs[0]!, status: 'stopped', reason: 'stopped', endedAt: '2026-11-29T10:01:00Z' };
    f.push('scripts.runChanged', { ...f.runs[0], id: 700 });
    await flushPromises();
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(false);
    expect(w.get('[data-test=script-debug]').attributes('disabled')).toBeUndefined();
  });

  it('a script opened while its Debug run is paused shows the pause', async () => {
    const f = fake();
    f.runs.push({ id: 'ENG-S700', scriptId: 9, startedBy: 'person', status: 'running', exitCode: null, reason: null, commit: null, test: false, working: true, restarts: 0,
      startedAt: '2026-11-29T10:00:00Z', endedAt: null, log: '', debug: true });
    f.state.debug = { runId: 'ENG-S700', paused: pausedAt({ file: 'main.js', line: 3 }) };
    const { w } = await opened(f);
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(true);
    expect(w.getComponent(ScriptEditor).props('pausedLine')).toBe(3);
  });

  it('a Visitor in the cloud sees the breakpoints and that the run is paused, no Debug, no gutter clicks and no panel; full access gets them', async () => {
    const f = fake();
    (f.api as { remote?: boolean }).remote = true;
    f.runs.push({ id: 'ENG-S700', scriptId: 9, startedBy: 'person', status: 'running', exitCode: null, reason: null, commit: null, test: false, working: true, restarts: 0,
      startedAt: '2026-11-29T10:00:00Z', endedAt: null, log: '', debug: true });
    f.state.debug = { runId: 'ENG-S700', paused: { reason: 'breakpoint', file: 'main.js', line: 2, error: null, holding: ['one of the 4 script run slots'] } };
    applyRemoteAccess('read');
    const { w } = await opened(f);
    expect(w.find('[data-test=script-debug]').exists()).toBe(false);
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(false);
    expect(w.get('[data-test=script-paused-note]').text()).toContain('Paused at main.js:2');
    expect(w.get('[data-test=script-paused]').text()).toBe('paused at main.js:2');
    const ed = w.getComponent(ScriptEditor);
    expect([ed.props('breakpoints'), ed.props('setBreakpoints'), ed.props('pausedLine')]).toEqual([[2], false, 2]);
    ed.vm.$emit('breakpoints', [5]);
    await flushPromises();
    expect(f.of('scripts.breakpointsSet')).toHaveLength(0);
    expect(press('F5').defaultPrevented).toBe(false);
    expect(f.of('scripts.debugCommand')).toHaveLength(0);

    // Full access: Debug, the gutter and the paused run's panel, as in the window.
    applyRemoteAccess('full');
    await flushPromises();
    expect(w.find('[data-test=script-debug]').exists()).toBe(true);
    expect(w.getComponent(ScriptEditor).props('setBreakpoints')).toBe(true);
    expect(w.find('[data-test=script-debug-panel]').exists()).toBe(true);
  });
});

describe('the panel of a paused run', () => {
  function panel(paused = pausedAt(), f = fake()) {
    const w = mount(ScriptDebugPanel, { props: { api: f.api, runId: 'ENG-S700', paused }, attachTo: document.body });
    wrappers.push(w);
    return { w, f };
  }

  it('lists the script\'s own frames, folds the others, and shows the top own frame\'s variables', async () => {
    const { w, f } = panel();
    await flushPromises();
    const stack = w.get('[data-test=debug-stack]');
    expect(stack.findAll('button.frame').map((b) => b.text().replace(/\s+/g, ' '))).toEqual([
      '▸ 1 frame inside Node.js or the Yawble module', 'sort lib/pipes.js:2', '(top level) main.js:3', '▸ 2 frames inside Node.js or the Yawble module',
    ]);
    expect(stack.get('[data-test=debug-frame-1]').classes()).toContain('on');
    // The innermost group of the selected frame is open; the others wait for a click.
    expect(f.of('scripts.debugProperties').map((c) => c.params)).toEqual([{ runId: 'ENG-S700', ref: 'scope-sort' }]);
    const vars = w.get('[data-test=debug-variables]');
    expect(vars.get('[data-test=debug-value-n]').text()).toBe('n: 4');
    expect(vars.get('[data-test=debug-value-list]').text()).toContain('list: Array(2)');

    // An object opens one level at a time.
    await vars.get('[data-test=debug-open-list]').trigger('click');
    await flushPromises();
    expect(f.of('scripts.debugProperties').at(-1)!.params).toEqual({ runId: 'ENG-S700', ref: 'obj-list' });
    expect(vars.get('[data-test=debug-value-0]').text()).toBe('0: "a.jpg"');
    expect(vars.text()).toContain('and 3 more');
    await vars.get('[data-test=debug-open-list]').trigger('click');
    expect(vars.find('[data-test=debug-value-0]').exists()).toBe(false);

    // The folded frames open to their names.
    await stack.get('[data-test=debug-folded-3]').trigger('click');
    expect(stack.text()).toContain('processTicksAndRejections');
  });

  it('another frame is selected by a click: its variables are shown and its line is asked to be shown', async () => {
    const { w, f } = panel();
    await flushPromises();
    await w.get('[data-test=debug-frame-2]').trigger('click');
    await flushPromises();
    expect(w.emitted('show')).toEqual([['main.js', 3]]);
    expect(f.of('scripts.debugProperties').at(-1)!.params).toEqual({ runId: 'ENG-S700', ref: 'scope-main' });
    expect(w.get('[data-test=debug-variables]').get('[data-test=debug-value-a]').text()).toBe('a: 1');
    expect(w.get('[data-test=debug-variables] h4').text()).toBe('Variables of (top level)');
  });

  it('the expression box evaluates in the selected frame and keeps what was asked, newest first', async () => {
    const { w, f } = panel();
    await flushPromises();
    expect(w.get('[data-test=debug-evaluate]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=debug-expression]').setValue('n * 2');
    await w.get('[data-test=debug-ask] form').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.debugEvaluate')[0]!.params).toEqual({ runId: 'ENG-S700', frame: 1, expression: 'n * 2' });
    expect((w.get('[data-test=debug-expression]').element as HTMLInputElement).value).toBe('');
    await w.get('[data-test=debug-expression]').setValue('nope.x');
    await w.get('[data-test=debug-ask] form').trigger('submit');
    await flushPromises();
    const results = w.findAll('[data-test=debug-results] > li').map((li) => li.text());
    expect(results).toEqual(['nope.x = ReferenceError: nope is not defined', 'n * 2 = 8']);

    // In the frame the person selected.
    await w.get('[data-test=debug-frame-2]').trigger('click');
    await w.get('[data-test=debug-expression]').setValue('list');
    await w.get('[data-test=debug-ask] form').trigger('submit');
    await flushPromises();
    expect(f.of('scripts.debugEvaluate').at(-1)!.params.frame).toBe(2);
    // A value that is an object opens like a variable.
    await w.get('[data-test=debug-results] .twist').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=debug-results]').text()).toContain('0: "a.jpg"');
  });

  it('the buttons name their keys and send their moves; an uncaught error says the run fails on Continue', async () => {
    const { w } = panel(pausedAt({ reason: 'error', file: 'main.js', line: 3, error: 'TypeError: x is undefined\n    at main.js:3:1', holding: [] }));
    await flushPromises();
    expect(['resume', 'stepOver', 'stepInto', 'stepOut'].map((m) => w.get(`[data-test=debug-${m}]`).text().replace(/\s+/g, ' ')))
      .toEqual(['Continue F5', 'Step over F10', 'Step into F11', 'Step out Shift+F11']);
    expect(w.get('[data-test=debug-why]').text()).toBe('Paused on an uncaught error at main.js:3');
    expect(w.get('[data-test=debug-error]').text()).toBe('TypeError: x is undefined. The values are as they were when it was thrown; Continue lets the run fail.');
    expect(w.find('[data-test=debug-holding]').exists()).toBe(false);
    await w.get('[data-test=debug-stepInto]').trigger('click');
    await w.get('[data-test=debug-stop]').trigger('click');
    expect(w.emitted('move')).toEqual([['stepInto']]);
    expect(w.emitted('stop')).toHaveLength(1);
    await w.setProps({ moving: 'resume' });
    expect(w.get('[data-test=debug-stepOver]').attributes('disabled')).toBeDefined();
  });
});
