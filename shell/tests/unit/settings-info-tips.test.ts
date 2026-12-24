// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import SettingsView, { type SettingsTab } from '../../src/renderer/src/components/SettingsView.vue';
import { settingsTips } from '../../src/renderer/src/settingsTips';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings: an (i) (InfoTip) next to each label a person could not understand on its own, on every tab. Each tab is
// opened in the Settings page over a fake API; each of its (i) buttons is present, and a click opens a popover with that
// label's text from settingsTips (a plain explanation and an example). No core, no CLI, no network.

const claude: DetectedCli = {
  cliId: 'claude', found: true, launcherPath: '/bin/claude', executablePath: '/opt/claude/2.2.0', version: '2.2.0', installKind: 'native',
  readOnlyFolders: [], configFolders: [], problems: [], installHelp: '',
};
const linkOff = {
  state: 'off', url: null, defaultUrl: 'https://cloud.example/', pairUrl: null, machineName: 'DESK', code: null, codeExpiresAt: null,
  instanceId: null, instanceName: null, org: null, workgroup: null, viewers: [], error: null,
};
const linkOn = { ...linkOff, state: 'online', url: 'https://cloud.example/', instanceId: 'i-1', instanceName: 'DESK', org: 'Contoso', workgroup: 'Platform' };

/** The answers the tabs read when they open; any other call fails, as an older core would. */
const answers: Record<string, unknown> = {
  'updates.status': { state: 'upToDate', current: '1.0.0', latest: '1.0.0', auto: true, managed: false, canInstall: true, available: false, notesUrl: '', checkedAt: null },
  'ops.backups': [],
  'ops.keepDaily': { keepDaily: 7 },
  'agents.detect': [claude],
  'concierge.defaults': { defaultAgent: null, notesLimit: 10000, notesLimits: [10000, 20000], lessonsLimit: 4000, lessonsLimits: [4000, 8000] },
  'skills.conciergeLessons': { version: 0, skillId: null, count: 0, updatedAt: null, writer: null },
  'teams.defaults': { manager: { name: 'Manager', cli: 'claude' }, members: [], memberNames: ['Ana'], countries: [{ code: 'en-US', label: 'United States' }], country: 'en-US', usedCount: 0, hireList: [] },
  'roles.list': [],
  'scripts.appSettings': { tellOtherTeams: true, runLimit: 4 },
  'network.certCheckHosts': { port: 80, methods: ['GET', 'POST'], hosts: [{ pattern: 'ocsp.digicert.com', authority: 'DigiCert', pathPrefix: null }] },
  'skills.list': [],
  'policy.getGlobal': {
    app: { maxConcurrentAgents: 4, backend: 'sandbox' }, network: { allowHosts: [] },
    filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] },
    compute: { wallTimeoutSec: 3600, idleTimeoutSec: 600 }, ui: { clipboard: 'none' },
  },
  'integrations.list': { integrations: [] },
  'integrations.apiList': [],
  'integrations.mcpList': [],
  'integrations.connections': [],
  'link.devices': { signing: 'warn', people: [], pending: [] },
  'ops.doctorLast': { checks: [], checkedAt: null },
};

function fakeApi(over: Record<string, unknown> = {}) {
  const all = { ...answers, ...over };
  return {
    call: async (method: string) => {
      if (method in all) return structuredClone(all[method]);
      throw new Error(`not in this fake: ${method}`);
    },
    onEvent: () => () => {},
    getInfo: async () => ({ version: '1', platform: 'win', os: 'Windows', dotnet: '10', sandbox: { sdkVersion: '1', nativeVersion: '1', requestContract: 'v1', telemetryEnabled: false }, schema: ['0001_init'] }),
    getAvailableBackends: async () => [],
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
}

let wrapper: VueWrapper | null = null;
afterEach(() => { wrapper?.unmount(); wrapper = null; document.body.innerHTML = ''; });

async function open(tab: SettingsTab, over: Record<string, unknown> = {}) {
  wrapper = mount(SettingsView, { props: { api: fakeApi(over), tab, teams: [], landing: false }, attachTo: document.body });
  await flushPromises();
  return wrapper;
}

/** Each (i) on the page: present, and a click opens its popover with the expected text (an explanation and an example). */
async function expectTips(w: VueWrapper, expected: Record<string, string>) {
  const ids = Object.keys(expected);
  await vi.waitFor(() => {
    for (const id of ids) expect(w.find(`button[data-test=${id}]`).exists(), id).toBe(true);
  });
  const shown = w.findAll('button.infotip-btn').map((b) => b.attributes('data-test'));
  expect(shown.sort()).toEqual([...ids].sort());
  for (const id of ids) {
    const button = w.get(`button[data-test=${id}]`);
    expect(button.attributes('aria-label')).toMatch(/^About \S/);
    await button.trigger('click');
    const pop = w.get(`[data-test=${id}-text]`);
    expect(pop.text().trim().length).toBeGreaterThan(0);
    expect(pop.text()).toBe(expected[id]);
    expect(pop.text()).toContain('For example');
    await button.trigger('click');
    expect(w.find(`[data-test=${id}-text]`).exists()).toBe(false);
  }
}

describe('settingsTips: every text explains and gives an example', () => {
  it('each tab has texts, each non-empty with "For example"', () => {
    expect(Object.keys(settingsTips).sort()).toEqual(['agents', 'concierge', 'general', 'guardrails', 'health', 'integrations', 'link', 'network', 'scripts', 'skills', 'system', 'teams']);
    for (const [tab, tips] of Object.entries(settingsTips)) {
      expect(Object.keys(tips).length, tab).toBeGreaterThan(0);
      for (const [key, text] of Object.entries(tips)) {
        expect(text.trim().length, `${tab}.${key}`).toBeGreaterThan(40);
        expect(text, `${tab}.${key}`).toContain('For example');
      }
    }
  });
});

describe('Settings tabs: each (i) renders with its text and opens', () => {
  it('General: each sub-tab, Updates first', async () => {
    const t = settingsTips.general;
    const w = await open('general', { 'updates.autoStatus': { on: false, effective: true, disabledReason: null, phase: 'off', waitingFor: [], readySince: null, longWait: false, longWaitText: null, countdown: null, notNowUntil: null, updatedItself: null } });
    expect(w.get('[data-test=general-tab-updates]').attributes('role')).toBe('tab');
    expect(w.get('[data-test=general-tab-updates]').attributes('aria-selected')).toBe('true');
    await expectTips(w, { 'tip-general-updates-auto': t.updatesAuto, 'tip-general-updates-auto-restart': t.updatesAutoRestart });
    await w.get('[data-test=general-tab-running]').trigger('click');
    expect(w.get('[data-test=general-tab-running]').attributes('aria-selected')).toBe('true');
    expect(w.find('button.infotip-btn').exists()).toBe(false);
    await w.get('[data-test=general-tab-backups]').trigger('click');
    expect(w.get('[data-test=general-tab-backups]').attributes('aria-selected')).toBe('true');
    await expectTips(w, { 'tip-general-keep-daily': t.keepDaily });
  });

  it('Agents', async () => {
    const t = settingsTips.agents;
    await expectTips(await open('agents'), {
      'tip-agents-detect': t.detect, 'tip-agents-terminal': t.terminal, 'tip-agents-test': t.test,
      'tip-agents-command-line': t.commandLine, 'tip-agents-model': t.model, 'tip-agents-duplicate': t.duplicate,
    });
  });

  it('Concierge', async () => {
    const t = settingsTips.concierge;
    await expectTips(await open('concierge'), {
      'tip-concierge-default-agent': t.defaultAgent, 'tip-concierge-notes-limit': t.notesLimit, 'tip-concierge-lessons-limit': t.lessonsLimit,
    });
  });

  it('Teams', async () => {
    const t = settingsTips.teams;
    const w = await open('teams');
    expect(w.get('[data-test=teams-tab-keys]').attributes('aria-selected')).toBe('true');
    await w.get('[data-test=teams-tab-agents]').trigger('click');
    await expectTips(w, { 'tip-teams-default-agents': t.defaultAgents });
    await w.get('[data-test=teams-tab-hire]').trigger('click');
    await expectTips(w, { 'tip-teams-hire-list': t.hireList });
    await w.get('[data-test=teams-tab-names]').trigger('click');
    await expectTips(w, { 'tip-teams-country': t.country });
    await w.get('[data-test=teams-tab-roles]').trigger('click');
    await expectTips(w, { 'tip-teams-roles': t.roles });
  });

  it('Scripts', async () => {
    const t = settingsTips.scripts;
    await expectTips(await open('scripts'), { 'tip-scripts-tell-other-teams': t.tellOtherTeams, 'tip-scripts-run-limit': t.runLimit });
  });

  it('Settings has no Network tab; the certificate-check tips are on Guardrails > Network', async () => {
    const w = await open('globalPolicy');
    expect(w.find('[data-test=open-network]').exists()).toBe(false);
    // Guardrails is loaded on demand, so the sub-tab is not in the page until that import settles.
    await vi.waitFor(() => expect(w.find('[data-test=guardrails-tab-network]').exists()).toBe(true));
    await w.get('[data-test=guardrails-tab-network]').trigger('click');
    const t = settingsTips.network;
    const g = settingsTips.guardrails;
    await expectTips(w, {
      'tip-guardrails-allow-hosts': g.allowHosts, 'tip-network-cert-checks': t.certChecks, 'tip-network-hosts': t.hosts,
    });
    expect(w.get('[data-test=settings-network]').text()).toContain('Certificate checks');
  });

  it('Skills: the new-skill form', async () => {
    const w = await open('skills');
    await vi.waitFor(() => expect(w.find('[data-test=skill-new]').exists()).toBe(true));
    await w.get('[data-test=skill-new]').trigger('click');
    const t = settingsTips.skills;
    await expectTips(w, { 'tip-skills-name': t.name, 'tip-skills-description': t.description, 'tip-skills-roles': t.roles, 'tip-skills-body': t.body });
  });

  it('Guardrails: each sub-tab shows its own (i); the check (i) is on Check only, which opens first', async () => {
    const t = settingsTips.guardrails;
    const n = settingsTips.network;
    const w = await open('globalPolicy');
    await expectTips(w, { 'tip-guardrails-check': t.guardrailCheck });
    await w.get('[data-test=guardrails-tab-limits]').trigger('click');
    await expectTips(w, {
      'tip-guardrails-max-concurrent': t.maxConcurrent, 'tip-guardrails-heavy-work': t.heavyWork,
      'tip-guardrails-wall-timeout': t.wallTimeout, 'tip-guardrails-idle-timeout': t.idleTimeout,
    });
    await w.get('[data-test=guardrails-tab-network]').trigger('click');
    await expectTips(w, { 'tip-guardrails-allow-hosts': t.allowHosts, 'tip-network-cert-checks': n.certChecks, 'tip-network-hosts': n.hosts });
    await w.get('[data-test=guardrails-tab-files]').trigger('click');
    await expectTips(w, {
      'tip-guardrails-grantable-roots': t.grantableRoots, 'tip-guardrails-readonly': t.readonly,
      'tip-guardrails-readwrite': t.readwrite, 'tip-guardrails-denied': t.denied,
    });
    await w.get('[data-test=guardrails-tab-desktop]').trigger('click');
    await expectTips(w, { 'tip-guardrails-clipboard': t.clipboard });
    expect(w.find('[data-test=guardrails-tab-sandbox]').exists()).toBe(false);
    expect(w.find('[data-test=tip-guardrails-backend]').exists()).toBe(false);
    expect('backend' in t).toBe(false);
  });
  it('Integrations: CLIs, APIs, MCP servers, Connections', async () => {
    const t = settingsTips.integrations;
    // The tabs are kept in the page (v-show): every one's (i) is there.
    await expectTips(await open('integrations'), {
      'tip-integrations-cli': t.cli, 'tip-integrations-api': t.api, 'tip-integrations-mcp': t.mcp, 'tip-integrations-connections': t.connections,
    });
  });

  it('Cloud Link, not attached: the site address', async () => {
    await expectTips(await open('link', { 'link.status': linkOff }), { 'tip-link-url': settingsTips.link.url });
  });

  it('Cloud Link, attached: workgroup, signed calls', async () => {
    const t = settingsTips.link;
    await expectTips(await open('link', { 'link.status': linkOn }), {
      'tip-link-group': t.group, 'tip-link-signing': t.signing,
    });
  });

  it('System', async () => {
    const t = settingsTips.system;
    expect(t.requestContract).toContain('on Windows the sandbox still sends Microsoft four diagnostic events about each run');
    expect(t.requestContract).not.toContain('no usage data');
    await expectTips(await open('system'), {
      'tip-system-sandbox-sdk': t.sandboxSdk, 'tip-system-request-contract': t.requestContract, 'tip-system-schema': t.schema,
    });
  });

  it('Health', async () => {
    await expectTips(await open('health'), { 'tip-health-run': settingsTips.health.run });
  });

  it("a click on an (i) inside a checkbox's label does not tick the box", async () => {
    const w = await open('scripts');
    await vi.waitFor(() => expect(w.find('[data-test=tip-scripts-tell-other-teams]').exists()).toBe(true));
    const box = w.get<HTMLInputElement>('[data-test=scripts-tell-other-teams]');
    expect(box.element.checked).toBe(true);
    await w.get('[data-test=tip-scripts-tell-other-teams]').trigger('click');
    expect(box.element.checked).toBe(true);
    expect(w.find('[data-test=tip-scripts-tell-other-teams-text]').exists()).toBe(true);
  });
});
