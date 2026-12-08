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

describe('Yawble Agent: installed and updated by the person, its model calls on the endpoint and key set here', () => {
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

  // credentials.status yawbleAgent as the core sends it: the endpoint's host and whether a key is saved, never the key.
  // An older core: no `cloud`, so no Yawble Cloud choice (the cloud side is in yawble-cloud-source.test.ts).
  const configured = { mode: 'ownKey', configured: true, endpointHost: 'my-resource.example.com', key: { connected: true } };
  const notConfigured = { mode: 'ownKey', configured: false, endpointHost: null, key: { connected: false } };
  const configuredLine = 'Configured with your own key: model calls go to my-resource.example.com through the app\'s gateway, which adds your key to each request there: agents never see it. Signing in to Yawble Cloud for agents is not available yet.';

  it('Found_NoUpdateButton_SaysHowThePersonUpdatesIt', () => {
    const w = tile({ detected: found({ status: 'signed-in', detail: configuredLine }), modelKey: configured });
    expect(w.find('[data-test=tile-update]').exists()).toBe(false);
    expect(w.find('[data-test=cli-guide-update]').text()).toBe("Yawble does not update Yawble Agent. To update it, run 'yawble-agent update' in your own terminal, or run its install command again.");
    expect(w.find('[data-test=cli-signin]').text()).toBe(configuredLine);
    expect(w.find('[data-test=cli-install-help]').exists()).toBe(false);
  });

  it('AnOlderCore_NoYawbleCloudChoice_NoLoginOrConfigFileAdvice_InTheTileOrTheTip', async () => {
    for (const modelKey of [configured, notConfigured, null]) {
      for (const detected of [found({ status: 'not-signed-in', detail: 'Not configured.' }), found(null), missing('yawble-agent', 'core help')]) {
        const w = tile({ detected, modelKey });
        expect(w.find('[data-test=cli-guide-signin]').exists()).toBe(false);
        expect(w.find('[data-test=yawble-cloud]').exists()).toBe(false);
        expect(w.find('[data-test=yawble-source-own]').exists()).toBe(false);
        expect(w.text()).not.toContain('Sign in to Yawble Cloud');
        expect(w.text()).not.toContain('yawble-agent login');
      }
    }
    const w = tile({ modelKey: notConfigured });
    await w.find('[data-test=tip-agents-yawble-model]').trigger('click');
    const tip = w.find('[data-test=tip-agents-yawble-model-text]').text();
    expect(tip).toContain('the calls use the endpoint and key you set here');
    expect(tip).toContain('the app\'s gateway, which adds your key');
    // What signing in to Yawble Cloud does: through the gateway to the model proxy, billed to the organization, no token in the agent.
    expect(tip).toContain("go through the app's gateway to Yawble Cloud's model proxy and are billed to your organization");
    expect(tip).toContain('The agent never sees the sign-in token');
    expect(tip).toContain('Settings → Cloud Link');
    for (const gone of ['not available yet', 'is coming', 'yawble-agent login', 'config.json', 'YAWBLE_AGENT_API_KEY', 'balance'])
      expect(tip).not.toContain(gone);
  });

  it('NotConfigured_SaysSo_InWarningStyle_OffersSet_NoRemove', () => {
    const w = tile({ detected: found({ status: 'not-signed-in', detail: 'Not configured: add your endpoint.' }), modelKey: notConfigured });
    const status = w.get('[data-test=yawble-model-status]');
    expect(status.text()).toBe('Model endpoint: not configured');
    expect(status.attributes('data-state')).toBe('not-configured');
    expect(status.classes()).toContain('warn');
    expect(w.get('[data-test=yawble-model-set]').text()).toBe('Set endpoint and key');
    expect(w.find('[data-test=yawble-model-remove]').exists()).toBe(false);
    // Not installed yet: the endpoint and key may be set before the install.
    expect(tile({ modelKey: notConfigured }).find('[data-test=yawble-model-set]').exists()).toBe(true);
  });

  it('Configured_ShowsTheHostOnly_ChangeAndRemove', async () => {
    const w = tile({ detected: found({ status: 'signed-in', detail: configuredLine }), modelKey: configured });
    const status = w.get('[data-test=yawble-model-status]');
    expect(status.attributes('data-state')).toBe('configured');
    expect(status.text()).toBe('Model endpoint: my-resource.example.com · key saved');
    expect(w.get('[data-test=yawble-model-host]').text()).toBe('my-resource.example.com');
    expect(w.get('[data-test=yawble-model-set]').text()).toBe('Change endpoint and key');
    await w.get('[data-test=yawble-model-set]').trigger('click');
    await w.get('[data-test=yawble-model-remove]').trigger('click');
    expect(w.emitted('setKey')).toHaveLength(1);
    expect(w.emitted('removeKey')).toHaveLength(1);
  });

  it('AKeyWithoutAUsableEndpoint_StillOffersRemove', () => {
    const w = tile({ modelKey: { ...notConfigured, key: { connected: true } } });
    expect(w.get('[data-test=yawble-model-status]').attributes('data-state')).toBe('not-configured');
    expect(w.find('[data-test=yawble-model-remove]').exists()).toBe(true);
  });

  it('Loading_UnknownFromAnOlderCore_Removing_AndACloudViewerWithoutCredentials', () => {
    expect(tile({ modelKey: null, modelKeyLoading: true }).get('[data-test=yawble-model-status]').attributes('data-state')).toBe('loading');
    const unknown = tile({ modelKey: null });
    expect(unknown.get('[data-test=yawble-model-status]').attributes('data-state')).toBe('unknown');
    expect(unknown.get('[data-test=yawble-model-set]').attributes('disabled')).toBeUndefined();
    const removing = tile({ modelKey: configured, removingKey: true });
    expect(removing.get('[data-test=yawble-model-remove]').attributes('aria-busy')).toBe('true');
    expect(removing.get('[data-test=yawble-model-remove]').text()).toContain('Removing…');
    expect(removing.get('[data-test=yawble-model-set]').attributes('disabled')).toBeDefined();
    const cloud = tile({ modelKey: configured, remote: true, mayCredentials: false });
    expect(cloud.get('[data-test=yawble-model-set]').attributes('disabled')).toBeDefined();
    expect(cloud.get('[data-test=yawble-model-remove]').attributes('disabled')).toBeDefined();
  });

  it('ACustomAgentOnYawbleAgent_KeepsTheCoreLine_AndNoGuide', () => {
    const w = tile({ custom: true, title: 'Mine', baseTitle: 'Yawble Agent', modelKey: configured });
    expect(w.find('[data-test=cli-install-help]').text()).toBe('Yawble Agent is not installed: core help');
    expect(w.find('[data-test=yawble-model]').exists()).toBe(false);
  });

  it('OtherClisKeepTheirUpdateButtonAndCoreHelp', () => {
    const codex = mount(AgentTile, { props: props('codex', 'npm i -g @openai/codex', { platform: 'win32', detected: { ...missing('codex', ''), found: true, signIn: null }, modelKey: configured }) });
    expect(codex.find('[data-test=tile-update]').exists()).toBe(true);
    expect(codex.find('[data-test=cli-guide-update]').exists()).toBe(false);
    expect(codex.find('[data-test=yawble-model]').exists()).toBe(false);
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
