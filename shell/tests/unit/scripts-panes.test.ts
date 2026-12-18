// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import { keepCodePane, scriptRequest } from '../../src/renderer/src/scripts/scripts';
import {
  CODE_DEFAULT_W, CODE_MAX_W, CODE_MIN_W, EDITOR_MIN_W, FILES_DEFAULT_W, FILES_MAX_W, FILES_MIN_W, PANE_GAP,
  codePaneShown, paneRowWidth, reloadScriptPanes, renderedPanes, scriptPanes, setScriptPane,
} from '../../src/renderer/src/scripts/scriptPaneSize';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The designer's side panes on the Scripts page: the files list and the code concierge are dragged wider or narrower by
// the handle in the gap beside each (the Teams list's TileGrip), stepped with the arrow keys, put back by a double-click,
// kept for the next visit, and never so wide that the editor has less than its minimum. A fake core only.
const teams = [{ id: 'tm-3', name: 'Photos' }] as TeamSummary[];
const script = { id: 9, key: 'logger', name: 'Logger', description: '', teams: [{ useId: 33, teamId: 'tm-3', team: 'Photos', memberId: 21, member: 'Logger', timeoutMin: null, maxTells: 20, running: false, lastRun: null }], saved: true, running: false, lastRun: null };

function api(): YawbleApi {
  return {
    call: async (method: string) => {
      switch (method) {
        case 'scripts.list': return [script];
        case 'scripts.get': return { ...script, unsaved: false, use: { ...script.teams[0]!, settings: {}, ranLive: true }, manifest: { name: 'Logger', description: '', main: 'main.js', settings: [] }, files: [{ path: 'main.js', size: 3, folder: false }] };
        case 'scripts.read': return { text: 'x\n', hash: 'h1' };
        case 'scripts.runs': return [];
        case 'scripts.proposals': return [];
        case 'scripts.codeChat': return { scriptId: 9, agent: 'claude', messages: [], turn: null };
        default: return null;
      }
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { localStorage.clear(); keepCodePane(true); reloadScriptPanes(); paneRowWidth.value = Infinity; codePaneShown.value = true; applyRemoteAccess('full'); scriptRequest.value = null; });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; });

async function designer() {
  const w = mount(ScriptsView, { props: { api: api(), teams }, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  await w.get('[data-test=script-logger]').trigger('click');
  await flushPromises();
  return w;
}
const columns = (w: VueWrapper) => (w.get('[data-test=script-work]').element as HTMLElement).style.gridTemplateColumns;
const down = (h: any, x = 0) => h.trigger('pointerdown', { clientX: x, clientY: 0, pointerId: 1, button: 0 });
const move = (x: number) => window.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: 0 }));
const up = () => window.dispatchEvent(new MouseEvent('pointerup'));
const cancel = () => window.dispatchEvent(new MouseEvent('pointercancel'));

describe('the Scripts designer\'s pane widths', () => {
  it('starts at the defaults, with a handle beside the files list and one beside the code concierge', async () => {
    const w = await designer();
    expect(columns(w)).toBe(`${FILES_DEFAULT_W}px minmax(0, 1fr) ${CODE_DEFAULT_W}px`);
    const files = w.get('[data-test=script-files-handle-w]');
    const code = w.get('[data-test=script-code-pane-handle-w]');
    expect(files.attributes('aria-label')).toBe('Resize the files list: width');
    expect(code.attributes('aria-label')).toBe('Resize the Concierge pane: width');
    expect(files.attributes('title')).toBe('Drag to resize the files list · double-click to reset');
    expect(files.attributes('aria-valuemin')).toBe(String(FILES_MIN_W));
    expect(code.attributes('aria-valuemax')).toBe(String(CODE_MAX_W));
  });

  it('dragging the files handle right widens the list, live, and the width is kept on release', async () => {
    const w = await designer();
    await down(w.get('[data-test=script-files-handle-w]'), 220);
    move(300);
    await flushPromises();
    expect(columns(w)).toBe(`300px minmax(0, 1fr) ${CODE_DEFAULT_W}px`);
    expect(localStorage.getItem('yawble.scriptPanes')).toBeNull();
    up();
    expect(JSON.parse(localStorage.getItem('yawble.scriptPanes')!)).toEqual({ files: 300, code: CODE_DEFAULT_W });
  });

  it('dragging the code concierge\'s handle left widens it; a cancelled drag changes nothing', async () => {
    const w = await designer();
    const h = w.get('[data-test=script-code-pane-handle-w]');
    await down(h, 900);
    move(800);
    up();
    await flushPromises();
    expect(scriptPanes.value.code).toBe(CODE_DEFAULT_W + 100);
    expect(columns(w)).toBe(`${FILES_DEFAULT_W}px minmax(0, 1fr) ${CODE_DEFAULT_W + 100}px`);
    await down(h, 800);
    move(500);
    cancel();
    await flushPromises();
    expect(scriptPanes.value.code).toBe(CODE_DEFAULT_W + 100);
  });

  it('stays inside its limits, steps with the arrow keys, and a double-click puts the default back', async () => {
    const w = await designer();
    const files = w.get('[data-test=script-files-handle-w]');
    await down(files, 220);
    move(-2000);
    up();
    expect(scriptPanes.value.files).toBe(FILES_MIN_W);
    await down(files, 0);
    move(5000);
    up();
    expect(scriptPanes.value.files).toBe(FILES_MAX_W);
    await files.trigger('keydown', { key: 'ArrowLeft' });
    expect(scriptPanes.value.files).toBe(FILES_MAX_W - 16);
    const code = w.get('[data-test=script-code-pane-handle-w]');
    await code.trigger('keydown', { key: 'ArrowLeft' });
    expect(scriptPanes.value.code).toBe(CODE_DEFAULT_W + 16);
    await files.trigger('dblclick');
    expect(scriptPanes.value).toEqual({ files: FILES_DEFAULT_W, code: CODE_DEFAULT_W + 16 });
    await code.trigger('dblclick');
    expect(scriptPanes.value).toEqual({ files: FILES_DEFAULT_W, code: CODE_DEFAULT_W });
    expect(localStorage.getItem('yawble.scriptPanes')).toBeNull();
  });

  it('keeps the widths for the next visit, and reads a broken or out-of-range value as the limits allow', async () => {
    setScriptPane('files', 180);
    setScriptPane('code', 500);
    reloadScriptPanes();
    const w = await designer();
    expect(columns(w)).toBe('180px minmax(0, 1fr) 500px');
    localStorage.setItem('yawble.scriptPanes', JSON.stringify({ files: 5, code: 99999 }));
    reloadScriptPanes();
    expect(scriptPanes.value).toEqual({ files: FILES_MIN_W, code: CODE_MAX_W });
    localStorage.setItem('yawble.scriptPanes', 'not json');
    reloadScriptPanes();
    expect(scriptPanes.value).toEqual({ files: FILES_DEFAULT_W, code: CODE_DEFAULT_W });
  });

  it('the editor always keeps its minimum: the panes give way in a narrow row, and a drag stops where the editor would shrink', async () => {
    setScriptPane('files', 400);
    setScriptPane('code', 700);
    paneRowWidth.value = 1000;
    // The code concierge gives way first, then the files list.
    expect(renderedPanes.value.code).toBe(1000 - EDITOR_MIN_W - 400 - 2 * PANE_GAP);
    expect(renderedPanes.value.files).toBe(400);
    paneRowWidth.value = 450;
    expect(renderedPanes.value.code).toBe(CODE_MIN_W);
    expect(renderedPanes.value.files).toBe(Math.max(FILES_MIN_W, 450 - EDITOR_MIN_W - CODE_MIN_W - 2 * PANE_GAP));
    // What was chosen is still there for a wider window.
    expect(scriptPanes.value).toEqual({ files: 400, code: 700 });
    paneRowWidth.value = 1000;
    setScriptPane('files', FILES_DEFAULT_W);
    setScriptPane('code', 2000);
    expect(scriptPanes.value.code).toBe(1000 - EDITOR_MIN_W - FILES_DEFAULT_W - 2 * PANE_GAP);
    // Without the code concierge the files list has its room.
    codePaneShown.value = false;
    setScriptPane('files', 2000);
    expect(scriptPanes.value.files).toBe(1000 - EDITOR_MIN_W - PANE_GAP);
  });

  it('with the code concierge hidden there are two columns and one handle', async () => {
    keepCodePane(false);
    const w = await designer();
    expect(columns(w)).toBe(`${FILES_DEFAULT_W}px minmax(0, 1fr)`);
    expect(w.get('[data-test=script-files-handle-w]').isVisible()).toBe(true);
    expect(w.get('[data-test=script-code-pane-handle-w]').isVisible()).toBe(false);
  });
});
