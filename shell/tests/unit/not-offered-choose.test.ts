// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import NotOfferedNotice from '../../src/renderer/src/components/NotOfferedNotice.vue';
import { signInModeLabel } from '../../src/renderer/src/agentClis';
import { agentChoicesOf } from '../../src/renderer/src/agentOptions';
import { notOfferedItem } from '../../src/renderer/src/readiness';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { AgentProfileRow, NotOfferedAgent } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// An agent that has the person choose (chooseAgent): the sentence, the offered agents with none chosen, and a Switch
// button that waits for a choice. A row without chooseAgent keeps its one button. A scripted fake core only.
const NOTICE = 'Yawble does not support Antigravity.';
const ANTI: NotOfferedAgent = { cli: 'antigravity', name: 'Antigravity', notice: NOTICE, switchTo: { cli: 'grok', name: 'Grok Build (xAI)' }, chooseAgent: true };
const GROK: NotOfferedAgent = { cli: 'grok-unified', name: 'Grok (unified)', notice: 'Yawble does not offer Grok 2.x yet.', switchTo: { cli: 'grok', name: 'Grok Build (xAI)' }, chooseAgent: false };

const row = (name: string, over: Partial<AgentProfileRow> = {}): AgentProfileRow =>
  ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [], ...over });
const PROFILES = [row('claude'), row('grok'), row('codex'), row('copilot'), row('yawble-agent'),
  row('Reviewer', { id: 7, baseCli: 'claude', custom: true }), row('My Agy', { id: 8, baseCli: 'antigravity', custom: true })];

function fake(rows: NotOfferedAgent[], models: string[] = ['sonnet', 'haiku']) {
  const calls: { method: string; params: unknown }[] = [];
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      if (method === 'agents.notOffered') return rows;
      if (method === 'agents.models') return { models, source: 'builtin' };
      throw new Error(`unknown method ${method}`);
    },
  } as unknown as YawbleApi;
  return { api, calls };
}

let wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers) w.unmount(); wrappers = []; applyRemoteAccess('full'); });
async function show(rows: NotOfferedAgent[], props: Record<string, unknown>, models?: string[]) {
  const f = fake(rows, models);
  const w = mount(NotOfferedNotice, { props: { api: f.api, profiles: PROFILES, ...props } as never }) as VueWrapper;
  wrappers.push(w);
  await flushPromises();
  return { w, ...f };
}
const labels = (w: VueWrapper) => w.findAll('[data-test=not-offered-choose] option').map((o) => o.text().trim());
const switchButton = (w: VueWrapper) => w.get('[data-test=not-offered-switch]');

describe('NotOfferedNotice with chooseAgent', () => {
  it('shows the name\'s sentence and the offered agents with nothing chosen; Switch waits for a choice', async () => {
    const { w } = await show([ANTI], { agent: 'antigravity' });
    expect(w.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    const select = w.get('[data-test=not-offered-choose]').element as HTMLSelectElement;
    expect(select.value).toBe('');
    expect(labels(w)).toEqual(['Choose an agent', 'Claude Code', 'Grok Build (xAI)', 'Codex (OpenAI)', 'GitHub Copilot', 'Yawble Agent', 'Reviewer (my agent)']);
    expect(switchButton(w).text()).toBe('Switch');
    expect(switchButton(w).attributes('disabled')).toBeDefined();
    expect(w.emitted('switch')).toBeUndefined();
  });

  it('a click after a choice emits the agent and the model it keeps', async () => {
    const { w, calls } = await show([ANTI], { agent: 'antigravity', model: 'haiku' });
    await w.get('[data-test=not-offered-choose]').setValue('claude');
    expect(switchButton(w).attributes('disabled')).toBeUndefined();
    await switchButton(w).trigger('click');
    await flushPromises();
    expect(w.emitted('switch')).toEqual([[{ cli: 'claude', model: 'haiku' }]]);
    expect(calls.filter((c) => c.method === 'agents.models')).toEqual([{ method: 'agents.models', params: { cli: 'claude' } }]);
  });

  it('the model becomes the default when the chosen agent does not list it', async () => {
    const { w } = await show([ANTI], { agent: 'antigravity', model: 'gemini-x' });
    await w.get('[data-test=not-offered-choose]').setValue('codex');
    await switchButton(w).trigger('click');
    await flushPromises();
    expect(w.emitted('switch')).toEqual([[{ cli: 'codex', model: '' }]]);
  });

  it('a custom agent based on it lists built-in agents only', async () => {
    const { w } = await show([ANTI], { agent: 'My Agy' });
    expect(w.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(labels(w)).toEqual(['Choose an agent', 'Claude Code', 'Grok Build (xAI)', 'Codex (OpenAI)', 'GitHub Copilot', 'Yawble Agent']);
  });

  it('the choice is cleared when another agent is set, and an offered agent has no notice', async () => {
    const { w } = await show([ANTI], { agent: 'antigravity' });
    await w.get('[data-test=not-offered-choose]').setValue('claude');
    await w.setProps({ agent: 'My Agy' });
    expect((w.get('[data-test=not-offered-choose]').element as HTMLSelectElement).value).toBe('');
    expect(switchButton(w).attributes('disabled')).toBeDefined();
    await w.setProps({ agent: 'claude' });
    expect(w.find('[data-test=not-offered]').exists()).toBe(false);
  });

  it('a read-only viewer sees the sentence only', async () => {
    applyRemoteAccess('read');
    const { w } = await show([ANTI], { agent: 'antigravity' });
    expect(w.get('[data-test=not-offered-notice]').text()).toBe(NOTICE);
    expect(w.find('[data-test=not-offered-choose]').exists()).toBe(false);
    expect(w.find('[data-test=not-offered-switch]').exists()).toBe(false);
  });

  it('a row without chooseAgent, or with it false, keeps its one button to the agent it names', async () => {
    for (const grok of [GROK, { ...GROK, chooseAgent: undefined }]) {
      const { w } = await show([grok], { agent: 'grok-unified', model: '' });
      expect(w.find('[data-test=not-offered-choose]').exists()).toBe(false);
      expect(switchButton(w).text()).toBe('Switch to Grok Build (xAI)');
      expect(switchButton(w).attributes('disabled')).toBeUndefined();
      await switchButton(w).trigger('click');
      await flushPromises();
      expect(w.emitted('switch')).toEqual([[{ cli: 'grok', model: '' }]]);
    }
  });

});

describe('the lists and words around it', () => {
  it('Antigravity is in no pick and not in the fallback; a custom agent based on it is not either', () => {
    const fallback = agentChoicesOf(null).map((c) => c.id);
    expect(fallback).not.toContain('antigravity');
    expect(fallback).not.toContain('grok-unified');
    const listed = agentChoicesOf([...PROFILES, row('antigravity')], [ANTI]).map((c) => c.id);
    expect(listed).toEqual(['claude', 'grok', 'codex', 'copilot', 'yawble-agent', 'Reviewer']);
  });

  it('an older core that lists Antigravity and says nothing about it keeps it, by its name', () => {
    expect(agentChoicesOf([...PROFILES, row('antigravity')], []).map((c) => c.label)).toContain('Antigravity (Google)');
  });

  it('an item that names it is "not offered", and says whether the person chooses', () => {
    expect(notOfferedItem({ kind: 'cliMissing', name: 'antigravity', fix: 'x' }, [ANTI])).toEqual({ name: 'Antigravity', notice: NOTICE, custom: false, chooseAgent: true });
    expect(notOfferedItem({ kind: 'cli', name: 'My Agy', fix: 'x', fails: `Used by Ada. ${NOTICE}` }, [ANTI])).toEqual({ name: 'My Agy', notice: NOTICE, custom: true, chooseAgent: true });
    expect(notOfferedItem({ kind: 'cliMissing', name: 'grok-unified', fix: 'x' }, [GROK])?.chooseAgent).toBe(false);
    expect(notOfferedItem({ kind: 'cliMissing', name: 'claude', fix: 'x' }, [ANTI])).toBeNull();
  });

  it('the sign-in line says held, or a copied sign-in from an older core, and nothing else', () => {
    expect(signInModeLabel('held')).toBe('sign-in held by Yawble');
    expect(signInModeLabel('copied')).toBe('sign-in copied into the run');
    expect(signInModeLabel(undefined)).toBeNull();
    expect(signInModeLabel('other')).toBeNull();
  });
});
