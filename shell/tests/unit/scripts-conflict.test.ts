// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import ScriptsView from '../../src/renderer/src/scripts/ScriptsView.vue';
import { keepCodePane, scriptRequest } from '../../src/renderer/src/scripts/scripts';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

// The editor and the others who write a script's working files (the Concierge, a code concierge turn, another window):
// a write says what the editor last read and the core refuses it when the file changed since; the page then asks:
// reload the file, or overwrite it. A file that changed under an editor with nothing typed is shown as it is now,
// quietly. A fake core that keeps the files, hashes them and refuses as the core does; fake timers.
const teams = [{ id: 'tm-3', name: 'Photos' }] as TeamSummary[];
const script = { id: 9, key: 'logger', name: 'Logger', description: '', teams: [{ useId: 33, teamId: 'tm-3', team: 'Photos', memberId: 21, member: 'Logger', timeoutMin: null, maxTells: 20, running: false, lastRun: null }], saved: true, running: false, lastRun: null };

function fake() {
  const files: Record<string, string> = { 'main.js': '// first\n', 'script.json': '{ "name": "Logger" }' };
  const calls: { method: string; params: Record<string, any> }[] = [];
  const listeners: ((e: CoreEvent) => void)[] = [];
  const hashOf = (text: string | undefined) => (text === undefined ? '' : `h:${text}`);
  const push = (event: string, data: unknown) => listeners.forEach((l) => l({ event, data }));
  const api = {
    call: async (method: string, params: Record<string, any>) => {
      calls.push({ method, params });
      switch (method) {
        case 'scripts.list': return [script];
        case 'scripts.get': return { ...script, unsaved: false, use: { ...script.teams[0]!, settings: {}, ranLive: true }, manifest: { name: 'Logger', description: '', main: 'main.js', settings: [] },
          files: Object.keys(files).sort().map((path) => ({ path, size: files[path]!.length, folder: false })) };
        case 'scripts.read':
          if (files[params.path] === undefined) throw Object.assign(new Error(`there is no file ${params.path}`), { code: 'refused' });
          return { path: params.path, text: files[params.path], hash: hashOf(files[params.path]) };
        case 'scripts.write':
          if (params.baseHash !== undefined && params.baseHash !== hashOf(files[params.path]))
            throw Object.assign(new Error(`${params.path} changed since it was read: reload it, or overwrite it with what you have`), { code: 'changed' });
          files[params.path] = params.text;
          push('scripts.filesChanged', { id: 9, path: params.path, hash: hashOf(params.text) });
          return { ok: true, hash: hashOf(params.text) };
        case 'scripts.save': return { saved: true, commit: 'def' };
        case 'scripts.run': return { started: true, runId: 500, reason: null };
        case 'scripts.runs': return [];
        case 'scripts.proposals': return [];
        case 'scripts.codeChat': return { scriptId: 9, agent: 'claude', messages: [], turn: null };
        default: return null;
      }
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  return {
    api, files, calls, push,
    of: (method: string) => calls.filter((c) => c.method === method),
    /** Someone else writes a file: the Concierge's tool, or another window. */
    other(path: string, text: string | undefined) {
      if (text === undefined) delete files[path]; else files[path] = text;
      push('scripts.filesChanged', text === undefined ? { id: 9, path: null, hash: null } : { id: 9, path, hash: hashOf(text) });
    },
  };
}

let wrappers: VueWrapper[] = [];
beforeEach(() => { vi.useFakeTimers(); applyRemoteAccess('full'); scriptRequest.value = null; keepCodePane(false); });
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; document.body.innerHTML = ''; vi.useRealTimers(); });

const settle = async (ms = 0) => { await vi.advanceTimersByTimeAsync(ms); await flushPromises(); };
async function opened(f = fake()) {
  const w = mount(ScriptsView, { props: { api: f.api, teams }, attachTo: document.body });
  wrappers.push(w);
  await settle();
  await w.get('[data-test=script-logger]').trigger('click');
  await settle();
  return { w, f };
}
const editorText = (w: VueWrapper) => (w.get('[data-test=script-editor]').element as HTMLTextAreaElement).value;
const type = (w: VueWrapper, text: string) => w.get('[data-test=script-editor]').setValue(text);

describe('the editor and the others who write a script\'s files', () => {
  it('writes on what it last read, and on what its own last write gave', async () => {
    const { w, f } = await opened();
    await type(w, '// mine 1\n');
    await settle(600);
    await type(w, '// mine 2\n');
    await settle(600);
    expect(f.of('scripts.write').map((c) => c.params.baseHash)).toEqual(['h:// first\n', 'h:// mine 1\n']);
    expect(f.files['main.js']).toBe('// mine 2\n');
    // Its own writes are no one else's change: no question, and the file is not read again for them.
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    expect(f.of('scripts.read')).toHaveLength(1);
  });

  it('with nothing typed, a file changed by someone else is shown as it is now, quietly, and the next write is on it', async () => {
    const { w, f } = await opened();
    f.other('main.js', '// the Concierge wrote this\n');
    await settle(200);
    expect(editorText(w)).toBe('// the Concierge wrote this\n');
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    expect(w.find('[data-test=script-unsaved]').exists()).toBe(true);
    expect(f.of('scripts.write')).toHaveLength(0); // showing it writes nothing
    await type(w, '// and I went on\n');
    await settle(600);
    expect(f.of('scripts.write').at(-1)!.params.baseHash).toBe('h:// the Concierge wrote this\n');
    expect(f.files['main.js']).toBe('// and I went on\n');
  });

  it('with something typed, a file changed by someone else is a choice, and nothing is written until it is made', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', '// theirs\n');
    await settle(700);
    const ask = w.get('[data-test=script-conflict]');
    expect(ask.text()).toContain('main.js was changed outside this editor');
    expect(f.files['main.js']).toBe('// theirs\n');
    expect(editorText(w)).toBe('// mine\n');
    // More typing writes nothing; Save, Run and another file wait for the choice and say so.
    await type(w, '// mine, more\n');
    await settle(700);
    await w.get('[data-test=script-save]').trigger('click');
    await w.get('[data-test=script-run]').trigger('click');
    await w.get('[data-test="script-file-script.json"]').trigger('click');
    await settle();
    expect(f.files['main.js']).toBe('// theirs\n');
    expect(f.of('scripts.save')).toHaveLength(0);
    expect(f.of('scripts.run')).toHaveLength(0);
    expect(editorText(w)).toBe('// mine, more\n');
    expect(w.get('[data-test=scripts-error]').text()).toContain('choose Reload the file or Overwrite it first');
  });

  it('the code concierge takes no message while the choice is open, and says to choose first; after the choice it goes', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', '// theirs\n');
    await settle(700);
    expect(w.find('[data-test=script-conflict]').exists()).toBe(true);

    expect(w.get('[data-test=script-code-blocked]').text()).toBe('Choose Reload the file or Overwrite it first: main.js changed under what you typed.');
    await w.get('[data-test=script-code-text]').setValue('skip HEIC files');
    expect(w.get('[data-test=script-code-send]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await w.get('[data-test=script-code-text]').trigger('keydown', { key: 'Enter' });
    await settle();
    expect(f.of('scripts.codeSend')).toHaveLength(0);
    // Nothing started: the editor still takes typing, what was typed is there and the message is still in the box.
    expect(w.find('[data-test=script-code-working]').exists()).toBe(false);
    expect(editorText(w)).toBe('// mine\n');
    expect((w.get('[data-test=script-code-text]').element as HTMLTextAreaElement).value).toBe('skip HEIC files');

    await w.get('[data-test=script-conflict-overwrite]').trigger('click');
    await settle();
    expect(w.find('[data-test=script-code-blocked]').exists()).toBe(false);
    expect(w.get('[data-test=script-code-send]').attributes('disabled')).toBeUndefined();
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await settle();
    expect(f.of('scripts.codeSend').map((c) => c.params)).toEqual([{ id: 9, text: 'skip HEIC files', cli: 'claude', teamId: 'tm-3' }]);
    expect(f.files['main.js']).toBe('// mine\n');
  });

  it('a message whose write finds the file changed is not sent: the choice comes first', async () => {
    const { w, f } = await opened();
    f.files['main.js'] = '// theirs, unannounced\n';
    await type(w, '// mine\n');
    await w.get('[data-test=script-code-text]').setValue('skip HEIC files');
    await w.get('[data-test=script-code-composer]').trigger('submit');
    await settle();
    // The designer's write before the turn was refused as changed: no turn, the typing stays, the person chooses.
    expect(f.of('scripts.write')).toHaveLength(1);
    expect(f.of('scripts.codeSend')).toHaveLength(0);
    expect(w.find('[data-test=script-conflict]').exists()).toBe(true);
    expect(w.find('[data-test=script-code-working]').exists()).toBe(false);
    expect(w.find('[data-test=script-code-pending]').exists()).toBe(false);
    expect(w.get('[data-test=script-code-blocked]').text()).toContain('Choose Reload the file or Overwrite it first');
    expect(editorText(w)).toBe('// mine\n');
    expect(f.files['main.js']).toBe('// theirs, unannounced\n');
  });

  it('a write the core refuses because the file changed asks the same, when no event said so', async () => {
    const { w, f } = await opened();
    f.files['main.js'] = '// theirs, unannounced\n';
    await type(w, '// mine\n');
    await settle(600);
    expect(f.of('scripts.write')).toHaveLength(1);
    expect(w.find('[data-test=script-conflict]').exists()).toBe(true);
    expect(w.find('[data-test=scripts-error]').exists()).toBe(false);
    expect(f.files['main.js']).toBe('// theirs, unannounced\n');
  });

  it('Reload the file shows it as it is now and drops what was typed', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', '// theirs\n');
    await settle(700);
    await w.get('[data-test=script-conflict-reload]').trigger('click');
    await settle();
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    expect(editorText(w)).toBe('// theirs\n');
    expect(f.files['main.js']).toBe('// theirs\n');
    await type(w, '// on theirs\n');
    await settle(600);
    expect(f.of('scripts.write').at(-1)!.params).toEqual({ id: 9, path: 'main.js', text: '// on theirs\n', baseHash: 'h:// theirs\n' });
  });

  it('Overwrite it writes what the editor shows, without the check, and typing goes on from there', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', '// theirs\n');
    await settle(700);
    const before = f.of('scripts.write').length;
    await w.get('[data-test=script-conflict-overwrite]').trigger('click');
    await settle(200);
    expect(f.of('scripts.write').slice(before).map((c) => c.params)).toEqual([{ id: 9, path: 'main.js', text: '// mine\n' }]);
    expect(f.files['main.js']).toBe('// mine\n');
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    await type(w, '// mine 2\n');
    await settle(600);
    expect(f.of('scripts.write').at(-1)!.params.baseHash).toBe('h:// mine\n');
  });

  it('a file deleted under something typed is the same choice; Overwrite it puts it back', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', undefined);
    await settle(700);
    expect(w.get('[data-test=script-conflict]').text()).toContain('main.js was deleted outside this editor');
    await w.get('[data-test=script-conflict-overwrite]').trigger('click');
    await settle(200);
    expect(f.files['main.js']).toBe('// mine\n');
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    expect(w.find('[data-test="script-file-main.js"]').exists()).toBe(true);
  });

  it('a file deleted under an editor with nothing typed closes, and a file someone added shows in the list', async () => {
    const { w, f } = await opened();
    f.other('lib/new.js', 'export {};\n');
    await settle(200);
    expect(w.find('[data-test="script-file-lib/new.js"]').exists()).toBe(true);
    expect(editorText(w)).toBe('// first\n');
    f.other('main.js', undefined);
    await settle(200);
    expect(w.find('[data-test="script-file-main.js"]').exists()).toBe(false);
    expect(w.find('[data-test=script-conflict]').exists()).toBe(false);
    expect(editorText(w)).not.toBe('// first\n');
  });

  it('a change to another script, or to another file of this one, leaves the open file alone', async () => {
    const { w, f } = await opened();
    f.push('scripts.filesChanged', { id: 77, path: 'main.js', hash: 'h:other' });
    f.other('script.json', '{ "name": "Renamed" }');
    await settle(200);
    expect(f.of('scripts.read')).toHaveLength(1);
    expect(editorText(w)).toBe('// first\n');
  });

  it('a read-only viewer may reload, never overwrite', async () => {
    const { w, f } = await opened();
    await type(w, '// mine\n');
    f.other('main.js', '// theirs\n');
    await settle(700);
    applyRemoteAccess('read');
    await settle();
    expect((w.get('[data-test=script-conflict-overwrite]').element as HTMLButtonElement).disabled).toBe(true);
    expect((w.get('[data-test=script-conflict-reload]').element as HTMLButtonElement).disabled).toBe(false);
  });
});
