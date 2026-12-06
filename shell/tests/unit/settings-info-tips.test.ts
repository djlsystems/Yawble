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
  instanceId: null, instanceName: null, org: null, workgroup: null, allowHostTerminals: false, viewers: [], error: null,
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
    compute: { wallTimeoutSec: 3600, idleTimeoutSec: 600, memoryMb: null, cpuPercent: null, maxProcesses: null }, ui: { clipboard: 'none' },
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
  it('General', async () => {
    const t = settingsTips.general;
    await expectTips(await open('general'), { 'tip-general-updates-auto': t.updatesAuto, 'tip-general-keep-daily': t.keepDaily });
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
    await expectTips(await open('teams'), {
      'tip-teams-default-agents': t.defaultAgents, 'tip-teams-hire-list': t.hireList, 'tip-teams-country': t.country, 'tip-teams-roles': t.roles,
    });
  });

  it('Scripts', async () => {
    const t = settingsTips.scripts;
    await expectTips(await open('scripts'), { 'tip-scripts-tell-other-teams': t.tellOtherTeams, 'tip-scripts-run-limit': t.runLimit });
  });

  it('Network', async () => {
    const t = settingsTips.network;
    await expectTips(await open('network'), { 'tip-network-cert-checks': t.certChecks, 'tip-network-hosts': t.hosts });
  });

  it('Skills: the new-skill form', async () => {
    const w = await open('skills');
    await vi.waitFor(() => expect(w.find('[data-test=skill-new]').exists()).toBe(true));
    await w.get('[data-test=skill-new]').trigger('click');
    const t = settingsTips.skills;
    await expectTips(w, { 'tip-skills-name': t.name, 'tip-skills-description': t.description, 'tip-skills-roles': t.roles, 'tip-skills-body': t.body });
  });

  it('Guardrails', async () => {
    const t = settingsTips.guardrails;
    await expectTips(await open('globalPolicy'), {
      'tip-guardrails-max-concurrent': t.maxConcurrent, 'tip-guardrails-heavy-work': t.heavyWork, 'tip-guardrails-wall-timeout': t.wallTimeout,
      'tip-guardrails-idle-timeout': t.idleTimeout, 'tip-guardrails-allow-hosts': t.allowHosts, 'tip-guardrails-grantable-roots': t.grantableRoots,
      'tip-guardrails-readonly': t.readonly, 'tip-guardrails-readwrite': t.readwrite, 'tip-guardrails-denied': t.denied,
      'tip-guardrails-clipboard': t.clipboard, 'tip-guardrails-backend': t.backend, 'tip-guardrails-check': t.guardrailCheck,
    });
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

  it('Cloud Link, attached: group, code, what is allowed, signed calls', async () => {
    const t = settingsTips.link;
    await expectTips(await open('link', { 'link.status': linkOn }), {
      'tip-link-group': t.group, 'tip-link-show-code': t.showCode, 'tip-link-allows': t.allows, 'tip-link-signing': t.signing,
    });
  });

  it('System', async () => {
    const t = settingsTips.system;
    await expectTips(await open('system'), {
      'tip-system-sandbox-sdk': t.sandboxSdk, 'tip-system-request-contract': t.requestContract, 'tip-system-schema': t.schema, 'tip-system-backends': t.backends,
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
