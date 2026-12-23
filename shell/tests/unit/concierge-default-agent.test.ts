// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import { savedConciergeAgent } from '../../src/renderer/src/conciergeDefault';
import type { Conversation } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A new Concierge chat in the window should start on the saved default agent
// (Settings > Concierge, concierge.defaults). The core applies the saved default only when concierge.send has no cli;
// the window always sends one, so the window reads the saved default itself. A scripted fake
// core: no agent runs. `ready`: the agents signed in; `noDefaults`: an older core without concierge.defaults.
function fakeCore(defaultAgent: string | null, ready: string[] = ['claude', 'grok'], noDefaults = false) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      switch (method) {
        case 'app.overview': return { slots: { running: 0, limit: 4, queued: 0 }, teams: [] } as any;
        case 'link.status': return { state: 'off', viewers: [] } as any;
        case 'agents.detect': return ['claude', 'grok'].map((id) => (
          { cliId: id, found: true, signIn: { status: ready.includes(id) ? 'signed-in' : 'signed-out', detail: null } }
        )) as any;
        case 'concierge.defaults':
          if (noDefaults) throw new Error('unknown method concierge.defaults');
          return { defaultAgent } as any;
        case 'concierge.list': return [] as any;
        case 'concierge.get': {
          const c: Conversation = {
            id: 'c1', title: 'x', cli: 'grok', teamId: null, team: null, createdAt: '', updatedAt: '', running: false, unread: 0, watching: 0, watches: [],
            messages: [], turn: null,
          } as any;
          return c as any;
        }
        case 'concierge.send': return { id: 'c1' } as any;
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

/** Mounts the window and sends "hello" from a new chat. The core chooses its saved global selection. */
async function sentCli(core: ReturnType<typeof fakeCore>) {
  const w = mount(App, { props: { api: core.api, pollMs: 60_000 } });
  await flushPromises();
  await flushPromises();
  await w.get('[data-test=composer-text]').setValue('hello');
  await w.get('[data-test=composer-text]').trigger('keydown', { key: 'Enter' });
  await flushPromises();
  const send = core.calls.find((c) => c.method === 'concierge.send');
  w.unmount();
  expect(send).toBeTruthy();
  return send!.params;
}

describe('a new chat and the saved Concierge default agent', () => {
  beforeEach(() => {
    try { localStorage.clear(); } catch { /* none */ }
    savedConciergeAgent.value = null;
  });

  it('leaves agent selection to the persisted core default', async () => {
    const core = fakeCore('grok');
    expect(await sentCli(core)).not.toHaveProperty('cli');
    expect(core.calls.some((c) => c.method === 'concierge.defaults')).toBe(true);
  });

  it('does not resend a stale conversation agent when none is saved', async () => {
    expect(await sentCli(fakeCore(null))).not.toHaveProperty('cli');
  });

  it('does not resend a signed-out or unavailable saved selection', async () => {
    expect(await sentCli(fakeCore('grok', ['claude']))).not.toHaveProperty('cli');
    savedConciergeAgent.value = null;
    expect(await sentCli(fakeCore('claude', ['grok']))).not.toHaveProperty('cli');
  });

  it('does not override an unavailable saved agent', async () => {
    expect(await sentCli(fakeCore('codex'))).not.toHaveProperty('cli');
  });

  it('with an older core that still lists Grok (unified), the picker says why it cannot run, in the same words on Windows, and so for an agent based on it', async () => {
    const wrongAgent = 'Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.';
    const unified = { cliId: 'grok-unified', signIn: { status: 'signed-in', detail: null }, problems: [], installHelp: wrongAgent };
    for (const [detected, reason] of [
      [{ ...unified, found: true, wrongAgent, notOnThisSystem: true }, 'Wrong CLI version'],
      [{ ...unified, found: false, wrongAgent: null, notOnThisSystem: true }, 'Not installed'],
      [{ ...unified, found: true, wrongAgent }, 'Wrong CLI version'], // a core without the field
      [{ ...unified, found: false, wrongAgent: null }, 'Not installed'],
    ] as const) {
      const core = fakeCore('claude');
      const answer = core.api.call;
      core.api.call = (async (method: string, params?: Record<string, unknown>) => {
        if (method === 'agents.detect') return [{ cliId: 'claude', found: true, signIn: { status: 'signed-in', detail: null } }, detected];
        if (method === 'agentProfiles.list') return [{ id: 5, name: 'My Grok', baseCli: 'grok-unified', custom: true, defaultModel: '' }];
        if (method === 'agents.models') return { models: [], source: 'builtin' };
        return (answer as (m: string, p?: Record<string, unknown>) => Promise<unknown>)(method, params);
      }) as YawbleApi['call'];
      const w = mount(App, { props: { api: core.api, pollMs: 60_000 }, attachTo: document.body });
      await flushPromises();
      await w.get('[data-test=concierge-agent-picker]').trigger('click');
      await flushPromises();
      const options = [...document.querySelectorAll<HTMLOptionElement>('[data-test=concierge-agent] option')].map((o) => [o.text.trim(), o.disabled]);
      expect(options).toEqual([['Claude Code', false], [`Grok (unified) (${reason})`, true], [`My Grok (my agent) (${reason})`, true]]);
      w.unmount();
      document.body.innerHTML = '';
    }
  });

  it('does not send cli to an older defaults endpoint either', async () => {
    expect(await sentCli(fakeCore(null, ['claude', 'grok'], true))).not.toHaveProperty('cli');
  });
});
