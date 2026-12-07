// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AgentTile from '../../src/renderer/src/components/AgentTile.vue';
import { linkParts } from '../../src/renderer/src/links';

// A made-up detection only: nothing is installed or run.
const missing = (cliId: string, installHelp: string) => ({ cliId, found: false, launcherPath: null, executablePath: null, version: null, installKind: 'unknown', readOnlyFolders: [], configFolders: [], problems: [], installHelp, signIn: null });
const props = (cliId: string, help: string, extra: Record<string, unknown> = {}) => ({ title: cliId, cliId, custom: false, baseTitle: cliId, detected: missing(cliId, help) as any, version: null, defaultModel: '', remote: false, loading: false, running: null, starting: null, updating: false, ...extra });

describe('installing an agent CLI', () => {
  it('OffersInstallForAMissingCliWithACommand_NeverUpdate', async () => {
    const w = mount(AgentTile, { props: props('grok', 'Install it. Official page: https://x.ai/cli') });
    expect(w.find('[data-test=tile-update]').exists()).toBe(false);
    await w.find('[data-test=tile-install-btn]').trigger('click');
    expect(w.emitted('install')).toHaveLength(1);
  });

  it('OffersNoInstallWhereTheMakerHasNoCommand_AndACloudViewerWithoutInstallsSeesItDisabled', () => {
    expect(mount(AgentTile, { props: props('antigravity', 'From https://antigravity.google, then sign in.') }).find('[data-test=tile-install-btn]').exists()).toBe(false);
    const cloud = mount(AgentTile, { props: props('claude', 'x', { remote: true, mayInstall: false }) }).find('[data-test=tile-install-btn]');
    expect(cloud.attributes('disabled')).toBeDefined();
    expect(mount(AgentTile, { props: props('claude', 'x', { remote: true, mayInstall: true }) }).find('[data-test=tile-install-btn]').attributes('disabled')).toBeUndefined();
  });

  it('MakesTheHintsAddressesLinks', () => {
    const w = mount(AgentTile, { props: props('antigravity', "Install it from https://antigravity.google, then sign in by running 'agy'.") });
    const a = w.find('[data-test=cli-install-help] a');
    expect(a.attributes('href')).toBe('https://antigravity.google');
    expect(a.attributes('target')).toBe('_blank');
    expect(w.find('[data-test=cli-install-help]').text()).toBe("Install it from https://antigravity.google, then sign in by running 'agy'.");
  });
});

describe('Yawble Agent: installed and updated by the person, signed in to Yawble Cloud', () => {
  const found = (signIn: { status: string; detail: string | null } | null) => ({ ...missing('yawble-agent', 'core help'), found: true, executablePath: 'C:/y/yawble-agent.exe', launcherPath: 'C:/y/yawble-agent.exe', version: '2026.12.01.1', installKind: 'other', signIn });
  const tile = (extra: Record<string, unknown> = {}) => mount(AgentTile, { props: props('yawble-agent', 'core help', { title: 'Yawble Agent', ...extra }) });

  it('NotFound_ShowsThisSystemsOwnInstallCommand_NoInstallButton_NoLink', () => {
    const win = tile({ platform: 'win32' });
    expect(win.find('[data-test=tile-install-btn]').exists()).toBe(false);
    expect(win.find('[data-test=tile-update]').exists()).toBe(false);
    const steps = win.findAll('[data-test=cli-install-step]');
    expect(steps.map((s) => s.attributes('data-os'))).toEqual(['Windows']);
    expect(steps[0].find('code').text()).toBe('irm https://cloud.yawble.ai/agent/install.ps1 | iex');
    expect(steps[0].text()).toContain('PowerShell');
    expect(win.find('[data-test=cli-install-help] a').exists()).toBe(false);
    expect(win.find('[data-test=cli-install-help]').text()).not.toContain('core help');
    expect(tile({ platform: 'linux' }).find('[data-test=cli-install-step] code').text()).toBe('curl -fsSL https://cloud.yawble.ai/agent/install.sh | sh');
    const mac = tile({ platform: 'darwin' }).find('[data-test=cli-install-step]');
    expect(mac.attributes('data-os')).toBe('macOS');
    expect(mac.text()).toContain('Apple silicon');
  });

  it('NotFound_OnAnUnknownSystem_ShowsAllThree', () => {
    for (const platform of [null, undefined, 'freebsd']) {
      expect(tile({ platform }).findAll('[data-test=cli-install-step]').map((s) => s.attributes('data-os'))).toEqual(['Windows', 'Linux', 'macOS']);
    }
  });

  it('Found_NoUpdateButton_SaysHowThePersonUpdatesIt', () => {
    const w = tile({ detected: found({ status: 'signed-in', detail: 'Signed in to Yawble Cloud as someone@example.com' }) });
    expect(w.find('[data-test=tile-update]').exists()).toBe(false);
    expect(w.find('[data-test=cli-guide-update]').text()).toBe("Yawble does not update Yawble Agent. To update it, run 'yawble-agent update' in your own terminal, or run its install command again.");
    expect(w.find('[data-test=cli-signin]').text()).toBe('Signed in to Yawble Cloud as someone@example.com');
    expect(w.find('[data-test=cli-guide-signin]').exists()).toBe(false);
    expect(w.find('[data-test=cli-install-help]').exists()).toBe(false);
  });

  it('NotSignedIn_ShowsTheCoresStatusAndHowToSignIn_WithBillingAndOwnKeyInTheTip', async () => {
    const w = tile({ detected: found({ status: 'not-signed-in', detail: 'Not signed in to Yawble Cloud.' }) });
    expect(w.find('[data-test=cli-signin]').text()).toBe('Not signed in to Yawble Cloud.');
    const hint = w.find('[data-test=cli-guide-signin]');
    expect(hint.text()).toContain('Sign in to Yawble Cloud: run yawble-agent login in your own terminal.');
    await w.find('[data-test=tip-agents-yawble-signin]').trigger('click');
    const tip = w.find('[data-test=tip-agents-yawble-signin-text]').text();
    expect(tip).toContain('billed to your Yawble Cloud organization');
    expect(tip).toContain('your own Azure AI Foundry key');
    // Not installed: how to install, then how to sign in.
    expect(tile().find('[data-test=cli-guide-signin]').exists()).toBe(true);
    expect(tile().find('[data-test=cli-guide-update]').exists()).toBe(false);
  });

  it('ACustomAgentOnYawbleAgent_KeepsTheCoreLine_AndNoGuide', () => {
    const w = tile({ custom: true, title: 'Mine', baseTitle: 'Yawble Agent' });
    expect(w.find('[data-test=cli-install-help]').text()).toBe('Yawble Agent is not installed: core help');
    expect(w.find('[data-test=cli-guide-signin]').exists()).toBe(false);
  });

  it('OtherClisKeepTheirUpdateButtonAndCoreHelp', () => {
    const codex = mount(AgentTile, { props: props('codex', 'npm i -g @openai/codex', { platform: 'win32', detected: { ...missing('codex', ''), found: true, signIn: null } }) });
    expect(codex.find('[data-test=tile-update]').exists()).toBe(true);
    expect(codex.find('[data-test=cli-guide-update]').exists()).toBe(false);
    expect(codex.find('[data-test=cli-guide-signin]').exists()).toBe(false);
  });
});

describe('linkParts', () => {
  it('SplitsTextAroundAddresses_LeavingClosingPunctuation', () => {
    expect(linkParts('See https://a.example/x. Or (https://b.example/y) now')).toEqual([
      { text: 'See ' }, { text: 'https://a.example/x', href: 'https://a.example/x' }, { text: '. Or (' },
      { text: 'https://b.example/y', href: 'https://b.example/y' }, { text: ') now' },
    ]);
    expect(linkParts('no address')).toEqual([{ text: 'no address' }]);
  });
});
