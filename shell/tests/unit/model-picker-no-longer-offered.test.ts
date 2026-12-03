// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import AgentModelDialog from '../../src/renderer/src/components/AgentModelDialog.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import { isOffered, notOfferedText } from '../../src/renderer/src/modelOptions';
import type { AgentModelList } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A stored model the agent no longer offers (agents.models: a retired name, or one outside the CLI's own listing) is
// shown as "<name> (no longer offered)" in the team and member pickers; any choice replaces it, and the default is
// saved as "". A name with no listing to judge it by (Custom… text) stays as typed. A scripted fake core: no CLI.
type Answer = (params: any) => unknown;
function fakeApi(answers: Record<string, Answer>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, of: (m: string) => calls.filter((c) => c.method === m) };
}

const listed: AgentModelList = {
  models: ['grok-4.7', 'grok-4.6'], source: 'cli', listed: true, retired: ['grok-4-fast'],
  items: [{ model: 'grok-4.7', from: 'cli', fromLabel: 'the CLI' }, { model: 'grok-4.6', from: 'cli', fromLabel: 'the CLI' }],
};
const unlisted: AgentModelList = { ...listed, source: 'builtin', listed: false, items: undefined };

const grok = (defaultModel: string) => ({ id: 0, name: 'grok', baseCli: 'grok', custom: false, defaultModel, argsBefore: [], argsAfter: [], removedArgs: [] });
const lines = { cli: 'grok', agent: 'grok', model: { model: '', source: 'cli', label: "The CLI's default" }, headless: { argv: ['grok'], env: [] }, interactive: { argv: ['grok'], env: [] } };

const wrappers: VueWrapper[] = [];
afterEach(() => { for (const w of wrappers.splice(0)) w.unmount(); document.body.innerHTML = ''; });
async function mounted(c: any, props: Record<string, unknown>) {
  const w = mount(c, { props, attachTo: document.body });
  wrappers.push(w);
  await flushPromises();
  return w;
}
const q = <T extends Element = HTMLSelectElement>(t: string) => document.querySelector(`[data-test="${t}"]`) as T | null;
const texts = (t: string) => Array.from(q(t)!.options).map((o) => o.text);
// The selected option's value (happy-dom's select.value is "" when the selected option is disabled).
const picked = (t: string) => q(t)!.options[q(t)!.selectedIndex]?.value;
async function choose(t: string, value: string) {
  const el = q(t)!; el.value = value; el.dispatchEvent(new Event('change')); await flushPromises();
}

describe('isOffered', () => {
  it('a retired name never; with the CLI\'s listing only its models; without one any name; "" always', () => {
    expect(isOffered(listed, 'grok-4-fast')).toBe(false);
    expect(isOffered(listed, 'grok-4.9-gone')).toBe(false);
    expect(isOffered(listed, ' grok-4.7 ')).toBe(true);
    expect(isOffered(unlisted, 'grok-4-fast')).toBe(false);
    expect(isOffered(unlisted, 'my-custom-model')).toBe(true);
    expect(isOffered(listed, '')).toBe(true);
    expect(isOffered(null, 'grok-4-fast')).toBe(true); // no answer yet: nothing to judge by
    expect(isOffered({ models: ['a'], source: 'builtin' }, 'b')).toBe(true); // an older core
    expect(notOfferedText('grok-4-fast')).toBe('grok-4-fast (no longer offered)');
  });
});

// A retired name in any letter case and padded is still retired, as core's ModelCatalog.IsRetired; judged here
// without the CLI's listing, so only the retired check can catch it.
const retiredSpellings = ['GROK-4-FAST', 'Grok-4-Fast', ' GROK-4-FAST '];

describe('isOffered: a retired name in any letter case', () => {
  it.each(retiredSpellings)('%j is not offered, with or without the CLI\'s listing', (name) => {
    expect(isOffered(unlisted, name)).toBe(false);
    expect(isOffered(listed, name)).toBe(false);
  });

  it('a listed model and a custom name with no listing are unaffected; the listed check stays exact case', () => {
    expect(isOffered(listed, 'grok-4.6')).toBe(true);
    expect(isOffered(unlisted, 'grok-4.6')).toBe(true);
    expect(isOffered(unlisted, 'my-custom-model')).toBe(true);
    expect(isOffered(unlisted, 'grok-4-fast-custom')).toBe(true);
    expect(isOffered(listed, 'GROK-4.6')).toBe(false);
    expect(notOfferedText(' GROK-4-FAST ')).toBe('GROK-4-FAST (no longer offered)');
  });
});

describe('the pickers show a retired name in any letter case as no longer offered', () => {
  it.each(retiredSpellings)('Settings > Agents: %j', async (name) => {
    const { api } = fakeApi({ 'agents.models': () => unlisted });
    await mounted(AgentModelDialog, { api, agent: grok(name), title: 'Grok' });
    expect(picked('model-dialog-pick')).toBe('__stale__');
    const stale = q<HTMLOptionElement>('model-dialog-pick-stale')!;
    expect(stale.text).toBe(`${name.trim()} (no longer offered)`);
    expect(stale.disabled).toBe(true);
    expect(q('model-dialog-pick-text')).toBeNull();
  });

  it.each(retiredSpellings)('Member settings: %j', async (name) => {
    const member = { id: 3, teamId: 1, team: 'T', name: 'Ada', role: 'member', cli: 'grok', instructions: '', model: name, credential: 'default' };
    const { api } = fakeApi({
      'members.get': () => member,
      'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
      'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' } }),
      'agentProfiles.list': () => [grok('grok-4.7')],
      'agents.models': () => unlisted,
      'agents.commandLine': () => lines,
    });
    await mounted(MemberSettingsDialog, { api, memberId: 3 });
    expect(picked('member-model-pick')).toBe('__stale__');
    const stale = q<HTMLOptionElement>('member-model-stale')!;
    expect(stale.text).toBe(`${name.trim()} (no longer offered)`);
    expect(stale.disabled).toBe(true);
    expect(q('member-model')).toBeNull();
  });

  it('grok-4.6 and a custom name with no listing are picked as before', async () => {
    const a = fakeApi({ 'agents.models': () => unlisted });
    await mounted(AgentModelDialog, { api: a.api, agent: grok('grok-4.6'), title: 'Grok' });
    expect(q('model-dialog-pick')!.value).toBe('grok-4.6');
    expect(q('model-dialog-pick-stale')).toBeNull();
    for (const w of wrappers.splice(0)) w.unmount();
    const b = fakeApi({ 'agents.models': () => unlisted });
    await mounted(AgentModelDialog, { api: b.api, agent: grok('my-custom-model'), title: 'Grok' });
    expect(q('model-dialog-pick')!.value).toBe('__custom__');
    expect(q<HTMLInputElement>('model-dialog-pick-text')!.value).toBe('my-custom-model');
    expect(q('model-dialog-pick-stale')).toBeNull();
  });
});

describe('Settings > Agents: a default the agent no longer offers', () => {
  it('is shown as no longer offered, cannot be picked again, and choosing the default saves ""', async () => {
    const { api, of } = fakeApi({ 'agents.models': () => listed, 'agentProfiles.setDefaultModel': () => ({}) });
    await mounted(AgentModelDialog, { api, agent: grok('grok-4-fast'), title: 'Grok' });
    expect(texts('model-dialog-pick')).toEqual(['grok-4-fast (no longer offered)', "The CLI's default", 'grok-4.7 · from the CLI', 'grok-4.6 · from the CLI', 'Custom…']);
    expect(picked('model-dialog-pick')).toBe('__stale__');
    expect(q<HTMLOptionElement>('model-dialog-pick-stale')!.disabled).toBe(true);
    expect(q('model-dialog-pick-text')).toBeNull(); // not shown as a typed name

    await choose('model-dialog-pick', '');
    expect(q('model-dialog-pick-stale')).toBeNull();
    q<HTMLButtonElement>('model-dialog-save')!.click();
    await flushPromises();
    expect(of('agentProfiles.setDefaultModel')[0].params).toEqual({ baseCli: 'grok', model: '' });
  });

  it('a name the CLI no longer lists is replaced by a picked model', async () => {
    const { api, of } = fakeApi({ 'agents.models': () => listed, 'agentProfiles.setDefaultModel': () => ({}) });
    await mounted(AgentModelDialog, { api, agent: grok('grok-4.9-gone'), title: 'Grok' });
    expect(texts('model-dialog-pick')[0]).toBe('grok-4.9-gone (no longer offered)');
    await choose('model-dialog-pick', 'grok-4.7');
    q<HTMLButtonElement>('model-dialog-save')!.click();
    await flushPromises();
    expect(of('agentProfiles.setDefaultModel')[0].params).toEqual({ baseCli: 'grok', model: 'grok-4.7' });
  });

  it('without the CLI\'s listing a typed name stays Custom… as before', async () => {
    const { api } = fakeApi({ 'agents.models': () => unlisted });
    await mounted(AgentModelDialog, { api, agent: grok('my-custom-model'), title: 'Grok' });
    expect(q('model-dialog-pick')!.value).toBe('__custom__');
    expect(q<HTMLInputElement>('model-dialog-pick-text')!.value).toBe('my-custom-model');
    expect(q('model-dialog-pick-stale')).toBeNull();
  });
});

describe('Member settings: a member model the agent no longer offers', () => {
  function core(model: string) {
    const member = { id: 3, teamId: 1, team: 'T', name: 'Ada', role: 'member', cli: 'grok', instructions: '', model, credential: 'default' };
    return fakeApi({
      'members.get': () => member,
      'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
      'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' } }),
      'agentProfiles.list': () => [grok('grok-4.7')],
      'agents.models': () => listed,
      'agents.commandLine': () => lines,
      'members.update': (p) => ({ ...member, ...p }),
    });
  }

  it('is shown as no longer offered and choosing the default saves ""', async () => {
    const { api, of } = core('grok-4-fast');
    await mounted(MemberSettingsDialog, { api, memberId: 3 });
    expect(picked('member-model-pick')).toBe('__stale__');
    expect(q<HTMLOptionElement>('member-model-stale')!.text).toBe('grok-4-fast (no longer offered)');
    expect(q<HTMLOptionElement>('member-model-stale')!.disabled).toBe(true);
    expect(q('member-model')).toBeNull();

    await choose('member-model-pick', '');
    expect(q('member-model-stale')).toBeNull();
    q<HTMLButtonElement>('save-general')!.click();
    await flushPromises();
    expect(of('members.update')[0].params.model).toBe('');
  });

  it('Custom… from a stale name starts empty, not with the stale name', async () => {
    const { api } = core('grok-4-fast');
    await mounted(MemberSettingsDialog, { api, memberId: 3 });
    await choose('member-model-pick', '__custom__');
    expect(q<HTMLInputElement>('member-model')!.value).toBe('');
  });

  it('an offered model is picked as before', async () => {
    const { api } = core('grok-4.6');
    await mounted(MemberSettingsDialog, { api, memberId: 3 });
    expect(q('member-model-pick')!.value).toBe('grok-4.6');
    expect(q('member-model-stale')).toBeNull();
  });
});

describe('Refresh list judges the stored name again', () => {
  async function refresh() { q<HTMLButtonElement>('model-dialog-refresh')!.click(); await flushPromises(); }

  it('marks a previously offered name stale after refresh', async () => {
    const { api } = fakeApi({ 'agents.models': (p) => p.refresh ? { ...listed, models: ['grok-4.6'], items: [] } : listed });
    await mounted(AgentModelDialog, { api, agent: grok('grok-4.7'), title: 'Grok' });
    await refresh();
    expect(q('model-dialog-pick-stale')?.textContent).toBe('grok-4.7 (no longer offered)');
  });

  it('marks a Custom… name stale when refresh first gets a CLI list', async () => {
    const { api } = fakeApi({ 'agents.models': (p) => p.refresh ? listed : unlisted });
    await mounted(AgentModelDialog, { api, agent: grok('my-custom-model'), title: 'Grok' });
    expect(q('model-dialog-pick-text')).not.toBeNull();
    await refresh();
    expect(q('model-dialog-pick-stale')?.textContent).toBe('my-custom-model (no longer offered)');
    expect(picked('model-dialog-pick')).toBe('__stale__');
    expect(q('model-dialog-pick-text')).toBeNull();
  });

  it('a name the person typed in Custom… goes stale too when refresh brings a CLI list without it', async () => {
    const { api } = fakeApi({ 'agents.models': (p) => p.refresh ? listed : unlisted });
    await mounted(AgentModelDialog, { api, agent: grok(''), title: 'Grok' });
    await choose('model-dialog-pick', '__custom__');
    const input = q<HTMLInputElement>('model-dialog-pick-text')!;
    input.value = 'typed-model'; input.dispatchEvent(new Event('input')); await flushPromises();
    await refresh();
    expect(q('model-dialog-pick-stale')?.textContent).toBe('typed-model (no longer offered)');
  });

  it('without a CLI list after refresh a Custom… name stays as typed', async () => {
    const { api } = fakeApi({ 'agents.models': () => unlisted });
    await mounted(AgentModelDialog, { api, agent: grok('my-custom-model'), title: 'Grok' });
    await refresh();
    expect(q('model-dialog-pick')!.value).toBe('__custom__');
    expect(q<HTMLInputElement>('model-dialog-pick-text')!.value).toBe('my-custom-model');
    expect(q('model-dialog-pick-stale')).toBeNull();
  });

  it('a Custom… name the new list offers is selected from the list', async () => {
    const newer = { ...listed, models: ['grok-4.8', 'grok-4.7'], items: [{ model: 'grok-4.8', from: 'cli', fromLabel: 'the CLI' }, { model: 'grok-4.7', from: 'cli', fromLabel: 'the CLI' }] };
    const { api } = fakeApi({ 'agents.models': (p) => p.refresh ? newer : unlisted });
    await mounted(AgentModelDialog, { api, agent: grok('grok-4.8'), title: 'Grok' });
    expect(q('model-dialog-pick')!.value).toBe('__custom__');
    await refresh();
    expect(q('model-dialog-pick')!.value).toBe('grok-4.8');
    expect(q('model-dialog-pick-text')).toBeNull();
    expect(q('model-dialog-pick-stale')).toBeNull();
  });

  it('typing in Custom… with a CLI list keeps the picker in Custom… whatever the name', async () => {
    const { api, of } = fakeApi({ 'agents.models': () => listed, 'agentProfiles.setDefaultModel': () => ({}) });
    await mounted(AgentModelDialog, { api, agent: grok(''), title: 'Grok' });
    await choose('model-dialog-pick', '__custom__');
    const input = q<HTMLInputElement>('model-dialog-pick-text')!;
    for (const v of ['grok-4', 'grok-4.7', 'grok-4.7x']) { input.value = v; input.dispatchEvent(new Event('input')); await flushPromises(); }
    expect(q('model-dialog-pick')!.value).toBe('__custom__');
    expect(q('model-dialog-pick-stale')).toBeNull();
    q<HTMLButtonElement>('model-dialog-save')!.click();
    await flushPromises();
    expect(of('agentProfiles.setDefaultModel')[0].params).toEqual({ baseCli: 'grok', model: 'grok-4.7x' });
  });
});