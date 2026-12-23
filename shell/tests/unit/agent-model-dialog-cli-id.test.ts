// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import AgentModelDialog from '../../src/renderer/src/components/AgentModelDialog.vue';
import type { AgentModelList } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Agents > a built-in's default model: the dialog asks agents.models for the agent's baseCli, which the core
// sends as the CLI's id ('yawble-agent', 'grok-unified'). A fake core that, like the real one, answers only those ids and
// refuses the enum-name form ('yawbleagent'). No agent, no CLI, no network.
const ids = ['claude', 'grok', 'grok-unified', 'codex', 'copilot', 'antigravity', 'yawble-agent'];
const lists: Record<string, AgentModelList> = {
  'yawble-agent': { models: ['ya-large', 'ya-small'], source: 'builtin' },
  'grok-unified': { models: ['grok-4.7', 'grok-4.6'], source: 'builtin' },
};

function fakeApi() {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method === 'agents.models') {
        const cli = String(params?.cli ?? '');
        if (!ids.includes(cli)) throw new Error(`'${cli}' is not an agent`);
        return (lists[cli] ?? { models: [], source: 'builtin' }) as any;
      }
      if (method === 'agentProfiles.setDefaultModel') return {} as any;
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, of: (m: string) => calls.filter((c) => c.method === m) };
}

const builtin = (id: string) => ({ id: 0, name: id, baseCli: id, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });

const wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers.splice(0)) w.unmount(); document.body.innerHTML = ''; });
const q = <T extends Element = HTMLSelectElement>(t: string) => document.querySelector(`[data-test="${t}"]`) as T | null;
const texts = (t: string) => Array.from(q(t)!.options).map((o) => o.text);

describe('the default-model dialog of an agent whose id has a hyphen', () => {
  for (const [id, title] of [['yawble-agent', 'Yawble Agent'], ['grok-unified', 'Grok (unified)']] as const) {
    it(`${title}: lists its models with no error and saves under its id`, async () => {
      const { api, of } = fakeApi();
      wrappers.push(mount(AgentModelDialog, { props: { api, agent: builtin(id), title }, attachTo: document.body }));
      await flushPromises();
      expect(of('agents.models')[0].params).toEqual({ cli: id });
      expect(q('model-dialog-error')).toBeNull();
      expect(texts('model-dialog-pick')).toEqual(["The CLI's default", ...lists[id].models, 'Custom…']);

      const el = q('model-dialog-pick')!; el.value = lists[id].models[0]; el.dispatchEvent(new Event('change'));
      await flushPromises();
      q<HTMLButtonElement>('model-dialog-save')!.click();
      await flushPromises();
      expect(of('agentProfiles.setDefaultModel')[0].params).toEqual({ baseCli: id, model: lists[id].models[0] });
      expect(q('model-dialog-error')).toBeNull();
    });
  }

  it('the old enum-name form is what showed the error', async () => {
    const { api } = fakeApi();
    wrappers.push(mount(AgentModelDialog, { props: { api, agent: builtin('yawbleagent'), title: 'Yawble Agent' }, attachTo: document.body }));
    await flushPromises();
    expect(q('model-dialog-error')?.textContent).toContain("'yawbleagent' is not an agent");
  });
});
