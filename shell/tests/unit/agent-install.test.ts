// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AgentTile from '../../src/renderer/src/components/AgentTile.vue';
import { linkParts } from '../../src/renderer/src/links';
import { dateTime } from '../../src/renderer/src/time';

// A made-up detection only: nothing is installed or run.
const missing = (cliId: string, installHelp: string) => ({ cliId, found: false, launcherPath: null, executablePath: null, version: null, installKind: 'unknown', readOnlyFolders: [], configFolders: [], problems: [], installHelp, signIn: null });
const props = (cliId: string, help: string, extra: Record<string, unknown> = {}) => ({ title: cliId, cliId, custom: false, baseTitle: cliId, detected: missing(cliId, help) as any, version: null, defaultModel: '', remote: false, loading: false, running: null, starting: null, updating: false, ...extra });

describe('installing an agent CLI', () => {
  it('OffersInstallForAMissingCliWithACommand_NeverUpdate', async () => {
    const w = mount(AgentTile, { props: props('codex', 'Install it. Official page: https://example.com/codex') });
    expect(w.find('[data-test=tile-update]').exists()).toBe(false);
    await w.find('[data-test=tile-install-btn]').trigger('click');
    expect(w.emitted('install')).toHaveLength(1);
  });

  it('OffersNoInstallForGrok_ItsDefaultSignInCannotBeUsedYet_OnlyTheCoresHelp', () => {
    const w = mount(AgentTile, { props: props('grok', 'Install it. Official page: https://x.ai/cli') });
    expect(w.find('[data-test=tile-install-btn]').exists()).toBe(false);
    expect(w.get('[data-test=cli-install-help]').text()).toBe('Install it. Official page: https://x.ai/cli');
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

  it('AnotherClisBusyInstallAndUpdate_SayOpening', () => {
    expect(mount(AgentTile, { props: props('claude', 'x', { updating: true }) }).get('[data-test=tile-install-btn]').text()).toContain('Opening…');
    const codex = mount(AgentTile, { props: props('codex', 'x', { updating: true, detected: { ...missing('codex', ''), found: true } }) });
    expect(codex.get('[data-test=tile-update]').text()).toContain('Opening…');
    expect(codex.get('[data-test=tile-update]').attributes('title')).toBeUndefined();
  });
});

describe('Yawble Agent: installed and updated by the app, its model calls on Yawble Cloud only', () => {
  const found = (signIn: { status: string; detail: string | null } | null) => ({ ...missing('yawble-agent', 'core help'), found: true, executablePath: 'C:/y/yawble-agent.exe', launcherPath: 'C:/y/yawble-agent.exe', version: '2026.12.01.1', installKind: 'other', signIn });
  const tile = (extra: Record<string, unknown> = {}) => mount(AgentTile, { props: props('yawble-agent', 'Run irm https://cloud.yawble.ai/agent/install.ps1 | iex', { title: 'Yawble Agent', ...extra }) });
  const signedIn = { mode: 'yawbleCloud', cloud: { state: 'ready', siteHost: 'cloud.yawble.ai', orgName: 'Acme' } };

  it('NotFound_OffersInstall_SaysTheAppDownloadsIt_NoScriptToRun', async () => {
    for (const platform of ['win32', 'linux', 'darwin', null]) {
      const w = tile({ platform });
      const install = w.get('[data-test=tile-install-btn]');
      expect(install.text()).toBe('Install');
      expect(install.attributes('title')).toBe('Downloads it from Yawble Cloud, checks it and installs it');
      expect(w.find('[data-test=tile-update]').exists()).toBe(false);
      const help = w.get('[data-test=cli-install-help]');
      expect(help.text()).toBe('Not installed. Install downloads it from Yawble Cloud, checks it and puts it in place on this computer.');
      expect(help.find('a').exists()).toBe(false);
      for (const gone of ['irm ', 'iex', 'curl ', 'install.sh', 'install.ps1', 'PowerShell', 'core help'])
        expect(w.text()).not.toContain(gone);
      expect(w.find('[data-test=cli-install-step]').exists()).toBe(false);
      await install.trigger('click');
      expect(w.emitted('install')).toHaveLength(1);
    }
  });

  it('Installing_AndUpdating_SayWhatTheyDo_WhileTheCoreWorks', () => {
    const installing = tile({ updating: true }).get('[data-test=tile-install-btn]');
    expect(installing.text()).toContain('Installing…');
    expect(installing.attributes('aria-busy')).toBe('true');
    expect(installing.attributes('disabled')).toBeDefined();
    const updating = tile({ updating: true, detected: found(null) }).get('[data-test=tile-update]');
    expect(updating.text()).toContain('Updating…');
    expect(updating.attributes('disabled')).toBeDefined();
  });

  it('Found_OffersUpdate_NoOwnUpdateAdvice', async () => {
    const w = tile({ detected: found({ status: 'signed-in', detail: 'yawble-agent has its access from Yawble Cloud.' }), modelSource: signedIn });
    const update = w.get('[data-test=tile-update]');
    expect(update.text()).toBe('Update');
    expect(update.attributes('title')).toBe('Downloads the newest release from Yawble Cloud when it is newer than this one');
    await update.trigger('click');
    expect(w.emitted('update')).toHaveLength(1);
    expect(w.find('[data-test=cli-guide-update]').exists()).toBe(false);
    expect(w.text()).not.toContain("'yawble-agent update'");
    expect(w.find('[data-test=cli-install-help]').exists()).toBe(false);
    expect(tile({ detected: found(null), remote: true, mayInstall: false }).get('[data-test=tile-update]').attributes('disabled')).toBeDefined();
  });

  it('NoOwnEndpointOrKeyControls_InAnyState', () => {
    const sources = [signedIn, { mode: 'yawbleCloud', cloud: { state: 'off' } }, { mode: 'yawbleCloud', cloud: { state: 'notLinked' } }, null];
    for (const modelSource of sources) {
      for (const detected of [found(null), missing('yawble-agent', 'x')]) {
        const w = tile({ detected, modelSource });
        for (const gone of ['yawble-model-set', 'yawble-model-remove', 'yawble-model-host', 'yawble-source-own', 'yawble-source-cloud'])
          expect(w.find(`[data-test=${gone}]`).exists(), gone).toBe(false);
        expect(w.find('input[type=radio]').exists()).toBe(false);
        for (const gone of ['endpoint', 'Endpoint', 'key saved', 'Your own'])
          expect(w.text()).not.toContain(gone);
      }
    }
  });

  it('TheTip_SaysYawbleCloudOnly', async () => {
    const w = tile({ modelSource: signedIn });
    await w.find('[data-test=tip-agents-yawble-model]').trigger('click');
    const tip = w.find('[data-test=tip-agents-yawble-model-text]').text();
    expect(tip).toContain("Yawble Agent's model calls go to Yawble Cloud");
    expect(tip).toContain("go through the app's gateway to Yawble Cloud's model proxy and are billed to the computer's organization");
    expect(tip).toContain('The agent never sees the access token');
    expect(tip).toContain('there is no separate sign-in');
    expect(tip).toContain('when the organization turns yawble-agent off');
    expect(tip).not.toMatch(/sign in|sign out|approve/i);
    expect(tip).toContain('Settings → Cloud Link');
    for (const gone of ['own endpoint', 'endpoint and key', 'Azure', 'base URL', 'not available yet', 'yawble-agent login', 'config.json', 'YAWBLE_AGENT_API_KEY'])
      expect(tip).not.toContain(gone);
  });

  it('Loading_ThenAnOlderCoreOrAFailedRead_ShowsTheLabelOnly', () => {
    const loading = tile({ modelSource: null, modelSourceLoading: true });
    expect(loading.get('[data-test=yawble-model]').attributes('data-state')).toBe('loading');
    expect(loading.get('[data-test=yawble-cloud-status]').text()).toBe('…');
    const unknown = tile({ modelSource: null });
    expect(unknown.get('[data-test=yawble-model]').attributes('data-state')).toBe('unknown');
    expect(unknown.get('[data-test=yawble-model] .choice').text()).toBe('Yawble Cloud');
    expect(unknown.find('[data-test=yawble-cloud-status]').exists()).toBe(false);
    expect(unknown.find('[data-test=yawble-model] button:not(.infotip-btn)').exists()).toBe(false);
  });

  it('ACustomAgentOnYawbleAgent_KeepsTheCoreLine_NoInstall_NoCloudLine', () => {
    const w = tile({ custom: true, title: 'Mine', baseTitle: 'Yawble Agent', modelSource: signedIn });
    expect(w.find('[data-test=cli-install-help]').text()).toContain('Yawble Agent is not installed: ');
    expect(w.find('[data-test=tile-install-btn]').exists()).toBe(false);
    expect(w.find('[data-test=yawble-model]').exists()).toBe(false);
  });

  it('OtherClisKeepTheirUpdateButtonAndCoreHelp_NoCloudLine', () => {
    const codex = mount(AgentTile, { props: props('codex', 'npm i -g @openai/codex', { platform: 'win32', detected: { ...missing('codex', ''), found: true, signIn: null }, modelSource: signedIn }) });
    expect(codex.find('[data-test=tile-update]').exists()).toBe(true);
    expect(codex.find('[data-test=yawble-model]').exists()).toBe(false);
    const claude = mount(AgentTile, { props: props('claude', 'curl -fsSL https://claude.ai/install.sh | bash') });
    expect(claude.get('[data-test=cli-install-help]').text()).toBe('curl -fsSL https://claude.ai/install.sh | bash');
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

describe('the tile sign-in line', () => {
  it('ShowsTheGrokRefusalInstantFormattedByTimeTs', () => {
    const refusedAt = '2026-11-22T15:00:00Z';
    const detected = { ...missing('grok', 'x'), found: true, signIn: { status: 'not-signed-in', detail: "Not signed in: run `grok` in your own terminal and sign in. The app's last Grok request was refused: xAI said no.", refusedAt } };
    const line = mount(AgentTile, { props: props('grok', 'x', { detected }) }).get('[data-test=cli-signin]').text();
    expect(line).toContain(`The app's last Grok request (${dateTime(refusedAt)}) was refused: xAI said no.`);
    const none = mount(AgentTile, { props: props('grok', 'x', { detected: { ...detected, signIn: { ...detected.signIn, refusedAt: null } } }) }).get('[data-test=cli-signin]').text();
    expect(none).toContain("The app's last Grok request was refused: xAI said no.");
  });
});
