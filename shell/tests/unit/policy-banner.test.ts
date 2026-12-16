// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import NewTeamDialog from '../../src/renderer/src/components/NewTeamDialog.vue';
import PolicyBanner from '../../src/renderer/src/components/PolicyBanner.vue';
import { complianceLine, dueDateText, pausedReason } from '../../src/renderer/src/policyView';
import type { AgentCard, ComputerPolicyDoc } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The update requirement's banner (a newer Yawble by a date, or out of policy until updated, with Update), the reason a
// member on a disallowed agent is paused, and the New team dialog under a computer policy (default preselected,
// disallowed agents disabled).

const doc = (over: Partial<ComputerPolicyDoc> = {}): ComputerPolicyDoc => ({
  managed: true, org: 'Acme', version: 3, restrictsAgents: true, allowed: { claude: ['*'], codex: ['gpt-5'] },
  default: { agent: 'codex', model: 'gpt-5' }, signingMode: null, requireLatest: { graceDays: 7 },
  compliance: { defaultAllowed: true, agentsLimited: true }, ...over,
});
const withState = (state: 'ok' | 'update_due' | 'out_of_policy' | 'cannot_enforce', dueBy: string | null = '2026-12-30T00:00:00Z') =>
  doc({ compliance: { defaultAllowed: true, agentsLimited: true, update: state, updateDueBy: dueBy } });

function fakeApi(policy: unknown, extra: Record<string, (p: any) => unknown> = {}, remote = false) {
  const calls: { method: string; params: any }[] = [];
  const installs: number[] = [];
  const api = {
    remote,
    getInfo: async () => { throw new Error('no'); },
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (method === 'policy.view') { if (policy instanceof Error) throw policy; return policy; }
      if (method === 'agentProfiles.list') return [];
      if (method === 'teams.githubRepos') return { github: [], recent: [] };
      if (extra[method]) return extra[method]!(params);
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
    installUpdate: async () => { installs.push(1); },
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls, installs, of: (m: string) => calls.filter((c) => c.method === m) };
}

const wrappers: VueWrapper[] = [];
afterEach(() => { while (wrappers.length) wrappers.pop()!.unmount(); });
const keep = <T extends VueWrapper>(w: T) => { wrappers.push(w); return w; };

describe('complianceLine', () => {
  it('update_due names the organization and the date; out_of_policy says until updated', () => {
    const due = complianceLine(withState('update_due'))!;
    expect(due.kind).toBe('update_due');
    expect(due.text).toBe(`A newer Yawble is required by Acme by ${dueDateText('2026-12-30T00:00:00Z')}.`);
    const out = complianceLine(withState('out_of_policy'))!;
    expect(out).toEqual({ kind: 'out_of_policy', text: "This computer is out of Acme's policy until it is updated." });
  });
  it('a missing date still reads, an unreadable one is kept as written, and cannot_enforce counts as due', () => {
    expect(complianceLine(withState('update_due', null))!.text).toBe('A newer Yawble is required by Acme.');
    expect(dueDateText('soon')).toBe('soon');
    expect(dueDateText(null)).toBe('');
    expect(complianceLine(withState('cannot_enforce'))!.kind).toBe('update_due');
  });
  it('nothing when ok, unmanaged, no state (an older core) or no policy', () => {
    expect(complianceLine(withState('ok'))).toBeNull();
    expect(complianceLine({ ...withState('update_due'), managed: false })).toBeNull();
    expect(complianceLine(doc())).toBeNull();
    expect(complianceLine(null)).toBeNull();
  });
  it('no organization name reads "your organization"', () => {
    expect(complianceLine({ ...withState('out_of_policy'), org: null })!.text).toContain("your organization's policy");
  });
});

describe('PolicyBanner', () => {
  it('shows Set by <Org>, the line and an Update button while an update is due', async () => {
    const w = keep(mount(PolicyBanner, { props: { api: fakeApi(withState('update_due')).api } }));
    await flushPromises();
    expect(w.get('[data-test=policy-banner]').attributes('data-state')).toBe('update_due');
    expect(w.get('[data-test=managed-by]').text()).toBe('Set by Acme');
    expect(w.get('[data-test=policy-banner-text]').text()).toContain('A newer Yawble is required by Acme by');
    expect(w.find('[data-test=policy-banner-update]').exists()).toBe(true);
  });
  it('out of policy shows its own state', async () => {
    const w = keep(mount(PolicyBanner, { props: { api: fakeApi(withState('out_of_policy')).api } }));
    await flushPromises();
    expect(w.get('[data-test=policy-banner]').attributes('data-state')).toBe('out_of_policy');
    expect(w.get('[data-test=policy-banner-text]').text()).toBe("This computer is out of Acme's policy until it is updated.");
  });
  it('shows nothing when ok, with an older core, or when policy.view fails', async () => {
    for (const p of [withState('ok'), doc(), new Error('older core')]) {
      const w = keep(mount(PolicyBanner, { props: { api: fakeApi(p).api } }));
      await flushPromises();
      expect(w.find('[data-test=policy-banner]').exists()).toBe(false);
    }
  });
  it('Update checks, downloads and restarts to install', async () => {
    const f = fakeApi(withState('update_due'), {
      'updates.check': () => ({ state: 'available', canInstall: true }),
      'updates.download': () => ({ state: 'ready', canInstall: true }),
    });
    const w = keep(mount(PolicyBanner, { props: { api: f.api } }));
    await flushPromises();
    await w.get('[data-test=policy-banner-update]').trigger('click');
    await flushPromises();
    expect(f.calls.map((c) => c.method).filter((m) => m.startsWith('updates.'))).toEqual(['updates.check', 'updates.download']);
    expect(f.installs).toHaveLength(1);
  });
  it('an Update that fails says why', async () => {
    const f = fakeApi(withState('out_of_policy'), { 'updates.check': () => { throw new Error('offline'); } });
    const w = keep(mount(PolicyBanner, { props: { api: f.api } }));
    await flushPromises();
    await w.get('[data-test=policy-banner-update]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=policy-banner-error]').text()).toContain('offline');
    expect(f.installs).toHaveLength(0);
  });
  it('a cloud viewer reads the line but has no Update button', async () => {
    const w = keep(mount(PolicyBanner, { props: { api: fakeApi(withState('update_due'), {}, true).api } }));
    await flushPromises();
    expect(w.find('[data-test=policy-banner-text]').exists()).toBe(true);
    expect(w.find('[data-test=policy-banner-update]').exists()).toBe(false);
  });
});

describe('pausedReason', () => {
  it('names the organization, the agent and the model, and says to choose an allowed one', () => {
    expect(pausedReason(doc(), 'grok')).toBe('Acme does not allow grok here. Choose an allowed one.');
    expect(pausedReason(doc(), 'codex', 'gpt-4')).toBe('Acme does not allow codex / gpt-4 here. Choose an allowed one.');
  });
  it('none for an allowed agent or model, a wildcard, an empty model, an unrestricted or unmanaged policy', () => {
    expect(pausedReason(doc(), 'claude', 'opus')).toBeNull();
    expect(pausedReason(doc(), 'codex', 'gpt-5')).toBeNull();
    expect(pausedReason(doc(), 'codex', '')).toBeNull();
    expect(pausedReason(doc({ restrictsAgents: false }), 'grok')).toBeNull();
    expect(pausedReason(doc({ managed: false }), 'grok')).toBeNull();
    expect(pausedReason(null, 'grok')).toBeNull();
  });
  it('the member pane shows it with Set by <Org> when the member is on a disallowed agent, and not otherwise', async () => {
    const card = (cli: string) => ({
      member: { id: 1, teamId: 1, team: 'Web', name: 'Ann', role: 'member', cli, instructions: '', model: '', credential: '' },
      state: 'idle', attention: null, queuedInstructions: 0,
    }) as unknown as AgentCard;
    const bad = keep(mount(MemberPane, { props: { card: card('grok'), api: fakeApi(doc()).api } }));
    await flushPromises();
    expect(bad.get('[data-test=policy-paused]').text()).toContain('Set by Acme');
    expect(bad.get('[data-test=policy-paused]').text()).toContain('Acme does not allow grok here. Choose an allowed one.');
    const ok = keep(mount(MemberPane, { props: { card: card('claude'), api: fakeApi(doc()).api } }));
    await flushPromises();
    expect(ok.find('[data-test=policy-paused]').exists()).toBe(false);
  });
});

describe('New team dialog under a computer policy', () => {
  const open = async (policy: unknown, extra: Record<string, (p: any) => unknown> = {}) => {
    const f = fakeApi(policy, {
      'agents.models': (p: any) => ({ models: [], source: 'builtin', agent: p?.agent }),
      'roles.list': () => [],
      ...extra,
    });
    const w = keep(mount(NewTeamDialog, { props: { api: f.api }, attachTo: document.body }));
    await flushPromises();
    return { w, ...f };
  };
  const select = (w: VueWrapper, test: string) => w.get(`[data-test=${test}]`).element as HTMLSelectElement;

  it('starts the Manager on the policy default agent', async () => {
    const { w } = await open(doc());
    expect(select(w, 'manager-cli').value).toBe('codex');
  });
  it('disables the agents the policy leaves out, with the reason in their text', async () => {
    const { w } = await open(doc());
    const options = [...select(w, 'manager-cli').options];
    const grok = options.find((o) => o.value === 'grok')!;
    expect(grok.disabled).toBe(true);
    expect(grok.textContent).toContain('Not allowed by Acme');
    const claude = options.find((o) => o.value === 'claude')!;
    expect(claude.disabled).toBe(false);
    expect(claude.textContent).not.toContain('Not allowed');
  });
  it('without a policy nothing is disabled and the Manager stays on its own agent', async () => {
    const { w } = await open(new Error('older core'));
    expect(select(w, 'manager-cli').value).toBe('claude');
    expect([...select(w, 'manager-cli').options].every((o) => !o.disabled)).toBe(true);
  });
  it('a default the policy itself does not allow is not preselected', async () => {
    const { w } = await open(doc({ compliance: { defaultAllowed: false, agentsLimited: true } }));
    expect(select(w, 'manager-cli').value).toBe('claude');
  });
});
