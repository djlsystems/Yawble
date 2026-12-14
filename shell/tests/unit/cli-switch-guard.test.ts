// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import ConfirmDialog from '../../src/renderer/src/components/ConfirmDialog.vue';
import MemberSettingsDialog from '../../src/renderer/src/components/MemberSettingsDialog.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { confirmState } from '../../src/renderer/src/confirm';

// A CLI the launch would refuse: the existing confirm offers Remove or Cancel, and Cancel sends nothing further.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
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
  return { api, calls };
}

const found = (cliId: string, version: string): DetectedCli => ({
  cliId, found: true, launcherPath: `/bin/${cliId}`, executablePath: `/opt/${cliId}/${version}`, version, installKind: 'native',
  readOnlyFolders: [`/opt/${cliId}`], configFolders: [`/home/u/.${cliId}`], problems: [], installHelp: '',
});
const builtin = (name: string, defaultModel = '') => ({ id: 0, name, baseCli: name, custom: false, defaultModel, argsBefore: [], argsAfter: [], removedArgs: [] });
const mine = { id: 7, name: 'Claude - Opus long runs', baseCli: 'claude', custom: true, defaultModel: 'opus', argsBefore: [], argsAfter: [], removedArgs: [] };

function core(extra: Record<string, (p: any) => unknown> = {}) {
  return {
    'agents.detect': () => [found('claude', '2.2.0'), found('grok', '1.0.77')],
    'agentProfiles.list': () => [builtin('claude', 'opus'), builtin('grok'), mine],
    'agents.commandLine': () => ({ cli: 'claude', model: { model: '', source: 'cli', label: "The CLI's default" }, headless: { argv: ['claude'], env: [] }, interactive: { argv: ['claude'], env: [] } }),
    'agents.models': () => ({ models: ['opus', 'haiku'], source: 'builtin' }),
    'agents.versionStatus': (p: any) => ({ cli: p.cli, detected: '2.2.0', lastRun: '2.2.0', changed: false }),
    'agentProfiles.check': () => [],
    ...extra,
  };
}

const overlap = [
  'Alpha/Ada',
  "filesystem: 'C:\\YawbleGuard' overlaps the implicitly denied 'C:\\YawbleGuard\\denied' and can never be granted",
  '',
  'Alpha/Bea (Manager)',
  "filesystem: 'C:\\YawbleGuard\\denied\\secrets' overlaps the implicitly denied 'C:\\YawbleGuard\\denied' and can never be granted",
].join('\n');

function guardrail(message: string) {
  return Object.assign(new Error(`CoreRpcError[cli_guardrail]: ${message}`), { code: 'cli_guardrail' });
}

const wrappers: VueWrapper[] = [];
beforeEach(() => { vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] }); });
afterEach(() => {
  confirmState.value?.resolve(false);
  while (wrappers.length) wrappers.pop()!.unmount();
  document.body.innerHTML = '';
  vi.useRealTimers();
});
async function settle() {
  await flushPromises();
  vi.advanceTimersByTime(500);
  await flushPromises();
}
function mountConfirm() {
  const dialog = mount(ConfirmDialog, { attachTo: document.body });
  wrappers.push(dialog);
  return dialog;
}

const member = { id: 3, teamId: 1, team: 'Alpha', name: 'Ada', role: 'member', cli: 'claude', instructions: 'job', model: '', credential: 'default' };
const memberCore = (extra: Record<string, (p: any) => unknown> = {}) => core({
  'members.get': () => member,
  'policy.getMember': () => ({ backend: 'x', global: {}, override: {}, loosen: {}, widening: [], violations: [], effective: { notes: [] }, implicit: { readwrite: [], readonly: [], denied: [] }, loosenSummary: [] }),
  'credentials.status': () => ({ claude: { mode: 'subscription' }, grok: { mode: 'login' } }),
  'members.update': (p) => ({ ...member, ...p }),
  ...extra,
});

describe('member settings: a CLI the launch would refuse', () => {
  it('Cancel puts the agent select back and sends nothing further', async () => {
    const { api, calls } = fakeApi(memberCore({
      'members.update': () => { throw guardrail(overlap); },
    }));
    const confirm = mountConfirm();
    const w = mount(MemberSettingsDialog, { props: { memberId: 3, api } });
    wrappers.push(w);
    await settle();
    await w.get('[data-test=member-cli]').setValue('grok');
    await settle();
    await w.get('[data-test=save-general]').trigger('click');
    await settle();
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('Alpha/Ada');
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('Alpha/Bea (Manager)');
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('overlaps the implicitly denied');
    expect(confirm.get('[data-test=confirm-cancel]').text()).toBe('Cancel');
    expect(confirm.get('[data-test=confirm-ok]').text()).toBe('Remove the conflicting grants');
    const updates = () => calls.filter((c) => c.method === 'members.update');
    expect(updates()).toHaveLength(1);
    expect(updates()[0].params.removeConflictingGrants).toBeUndefined();
    await confirm.get('[data-test=confirm-cancel]').trigger('click');
    await settle();
    expect((w.get('[data-test=member-cli]').element as HTMLSelectElement).value).toBe('claude');
    expect(updates()).toHaveLength(1);
    expect(confirmState.value).toBeNull();
  });

  it('Remove saves the new CLI and asks for the conflicting grants to be dropped', async () => {
    const { api, calls } = fakeApi(memberCore({
      'members.update': (p) => {
        if (!p.removeConflictingGrants) throw guardrail("filesystem: 'C:\\YawbleGuard\\denied' overlaps the implicitly denied 'C:\\YawbleGuard\\denied' and can never be granted");
        return { ...member, ...p };
      },
    }));
    const confirm = mountConfirm();
    const w = mount(MemberSettingsDialog, { props: { memberId: 3, api } });
    wrappers.push(w);
    await settle();
    await w.get('[data-test=member-cli]').setValue('grok');
    await settle();
    await w.get('[data-test=save-general]').trigger('click');
    await settle();
    await confirm.get('[data-test=confirm-ok]').trigger('click');
    await settle();
    const updates = calls.filter((c) => c.method === 'members.update');
    expect(updates).toHaveLength(2);
    expect(updates[1].params).toMatchObject({ cli: 'grok', removeConflictingGrants: true });
    expect(w.get('[data-test=member-cli]').element).toHaveProperty('value', 'grok');
  });

  it('a CLI the core accepts saves once and asks nothing', async () => {
    const { api, calls } = fakeApi(memberCore());
    mountConfirm();
    const w = mount(MemberSettingsDialog, { props: { memberId: 3, api } });
    wrappers.push(w);
    await settle();
    await w.get('[data-test=member-cli]').setValue('grok');
    await settle();
    await w.get('[data-test=save-general]').trigger('click');
    await settle();
    expect(confirmState.value).toBeNull();
    const updates = calls.filter((c) => c.method === 'members.update');
    expect(updates).toHaveLength(1);
    expect(updates[0].params.cli).toBe('grok');
    expect(updates[0].params.removeConflictingGrants).toBeUndefined();
  });
});

describe('agents screen: moving onto a base CLI the launch would refuse', () => {
  async function open(extra: Record<string, (p: any) => unknown>) {
    const { api, calls } = fakeApi(core(extra));
    const w = mount(AgentsDialog, { props: { api, inline: true }, attachTo: document.body });
    wrappers.push(w);
    await settle();
    return { w, calls };
  }

  it('lists each member and their grants; Cancel moves nobody', async () => {
    let moves = 0;
    const { w, calls } = await open({
      'agentProfiles.delete': (p) => {
        if (!p.moveToBase) throw new Error(`${mine.name} is in use by Alpha/Ada, Alpha/Bea (Manager); move them to claude or choose another agent for them first`);
        moves += 1;
        if (!p.removeConflictingGrants) throw guardrail(overlap);
        return { deleted: true };
      },
    });
    const confirm = mountConfirm();
    await w.get('[data-test=agent-custom-Claude\\ -\\ Opus\\ long\\ runs] [data-test=tile-delete]').trigger('click');
    await settle();
    await w.get('[data-test=delete-confirm]').trigger('click');
    await settle();
    await w.get('[data-test=delete-move]').trigger('click');
    await settle();
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('Alpha/Ada');
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('Alpha/Bea (Manager)');
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('C:\\YawbleGuard');
    expect(confirm.get('[data-test=confirm-message]').text()).toContain('C:\\YawbleGuard\\denied\\secrets');
    expect(confirm.get('[data-test=confirm-ok]').text()).toBe('Remove the conflicting grants');
    await confirm.get('[data-test=confirm-cancel]').trigger('click');
    await settle();
    expect(moves).toBe(1);
    expect(calls.filter((c) => c.method === 'agentProfiles.delete').map((c) => c.params)).toEqual([
      { id: 7, moveToBase: false },
      { id: 7, moveToBase: true },
    ]);
    expect(w.find('[data-test=agents-notice]').exists()).toBe(false);
  });

  it('Remove strips the grants, then moves everyone and deletes the agent', async () => {
    const { w, calls } = await open({
      'agentProfiles.delete': (p) => {
        if (!p.moveToBase) throw new Error(`${mine.name} is in use by Alpha/Ada; move them to claude or choose another agent for them first`);
        if (!p.removeConflictingGrants) throw guardrail(overlap);
        return { deleted: true };
      },
    });
    const confirm = mountConfirm();
    await w.get('[data-test=agent-custom-Claude\\ -\\ Opus\\ long\\ runs] [data-test=tile-delete]').trigger('click');
    await settle();
    await w.get('[data-test=delete-confirm]').trigger('click');
    await settle();
    await w.get('[data-test=delete-move]').trigger('click');
    await settle();
    await confirm.get('[data-test=confirm-ok]').trigger('click');
    await settle();
    expect(calls.filter((c) => c.method === 'agentProfiles.delete').map((c) => c.params)).toEqual([
      { id: 7, moveToBase: false },
      { id: 7, moveToBase: true },
      { id: 7, moveToBase: true, removeConflictingGrants: true },
    ]);
    expect(w.get('[data-test=agents-notice]').text()).toContain(`${mine.name} deleted.`);
  });

  it('a move nobody conflicts with asks nothing extra', async () => {
    const { w, calls } = await open({
      'agentProfiles.delete': (p) => {
        if (!p.moveToBase) throw new Error(`${mine.name} is in use by Alpha/Ada; move them to claude or choose another agent for them first`);
        return { deleted: true };
      },
    });
    mountConfirm();
    await w.get('[data-test=agent-custom-Claude\\ -\\ Opus\\ long\\ runs] [data-test=tile-delete]').trigger('click');
    await settle();
    await w.get('[data-test=delete-confirm]').trigger('click');
    await settle();
    await w.get('[data-test=delete-move]').trigger('click');
    await settle();
    expect(confirmState.value).toBeNull();
    expect(calls.filter((c) => c.method === 'agentProfiles.delete').map((c) => c.params)).toEqual([
      { id: 7, moveToBase: false },
      { id: 7, moveToBase: true },
    ]);
  });
});
