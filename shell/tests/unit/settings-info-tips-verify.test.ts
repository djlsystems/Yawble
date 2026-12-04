// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import SettingsView, { type SettingsTab } from '../../src/renderer/src/components/SettingsView.vue';
import GlobalPolicyDialog from '../../src/renderer/src/components/GlobalPolicyDialog.vue';
import { settingsTips } from '../../src/renderer/src/settingsTips';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The Settings (i) tips beyond settings-info-tips.test.ts: a click on an (i) inside a checkbox's label never ticks the
// box nor calls the core; Escape closes only the popover, not the dialog it is in; a click outside closes it, a click in
// it does not; the (i) in Guardrails and the Skills form sits in the label's title span; each aria-label names its label;
// Network's (i) buttons call nothing. A fake API only.

const claude: DetectedCli = {
  cliId: 'claude', found: true, launcherPath: '/bin/claude', executablePath: '/opt/claude/2.2.0', version: '2.2.0', installKind: 'native',
  readOnlyFolders: [], configFolders: [], problems: [], installHelp: '',
};
const linkOn = {
  state: 'online', url: 'https://cloud.example/', defaultUrl: 'https://cloud.example/', pairUrl: null, machineName: 'DESK', code: null, codeExpiresAt: null,
  instanceId: 'i-1', instanceName: 'DESK', org: 'Contoso', workgroup: 'Platform', allowHostTerminals: false, viewers: [], error: null, showCode: true,
};
const answers: Record<string, unknown> = {
  'updates.status': { state: 'upToDate', current: '1.0.0', latest: '1.0.0', auto: true, managed: false, canInstall: true, available: false, notesUrl: '', checkedAt: null },
  'ops.backups': [],
  'ops.keepDaily': { keepDaily: 7 },
  'agents.detect': [claude],
  'scripts.appSettings': { tellOtherTeams: true, runLimit: 4 },
  'network.certCheckHosts': { port: 80, methods: ['GET', 'POST'], hosts: [{ pattern: '*.digicert.com', authority: 'DigiCert', pathPrefix: '/pki/' }] },
  'skills.list': [],
  'policy.getGlobal': {
    app: { maxConcurrentAgents: 4, backend: 'sandbox' }, network: { allowHosts: [] },
    filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] },
    compute: { wallTimeoutSec: 3600, idleTimeoutSec: 600, memoryMb: null, cpuPercent: null, maxProcesses: null }, ui: { clipboard: 'none' },
  },
  'link.status': linkOn,
  'link.devices': { signing: 'warn', people: [], pending: [] },
};

function fakeApi() {
  const calls: string[] = [];
  const api = {
    call: async (method: string) => {
      calls.push(method);
      if (method in answers) return structuredClone(answers[method]);
      throw new Error(`not in this fake: ${method}`);
    },
    onEvent: () => () => {},
    getInfo: async () => ({ version: '1', platform: 'win', os: 'Windows', dotnet: '10', sandbox: { sdkVersion: '1', nativeVersion: '1', requestContract: 'v1', telemetryEnabled: false }, schema: [] }),
    getAvailableBackends: async () => [],
    openTerminal: async () => {},
    pickFolder: async () => null,
  } as unknown as YawbleApi;
  return { api, calls };
}

let wrapper: VueWrapper | null = null;
afterEach(() => { wrapper?.unmount(); wrapper = null; document.body.innerHTML = ''; });

async function open(tab: SettingsTab) {
  const f = fakeApi();
  wrapper = mount(SettingsView, { props: { api: f.api, tab, teams: [], landing: false }, attachTo: document.body });
  await flushPromises();
  return { w: wrapper, calls: f.calls };
}

const escape = () => window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));

describe("an (i) inside a checkbox's label", () => {
  for (const [tab, tip, box, setter] of [
    ['general', 'tip-general-updates-auto', 'updates-auto', 'updates.setAuto'],
    ['scripts', 'tip-scripts-tell-other-teams', 'scripts-tell-other-teams', 'scripts.setAppSettings'],
    ['link', 'tip-link-show-code', 'link-show-code', 'link.setShowCode'],
  ] as const) {
    it(`${tab}: a real click on the (i) opens it, leaves ${box} ticked and calls nothing; a click on the label's text does toggle (control)`, async () => {
      const { w, calls } = await open(tab);
      await vi.waitFor(() => expect(w.find(`[data-test=${tip}]`).exists()).toBe(true));
      const input = w.get<HTMLInputElement>(`[data-test=${box}]`).element;
      expect(input.checked).toBe(true);
      const before = calls.length;
      (w.get(`[data-test=${tip}]`).element as HTMLButtonElement).click();
      await flushPromises();
      expect(w.find(`[data-test=${tip}-text]`).exists()).toBe(true);
      expect(input.checked).toBe(true);
      expect(calls.slice(before)).not.toContain(setter);
      // A second click closes it; the box is still ticked.
      (w.get(`[data-test=${tip}]`).element as HTMLButtonElement).click();
      await flushPromises();
      expect(w.find(`[data-test=${tip}-text]`).exists()).toBe(false);
      expect(input.checked).toBe(true);
      expect(calls.slice(before)).not.toContain(setter);
      // Control: the label's own <b>/text does toggle the box in this DOM, so the check above means something.
      const label = input.closest('label')!;
      const text = label.querySelector('b') ?? label.querySelector('span')!;
      (text as HTMLElement).click();
      await flushPromises();
      // (the component may put the box back when the fake refuses the save; the call is what shows the label toggled it)
      expect(calls.slice(before), 'label activation works in this DOM').toContain(setter);
    });
  }
});

describe('Escape and outside clicks', () => {
  it('in a Guardrails dialog (a real Modal): Escape closes the popover only; the next Escape closes the dialog', async () => {
    const f = fakeApi();
    const onClose = vi.fn();
    wrapper = mount(GlobalPolicyDialog, { props: { api: f.api, onClose }, attachTo: document.body });
    await flushPromises();
    await vi.waitFor(() => expect(wrapper!.find('[data-test=tip-guardrails-heavy-work]').exists()).toBe(true));
    const btn = wrapper.get('[data-test=tip-guardrails-heavy-work]');
    await btn.trigger('click');
    expect(wrapper.find('[data-test=tip-guardrails-heavy-work-text]').exists()).toBe(true);
    expect(btn.attributes('aria-expanded')).toBe('true');
    escape();
    await flushPromises();
    expect(wrapper.find('[data-test=tip-guardrails-heavy-work-text]').exists()).toBe(false);
    expect(onClose).not.toHaveBeenCalled();
    expect(document.activeElement).toBe(btn.element);
    escape();
    await flushPromises();
    expect(onClose).toHaveBeenCalledTimes(1);
  });

  it('Settings page: Escape with a popover open closes it, Settings stays; a click in the popover keeps it, outside closes it', async () => {
    const { w } = await open('globalPolicy');
    await vi.waitFor(() => expect(w.find('[data-test=tip-guardrails-wall-timeout]').exists()).toBe(true));
    const btn = w.get('[data-test=tip-guardrails-wall-timeout]');
    await btn.trigger('click');
    escape();
    await flushPromises();
    expect(w.find('[data-test=tip-guardrails-wall-timeout-text]').exists()).toBe(false);
    expect(w.find('[data-test=settings]').exists()).toBe(true);
    await btn.trigger('click');
    const pop = w.get('[data-test=tip-guardrails-wall-timeout-text]');
    pop.element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(w.find('[data-test=tip-guardrails-wall-timeout-text]').exists()).toBe(true);
    w.get('h2.page-title').element.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    await flushPromises();
    expect(w.find('[data-test=tip-guardrails-wall-timeout-text]').exists()).toBe(false);
  });

  it('opening a second (i) and Escape: one press closes one popover each, newest first', async () => {
    const { w } = await open('globalPolicy');
    await vi.waitFor(() => expect(w.find('[data-test=tip-guardrails-idle-timeout]').exists()).toBe(true));
    await w.get('[data-test=tip-guardrails-idle-timeout]').trigger('click');
    await w.get('[data-test=tip-guardrails-denied]').trigger('click');
    escape(); await flushPromises();
    expect(w.find('[data-test=tip-guardrails-denied-text]').exists()).toBe(false);
    escape(); await flushPromises();
    expect(w.find('[data-test=tip-guardrails-idle-timeout-text]').exists()).toBe(false);
  });
});

describe('layout: the (i) is in the label title span', () => {
  it('Guardrails: every (i) in a .plabel is inside its first child .ptitle, before the hint', async () => {
    const { w } = await open('globalPolicy');
    await vi.waitFor(() => expect(w.findAll('.plabel .infotip-btn').length).toBe(11));
    for (const label of w.findAll('.plabel')) {
      const tip = label.find('.infotip-btn');
      if (!tip.exists()) continue;
      const title = label.element.firstElementChild as HTMLElement;
      expect(title.classList.contains('ptitle'), label.text()).toBe(true);
      expect(title.contains(tip.element)).toBe(true);
      expect(tip.attributes('aria-label')).toBe(`About ${title.textContent!.replace(/\bi$/, '').trim()}`);
    }
  });

  it('Skills form: the Name, Description and Instructions (i) are inside the label\'s first child .ltitle', async () => {
    const { w } = await open('skills');
    await vi.waitFor(() => expect(w.find('[data-test=skill-new]').exists()).toBe(true));
    await w.get('[data-test=skill-new]').trigger('click');
    for (const id of ['tip-skills-name', 'tip-skills-description', 'tip-skills-body']) {
      const btn = w.get(`[data-test=${id}]`).element;
      const label = btn.closest('label')!;
      expect(label.firstElementChild!.classList.contains('ltitle'), id).toBe(true);
      expect(label.firstElementChild!.contains(btn), id).toBe(true);
    }
    // Offered to: on the roles row, next to its text, not inside a role's checkbox label.
    expect(w.get('[data-test=tip-skills-roles]').element.closest('label')).toBeNull();
  });
});

describe('Network stays read-only with its (i)', () => {
  it('its only buttons are the two (i); opening and closing them calls nothing', async () => {
    const { w, calls } = await open('network');
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(true));
    const tab = w.get('[data-test=settings-network]');
    const buttons = tab.findAll('button');
    expect(buttons.map((b) => b.attributes('data-test')).sort()).toEqual(['tip-network-cert-checks', 'tip-network-hosts']);
    expect(tab.findAll('input, textarea, select, [contenteditable]')).toHaveLength(0);
    const before = calls.length;
    for (const b of buttons) { await b.trigger('click'); await b.trigger('click'); }
    expect(calls.length).toBe(before);
  });
});

describe('texts', () => {
  it('each text is plain: no markup, no internal names', () => {
    for (const [tab, tips] of Object.entries(settingsTips)) {
      for (const [key, text] of Object.entries(tips)) {
        expect(text, `${tab}.${key}`).not.toMatch(/<[a-z/]|\bB\d{3}\b|\bcard \d+/i);
        expect(text, `${tab}.${key}`).toMatch(/[.)]$/);
      }
    }
  });
});
