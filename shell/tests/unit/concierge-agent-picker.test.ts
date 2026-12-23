// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import ConciergeAgentPicker from '../../src/renderer/src/components/ConciergeAgentPicker.vue';
import { conciergeDefaults } from '../../src/renderer/src/conciergeDefault';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(initial = { defaultAgent: 'claude', savedAgent: 'claude', savedModel: 'opus' as string | null, effectiveAgent: 'claude', effectiveModel: 'opus', fallbackReason: null as string | null }) {
  const calls: { method: string; params: any }[] = [];
  let defaults = initial;
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('not used'); }, getAvailableBackends: async () => [], onEvent: () => () => {}, openTerminal: async () => {}, pickFolder: async () => null,
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      if (method === 'concierge.defaults') return defaults as any;
      if (method === 'agentProfiles.list') return [{ name: 'claude', baseCli: 'claude', defaultModel: 'sonnet' }] as any;
      if (method === 'agents.models') return { models: params!.cli === 'grok' ? ['grok-fast'] : ['opus'] } as any;
      if (method === 'concierge.setDefaults') {
        defaults = { ...defaults, defaultAgent: params!.defaultAgent as string, savedAgent: params!.defaultAgent as string, savedModel: params!.model as string | null, effectiveAgent: params!.defaultAgent as string, effectiveModel: (params!.model as string | null) || 'Default' };
        return defaults as any;
      }
      throw new Error(`unexpected ${method}`);
    },
  };
  return { api, calls };
}

describe('ConciergeAgentPicker', () => {
  beforeEach(() => { conciergeDefaults.value = null; });

  it('shows the effective selection and saves an agent change with a reset model', async () => {
    const core = fakeApi();
    const w = mount(ConciergeAgentPicker, { props: { api: core.api, agents: [{ id: 'claude', label: 'Claude', ready: true }, { id: 'grok', label: 'Grok', ready: true }] } });
    await flushPromises();
    expect(w.get('[data-test=concierge-agent-picker]').text()).toBe('Claude · opus');
    await w.get('[data-test=concierge-agent-picker]').trigger('click');
    await flushPromises();
    await w.get('[data-test=concierge-agent]').setValue('grok');
    await flushPromises();
    expect((w.get('[data-test=concierge-model]').element as HTMLSelectElement).value).toBe('');
    await w.get('form').trigger('submit');
    await flushPromises();
    expect(core.calls.find((c) => c.method === 'concierge.setDefaults')!.params).toEqual({ defaultAgent: 'grok', model: null });
    expect(w.find('[role=dialog]').exists()).toBe(false);
  });

  it('keeps the unavailable saved choice visible with its fallback reason', async () => {
    const fallback = { defaultAgent: 'codex', savedAgent: 'codex', savedModel: 'old', effectiveAgent: 'claude', effectiveModel: 'opus', fallbackReason: 'Codex is not installed' };
    const unavailable = fakeApi(fallback);
    const w = mount(ConciergeAgentPicker, { props: { api: unavailable.api, agents: [{ id: 'claude', label: 'Claude', ready: true }] } });
    await flushPromises();
    expect(w.get('[data-test=concierge-fallback]').text()).toContain('Codex is not installed');
    await w.get('[data-test=concierge-agent-picker]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=concierge-saved-selection]').text()).toContain('Saved: Codex (OpenAI) · old');
  });

  it('shows the same disabled eligibility reason as the member picker and offers eligible custom agents', async () => {
    const core = fakeApi();
    core.api.call = async (method: string, params?: Record<string, unknown>) => {
      if (method === 'agentProfiles.list') return [
        { name: 'claude', baseCli: 'claude', custom: false, defaultModel: 'sonnet' },
        { name: 'Writer', baseCli: 'claude', custom: true, defaultModel: 'sonnet' },
      ] as any;
      return (fakeApi().api.call as any)(method, params);
    };
    const w = mount(ConciergeAgentPicker, { props: { api: core.api, agents: [
      { id: 'claude', label: 'Claude', ready: true },
      { id: 'grok', label: 'Grok', ready: false, unavailableReason: 'Not signed in' },
    ] } });
    await flushPromises();
    await w.get('[data-test=concierge-agent-picker]').trigger('click');
    await flushPromises();
    const options = [...(w.get('[data-test=concierge-agent]').element as HTMLSelectElement).options];
    expect(options.find((o) => o.value === 'grok')!.text).toContain('Not signed in');
    expect(options.find((o) => o.value === 'grok')!.disabled).toBe(true);
    expect(options.find((o) => o.value === 'Writer')!.text).toContain('my agent');
  });

  it('keeps the dialog open and reports a rejected save after a close request during the pending call', async () => {
    const core = fakeApi();
    let rejectSave!: (reason: Error) => void;
    core.api.call = async (method: string, params?: Record<string, unknown>) => {
      if (method === 'concierge.setDefaults') return await new Promise((_, reject) => { rejectSave = reject; });
      if (method === 'concierge.defaults') return { defaultAgent: 'claude', savedAgent: 'claude', savedModel: null, effectiveAgent: 'claude', effectiveModel: 'sonnet', fallbackReason: null } as any;
      if (method === 'agentProfiles.list') return [{ name: 'claude', baseCli: 'claude', custom: false, defaultModel: 'sonnet' }] as any;
      if (method === 'agents.models') return { models: ['sonnet'] } as any;
      throw new Error(`unexpected ${method} ${String(params)}`);
    };
    const w = mount(ConciergeAgentPicker, { props: { api: core.api, agents: [{ id: 'claude', label: 'Claude', ready: true }] } });
    await flushPromises();
    await w.get('[data-test=concierge-agent-picker]').trigger('click');
    await flushPromises();
    await w.get('form').trigger('submit');
    await w.get('[data-test=modal-close]').trigger('click');
    rejectSave(new Error('Save was rejected'));
    await flushPromises();
    expect(w.find('[role=dialog]').exists()).toBe(true);
    expect(w.get('[data-test=concierge-agent-error]').text()).toContain('Save was rejected');
  });
});
