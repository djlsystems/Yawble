// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AgentModelPicker from '../../src/renderer/src/components/AgentModelPicker.vue';
import ManagedBy from '../../src/renderer/src/components/ManagedBy.vue';
import { useAgentModels } from '../../src/renderer/src/agentModels';
import { modelOptionText, modelOptions } from '../../src/renderer/src/modelOptions';
import { notAllowedText, usePolicy } from '../../src/renderer/src/policyView';
import type { ComputerPolicyDoc } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The organization's computer policy in the pickers: "Set by <Org>", agents and models it leaves out greyed with
// "Not allowed by <Org>" (the core words the model reason; policy.view says which agents are allowed), its default.

const doc = (over: Partial<ComputerPolicyDoc> = {}): ComputerPolicyDoc => ({
  managed: true, org: 'Acme', version: 3, restrictsAgents: true, allowed: { claude: ['*'], codex: ['gpt-5'] },
  default: { agent: 'codex', model: 'gpt-5' }, signingMode: null, requireLatest: null,
  compliance: { defaultAllowed: true, agentsLimited: true }, ...over,
});
const apiOf = (answer: unknown, fail = false) => ({
  call: async (m: string) => {
    if (m === 'policy.view') { if (fail) throw new Error('older core'); return answer; }
    if (m === 'agentProfiles.list') return [];
    return null;
  },
}) as unknown as YawbleApi;

describe('ManagedBy', () => {
  it('says "Set by <Org>", or "your organization" with no name, or another lead', () => {
    expect(mount(ManagedBy, { props: { org: 'Acme' } }).text()).toBe('Set by Acme');
    expect(mount(ManagedBy, { props: { org: null } }).text()).toBe('Set by your organization');
    expect(mount(ManagedBy, { props: { org: ' Acme ', prefix: 'Required, set by' } }).text()).toBe('Required, set by Acme');
  });
});

describe('model options under a policy', () => {
  it('keeps the core reason on a model and on every model of a disallowed agent; none when allowed', () => {
    const items = modelOptions({ models: ['a', 'b'], source: 'cli', items: [
      { model: 'a', from: 'cli', fromLabel: '', notAllowed: null }, { model: 'b', from: 'cli', fromLabel: '', notAllowed: 'Not allowed by Acme' }] });
    expect(items.map((o) => o.notAllowed)).toEqual([undefined, 'Not allowed by Acme']);
    expect(modelOptionText(items[1]!)).toBe('b · Not allowed by Acme');
    const whole = modelOptions({ models: ['x'], source: 'builtin', notAllowed: 'Not allowed by Acme' });
    expect(whole[0]!.notAllowed).toBe('Not allowed by Acme');
  });
  it('the picker greys a disallowed model: disabled, titled, with the reason in its text', async () => {
    const w = mount(AgentModelPicker, { props: { modelValue: '', models: modelOptions({ models: ['a', 'b'], source: 'cli',
      items: [{ model: 'a', from: 'cli', fromLabel: '' }, { model: 'b', from: 'cli', fromLabel: '', notAllowed: 'Not allowed by Acme' }] }) } });
    const opts = w.findAll('option');
    const b = opts.find((o) => o.attributes('value') === 'b')!;
    expect(b.attributes('disabled')).toBeDefined();
    expect(b.attributes('title')).toBe('Not allowed by Acme');
    expect(b.text()).toBe('b · Not allowed by Acme');
    expect(opts.find((o) => o.attributes('value') === 'a')!.attributes('disabled')).toBeUndefined();
  });
});

describe('usePolicy', () => {
  it('an agent not listed is not allowed while the policy limits agents; a listed one, any one when it does not limit, and an older core, are free', async () => {
    const p = usePolicy(apiOf(doc()));
    expect(p.agentReason('grok')).toBeNull(); // not read yet
    await p.load();
    expect(p.agentReason('grok')).toBe(notAllowedText('Acme'));
    expect(p.agentReason('claude')).toBeNull();
    expect(p.agentReason('constructor')).toBe('Not allowed by Acme');
    const open = usePolicy(apiOf(doc({ restrictsAgents: false, allowed: {} })));
    await open.load();
    expect(open.agentReason('grok')).toBeNull();
    const unmanaged = usePolicy(apiOf(doc({ managed: false })));
    await unmanaged.load();
    expect(unmanaged.agentReason('grok')).toBeNull();
    expect(unmanaged.defaultChoice.value).toBeNull();
    const older = usePolicy(apiOf(null, true));
    await older.load();
    expect(older.agentReason('grok')).toBeNull();
  });
  it('the default is offered only when the policy itself allows it', async () => {
    const p = usePolicy(apiOf(doc()));
    await p.load();
    expect(p.defaultChoice.value).toEqual({ agent: 'codex', model: 'gpt-5' });
    const bad = usePolicy(apiOf(doc({ compliance: { defaultAllowed: false, agentsLimited: true } })));
    await bad.load();
    expect(bad.defaultChoice.value).toBeNull();
  });
  it('useAgentModels: a custom agent follows its base CLI; the option text carries the reason', async () => {
    const m = useAgentModels({
      call: async (method: string) => method === 'policy.view' ? doc() : method === 'agentProfiles.list' ? [{ id: 1, name: 'mine', baseCli: 'grok', custom: true, defaultModel: '' }] : null,
    } as unknown as YawbleApi);
    await m.loadProfiles();
    await flushPromises();
    expect(m.agentReason('mine')).toBe('Not allowed by Acme');
    expect(m.agentText('mine', 'Mine')).toBe('Mine · Not allowed by Acme');
    expect(m.agentText('claude', 'Claude')).toBe('Claude');
  });
});
