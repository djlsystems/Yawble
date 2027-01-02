// @vitest-environment happy-dom
// A model picker on a screen left open: its list is asked for again once the answer is 5 minutes old, when the picker is
// focused or opened (and, in the script's Concierge, when another script is picked). The list on screen stays meanwhile
// and when the call fails, the picker is not rebuilt, and the chosen model stays. A scripted fake core only.
import { enableAutoUnmount, flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { reactive } from 'vue';
import { MODELS_FRESH_MS, useAgentModels } from '../../src/renderer/src/agentModels';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import HireListEditor from '../../src/renderer/src/components/HireListEditor.vue';
import RolesSection from '../../src/renderer/src/components/RolesSection.vue';
import ScriptCodePane from '../../src/renderer/src/scripts/ScriptCodePane.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { HireRow, RoleRow } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

type Answer = (params: any) => unknown;
/** A core whose agents.models answers `core.models` (a promise too), or fails while `core.fails`. */
function fakeCore(extra: Record<string, Answer> = {}) {
  const core = { models: ['old-1', 'old-2'] as string[] | Promise<string[]>, fails: false };
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, Answer> = {
    'agents.models': async () => {
      if (core.fails) throw new Error('offline');
      return { models: await core.models, source: 'builtin' };
    },
    ...extra,
  };
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, core, asked: () => calls.filter((c) => c.method === 'agents.models').length };
}

enableAutoUnmount(afterEach);
beforeEach(() => { applyRemoteAccess('full'); vi.useFakeTimers({ toFake: ['Date'] }); });
afterEach(() => { vi.useRealTimers(); document.body.innerHTML = ''; });
const later = (ms: number) => vi.setSystemTime(Date.now() + ms);
const at = (w: VueWrapper, t: string) => w.get(`[data-test="${t}"]`);
const listed = (w: VueWrapper, t: string) => at(w, t).findAll('option').map((o) => o.attributes('value')).filter((v) => v && !v.startsWith('__'));
const value = (w: VueWrapper, t: string) => (at(w, t).element as HTMLSelectElement).value;
/** happy-dom opens no list: the picker says it is open (or not) when asked. */
function setOpen(w: VueWrapper, t: string, open: boolean) {
  const el = at(w, t).element;
  Object.defineProperty(el, 'matches', { configurable: true, value: (sel: string) => (sel === ':open' ? open : Element.prototype.matches.call(el, sel)) });
}
/** The picker is opened while the core is asked, and the list comes while it is open: it waits for the next opening. */
async function heldWhileOpen(f: ReturnType<typeof fakeCore>, w: VueWrapper, picker: string, before: string[], chosen: string) {
  const el = at(w, picker).element;
  const html = () => at(w, picker).findAll('option').map((o) => o.html());
  let answer!: (models: string[]) => void;
  f.core.models = new Promise((r) => { answer = r; });
  f.core.fails = false;
  later(MODELS_FRESH_MS);
  await at(w, picker).trigger('mousedown');
  setOpen(w, picker, true);
  await flushPromises();
  const options = html();
  answer(['new-1', 'old-1', 'old-2']);
  await flushPromises();
  await at(w, picker).trigger('keydown', { key: 'ArrowUp' });
  await flushPromises();
  expect(html()).toEqual(options);
  expect([listed(w, picker), value(w, picker)]).toEqual([before, chosen]);
  // Escape: closed, and the focus never left. The next key finds it closed and brings the list before it opens.
  setOpen(w, picker, false);
  await at(w, picker).trigger('keydown', { key: 'ArrowDown', altKey: true });
  expect(listed(w, picker)).toEqual(['new-1', 'old-1', 'old-2']);
  expect(value(w, picker)).toBe('old-2');
  expect(at(w, picker).element).toBe(el);
}

describe('the model lists', () => {
  const names = (m: ReturnType<typeof useAgentModels>) => m.modelsOf('claude').map((o) => o.model);

  it('are asked for again after 5 minutes, not before', async () => {
    const f = fakeCore();
    const m = useAgentModels(f.api);
    await m.loadModels('claude');
    f.core.models = ['new-1'];
    later(MODELS_FRESH_MS - 1);
    await m.loadModels('claude');
    expect([f.asked(), names(m)]).toEqual([1, ['old-1', 'old-2']]);
    later(1);
    await m.loadModels('claude');
    expect([f.asked(), names(m)]).toEqual([2, ['new-1']]);
  });

  it('stay while the core is asked, and two loads at once ask once', async () => {
    const f = fakeCore();
    const m = useAgentModels(f.api);
    await Promise.all([m.loadModels('claude'), m.loadModels('claude')]);
    expect(f.asked()).toBe(1);
    later(MODELS_FRESH_MS);
    let answer!: (models: string[]) => void;
    f.core.models = new Promise((r) => { answer = r; });
    const both = [m.loadModels('claude'), m.loadModels('claude')];
    await flushPromises();
    expect([f.asked(), names(m)]).toEqual([2, ['old-1', 'old-2']]);
    answer(['new-1']);
    await Promise.all(both);
    expect([f.asked(), names(m)]).toEqual([2, ['new-1']]);
  });

  it('stay when the call fails, and the next load asks again', async () => {
    const f = fakeCore();
    const m = useAgentModels(f.api);
    await m.loadModels('claude');
    later(MODELS_FRESH_MS);
    f.core.fails = true;
    await m.loadModels('claude');
    expect([f.asked(), names(m)]).toEqual([2, ['old-1', 'old-2']]);
    f.core.fails = false;
    f.core.models = ['new-1'];
    await m.loadModels('claude');
    expect([f.asked(), names(m)]).toEqual([3, ['new-1']]);
  });
});

describe('Settings > Teams', () => {
  const ROLES: RoleRow[] = [{ name: 'Developer', job: 'Writes the code.', agent: 'claude', model: 'old-2' }];
  const agents = [{ id: 'claude', label: 'Claude Code' }];

  async function role(fails = false) {
    const f = fakeCore();
    f.core.fails = fails;
    const w = mount(RolesSection, { props: { api: f.api, roles: ROLES, agents, models: useAgentModels(f.api) }, attachTo: document.body });
    await at(w, 'role-edit-Developer').trigger('click');
    await flushPromises();
    return { f, w };
  }

  it.each(['focus', 'mousedown', 'keydown'])('the role\'s model picker asks again on %s; the same picker shows the new list and the chosen model', async (event) => {
    const { f, w } = await role();
    const before = at(w, 'role-model').element;
    f.core.models = ['new-1', 'new-2', 'old-2'];
    await at(w, 'role-model').trigger(event);
    await flushPromises();
    expect(f.asked()).toBe(1);
    later(MODELS_FRESH_MS);
    await at(w, 'role-model').trigger(event);
    await flushPromises();
    expect(f.asked()).toBe(2);
    expect(listed(w, 'role-model')).toEqual(['new-1', 'new-2', 'old-2']);
    expect(value(w, 'role-model')).toBe('old-2');
    expect(at(w, 'role-model').element).toBe(before); // not rebuilt: it keeps the focus and stays open
  });

  it('a list that comes while the role\'s picker is open waits for the next opening', async () => {
    const { f, w } = await role();
    await heldWhileOpen(f, w, 'role-model', ['old-1', 'old-2'], 'old-2');
  });

  it('so does the first list, when the call before it failed: until then the name is a custom one', async () => {
    const { f, w } = await role(true);
    await heldWhileOpen(f, w, 'role-model', [], '__custom__');
    expect(w.find('[data-test="role-model-text"]').exists()).toBe(false);
  });

  it.each([[true, 'hire-model'], [false, 'hire-model-0']])('so do a newer and a first list in the hire list\'s picker (in a dialog: %s)', async (dialogs, picker) => {
    for (const first of [false, true]) {
      const f = fakeCore();
      f.core.fails = first;
      const rows = reactive<HireRow[]>([{ role: 'Developer', agent: 'claude', model: 'old-2' }]);
      const w = mount(HireListEditor, { props: { api: f.api, rows, roles: ROLES, agents, models: useAgentModels(f.api), testId: 'hire', dialogs }, attachTo: document.body });
      await flushPromises();
      if (dialogs) await at(w, 'hire-edit-0').trigger('click');
      await flushPromises();
      await heldWhileOpen(f, w, picker, first ? [] : ['old-1', 'old-2'], first ? '__custom__' : 'old-2');
      expect(rows[0]!.model).toBe('old-2');
    }
  });

  it('a chosen model the new list does not name, and a custom name, stay', async () => {
    const { f, w } = await role();
    f.core.models = ['new-1'];
    later(MODELS_FRESH_MS);
    await at(w, 'role-model').trigger('focus');
    await flushPromises();
    expect((at(w, 'role-model-text').element as HTMLInputElement).value).toBe('old-2');
    await at(w, 'role-model-text').setValue('my-own');
    f.core.models = ['new-1', 'new-2'];
    later(MODELS_FRESH_MS);
    await at(w, 'role-model').trigger('focus');
    await flushPromises();
    expect(listed(w, 'role-model')).toEqual(['new-1', 'new-2']);
    expect((at(w, 'role-model-text').element as HTMLInputElement).value).toBe('my-own');
  });

  it('Custom… with no name typed yet stays picked', async () => {
    const { f, w } = await role();
    await at(w, 'role-model').setValue('');
    await at(w, 'role-model').setValue('__custom__');
    f.core.models = ['new-1'];
    later(MODELS_FRESH_MS);
    await at(w, 'role-model').trigger('focus');
    await flushPromises();
    expect(listed(w, 'role-model')).toEqual(['new-1']);
    expect(value(w, 'role-model')).toBe('__custom__');
  });

  it.each([[true, 'hire-model'], [false, 'hire-model-0']])('the hire list\'s model picker (in a dialog: %s) asks again when focused, and the row keeps its model', async (dialogs, picker) => {
    const f = fakeCore();
    const rows = reactive<HireRow[]>([{ role: 'Developer', agent: 'claude', model: 'old-2' }]);
    const w = mount(HireListEditor, { props: { api: f.api, rows, roles: ROLES, agents, models: useAgentModels(f.api), testId: 'hire', dialogs }, attachTo: document.body });
    await flushPromises();
    if (dialogs) await at(w, 'hire-edit-0').trigger('click');
    const before = at(w, picker).element;
    f.core.models = ['new-1', 'new-2', 'old-2'];
    later(MODELS_FRESH_MS);
    await at(w, picker).trigger('focus');
    await flushPromises();
    expect(f.asked()).toBe(2);
    expect(listed(w, picker)).toEqual(['new-1', 'new-2', 'old-2']);
    expect(value(w, picker)).toBe('old-2');
    expect(at(w, picker).element).toBe(before);
    expect(rows).toEqual([{ role: 'Developer', agent: 'claude', model: 'old-2' }]);
    expect(w.emitted('changed')).toBeUndefined();
  });
});

describe('Settings > Agents: the Terminal / Test model', () => {
  it('asks again when its picker is focused, and the picked model stays', async () => {
    const f = fakeCore({
      'agents.detect': () => [{ cliId: 'yawble-agent', found: true, launcherPath: '/a', executablePath: '/a', version: '1.0.0', installKind: 'other', readOnlyFolders: [], configFolders: [], problems: [], installHelp: '' }],
      'agentProfiles.list': () => [{ id: 0, name: 'yawble-agent', baseCli: 'yawble-agent', custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] }],
      'agents.versionStatus': () => null, 'agents.commandLine': () => ({}), 'credentials.status': () => ({}), 'agents.testSessions': () => [],
    });
    const w = mount(AgentsDialog, { props: { api: f.api, inline: true }, global: { stubs: { TerminalScreen: true, TerminalApp: true, TerminalView: true } } });
    await flushPromises();
    const picker = 'session-model-yawble-agent';
    await at(w, picker).setValue('old-2');
    await at(w, picker).trigger('focus');
    await flushPromises();
    expect(f.asked()).toBe(1);
    f.core.models = ['new-1', 'old-2'];
    later(MODELS_FRESH_MS);
    await at(w, picker).trigger('focus');
    await flushPromises();
    expect(f.asked()).toBe(2);
    expect(listed(w, picker)).toEqual(['new-1', 'old-2']);
    expect(value(w, picker)).toBe('old-2');
  });
});

describe('the script\'s Concierge', () => {
  async function pane() {
    const f = fakeCore({
      'agentProfiles.list': () => [],
      'scripts.codeChat': (p) => ({ scriptId: p.id, agent: 'claude', model: 'old-2', messages: [], turn: null }),
    });
    const w = mount(ScriptCodePane, { props: { api: f.api, script: { id: 9, name: 'Logger' }, agents: [{ id: 'claude', label: 'Claude Code', ready: true }], agentsLoaded: true }, attachTo: document.body });
    await flushPromises();
    expect(f.asked()).toBe(1);
    f.core.models = ['new-1'];
    return { f, w };
  }

  it.each(['focus', 'mousedown', 'keydown'])('asks again when its model picker gets %s; the chosen model stays though the new list does not name it', async (event) => {
    const { f, w } = await pane();
    await at(w, 'script-code-model').trigger(event);
    await flushPromises();
    expect(f.asked()).toBe(1);
    later(MODELS_FRESH_MS);
    await at(w, 'script-code-model').trigger(event);
    await flushPromises();
    expect(f.asked()).toBe(2);
    expect(listed(w, 'script-code-model')).toEqual(['old-2', 'new-1']);
    expect(value(w, 'script-code-model')).toBe('old-2');
  });

  it('a list that comes while its model picker is open waits for the next opening', async () => {
    const { f, w } = await pane();
    await heldWhileOpen(f, w, 'script-code-model', ['old-1', 'old-2'], 'old-2');
  });

  it('asks again when another script is picked, also one with the same agent', async () => {
    const { f, w } = await pane();
    later(MODELS_FRESH_MS);
    await w.setProps({ script: { id: 10, name: 'Other' } });
    await flushPromises();
    expect(f.asked()).toBe(2);
    expect(listed(w, 'script-code-model')).toEqual(['old-2', 'new-1']);
  });
});
