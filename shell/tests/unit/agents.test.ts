// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import { agentAvailability } from '../../src/renderer/src/agentClis';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { isUiMethod } from '../../src/shared/methods';
import { terminalPane } from '../../src/renderer/src/terminalPane';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { dateTime } from '../../src/renderer/src/time';
import { COMMAND, CURSOR_ONLY, legacy, NOTE, notSignedIn, offered, olderCore, REASONS, REFUSED, signedIn, signInApi } from './grok-signin-fixtures';

// Settings > Agents, the detection side, against a scripted core (a fake API: no core, no CLI, no network port): a
// live agents.detect on open, one tile per CLI, install help only when not found, and Test opening the CLI in the sandbox
// terminal pane. The agentProfiles side is in agent-settings.test.ts.
function fakeApi(answers: Record<string, (params: any) => unknown>, remote = false) {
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
    ...(remote ? { remote: true } : {}),
  } as YawbleApi;
  return { api, calls };
}

const claude: DetectedCli = {
  cliId: 'claude', found: true, launcherPath: '/home/u/.local/bin/claude', executablePath: '/home/u/.local/share/claude/versions/2.1.318',
  version: '2.1.318', installKind: 'native', readOnlyFolders: ['/home/u/.local/share/claude/versions'],
  configFolders: ['/home/u/.claude', '/home/u/.claude.json'], problems: [], installHelp: 'curl -fsSL https://claude.ai/install.sh | bash',
};
const grokMissing: DetectedCli = {
  cliId: 'grok', found: false, launcherPath: null, executablePath: null, version: null, installKind: 'other', readOnlyFolders: [],
  configFolders: ['/home/u/.grok'], problems: [], installHelp: 'Install xAI\'s Grok Build CLI: curl -fsSL https://x.ai/cli/install.sh | bash',
};

// The agents side of the scripted core, with nothing custom: enough for the tiles to load quietly.
const quiet = {
  'agentProfiles.list': () => [],
};

describe('agents screen: detection', () => {
  it('detects live on open and shows found / not found, path, version, kind and problems in each tile', async () => {
    const { api, calls } = fakeApi({
      ...quiet,
      'agents.detect': () => [{ ...claude, problems: ['Found at /home/u/.local/bin/claude, but its folder is not on your PATH.'] }, grokMissing],
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();

    expect(calls.map((c) => c.method).filter((m) => m === 'agents.detect')).toEqual(['agents.detect']);
    const c = w.get('[data-test=agent-cli-claude]');
    expect(c.get('[data-test=cli-found]').text()).toBe('Found');
    expect(c.get('[data-test=cli-path]').text()).toBe('/home/u/.local/share/claude/versions/2.1.318');
    expect(c.get('[data-test=cli-version]').text()).toBe('2.1.318');
    expect(c.get('[data-test=cli-kind]').text()).toBe('official installer');
    expect(c.get('[data-test=cli-problems]').text()).toContain('not on your PATH');
    expect(c.find('[data-test=cli-install-help]').exists()).toBe(false);
    expect(c.find('[data-test=test-claude]').exists()).toBe(true);

    // Not found: only the install instructions, no Test.
    const g = w.get('[data-test=agent-cli-grok]');
    expect(g.get('[data-test=cli-found]').text()).toBe('Not found');
    expect(g.get('[data-test=cli-install-help]').text()).toContain('https://x.ai/cli/install.sh');
    expect(g.find('[data-test=test-grok]').exists()).toBe(false);
    expect(g.find('[data-test=cli-path]').exists()).toBe(false);
  });

  it('both Grok tiles say which Grok CLI is installed, and the agent that cannot run it says why', async () => {
    const wrong = "The Grok CLI on this computer is 2.0.9, the unified CLI (grok 2.x). The 'Grok' agent needs Grok 1.0.x. The 'Grok (unified)' agent is the agent for Grok 2.x and works only if this computer already has a Grok (xAI) sign-in.";
    const installed = { found: true, launcherPath: 'C:\\Users\\u\\.grok\\bin\\grok.exe', executablePath: 'C:\\Users\\u\\.grok\\bin\\grok.exe', version: '2.0.9',
      installKind: 'native' as const, readOnlyFolders: ['C:\\Users\\u\\.grok\\bin'], configFolders: ['C:\\Users\\u\\.grok'], installHelp: '', variant: 'unified' };
    const { api } = fakeApi({
      ...quiet,
      'agents.detect': () => [
        { ...installed, cliId: 'grok', problems: [wrong], wrongAgent: wrong },
        { ...installed, cliId: 'grok-unified', problems: [], wrongAgent: null },
        claude,
      ],
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();

    const unified = w.get('[data-test=agent-cli-grok-unified]');
    expect(unified.get('h3').text()).toBe('Grok (unified)');
    expect(unified.get('[data-test=cli-version]').text()).toBe('2.0.9');
    expect(unified.get('[data-test=cli-variant]').text()).toBe('the unified Grok CLI (2.x)');
    expect(unified.find('[data-test=cli-problems]').exists()).toBe(false);

    const legacy = w.get('[data-test=agent-cli-grok]');
    expect(legacy.get('[data-test=cli-variant]').text()).toBe('the unified Grok CLI (2.x)');
    expect(legacy.get('[data-test=cli-problems]').text()).toContain("The 'Grok (unified)' agent is the agent for Grok 2.x");
    expect(legacy.get('[data-test=cli-found]').text()).toBe('Needs Grok 1.0.x');
    expect(legacy.find('[data-test=test-grok]').exists()).toBe(false);
    expect(unified.get('[data-test=cli-found]').text()).toBe('Found');
    expect(unified.find('[data-test=test-grok-unified]').exists()).toBe(true);

    // A CLI with one build (and an older core) shows no variant.
    expect(w.get('[data-test=agent-cli-claude]').find('[data-test=cli-variant]').exists()).toBe(false);
  });

  it('with only grok 1.0.100 installed, Grok (unified) says it needs Grok 2.x and has no Test or Terminal; Grok Build (xAI) is Found with Test', async () => {
    const wrong = "grok 1.0.100 is installed; Grok (unified) needs Grok 2.x. Set the team or member to the 'Grok' agent, which runs 1.0.x.";
    const installed = { found: true, launcherPath: 'C:\\Users\\u\\.grok\\bin\\grok.exe', executablePath: 'C:\\Users\\u\\.grok\\bin\\grok.exe', version: '1.0.100',
      installKind: 'native' as const, readOnlyFolders: ['C:\\Users\\u\\.grok\\bin'], configFolders: ['C:\\Users\\u\\.grok'], installHelp: '', variant: 'legacy',
      signIn: { status: 'signed-in', detail: 'Signed in to Grok.', files: [] } };
    const { api } = fakeApi({
      ...quiet,
      'agents.detect': () => [
        { ...installed, cliId: 'grok', problems: [], wrongAgent: null },
        { ...installed, cliId: 'grok-unified', problems: [wrong], wrongAgent: wrong },
      ],
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();

    const unified = w.get('[data-test=agent-cli-grok-unified]');
    const chip = unified.get('[data-test=cli-found]');
    expect(chip.text()).toBe('Needs Grok 2.x');
    expect(chip.classes()).toContain('missing');
    expect(unified.find('[data-test=test-grok-unified]').exists()).toBe(false);
    expect(unified.find('[data-test=terminal-grok-unified]').exists()).toBe(false);
    expect(unified.get('[data-test=cli-problems]').text()).toContain('grok 1.0.100 is installed; Grok (unified) needs Grok 2.x');
    expect(unified.get('[data-test=cli-version]').text()).toBe('1.0.100');
    expect(unified.find('[data-test=cli-install-help]').exists()).toBe(false);

    const legacy = w.get('[data-test=agent-cli-grok]');
    expect(legacy.get('[data-test=cli-found]').text()).toBe('Found');
    expect(legacy.get('[data-test=cli-found]').classes()).toContain('ok');
    expect(legacy.find('[data-test=test-grok]').exists()).toBe(true);
    expect(legacy.find('[data-test=terminal-grok]').exists()).toBe(true);
  });

  it('with only Grok 2.x installed, the Grok Build (xAI) tile needs Grok 1.0.x and shows the core\'s sentence once, listed as a problem or not', async () => {
    const why = 'Grok 2.0.9 is installed. Grok Build (xAI) needs Grok 1.0.x: install it with xAI\'s installer.';
    for (const problems of [[why], []]) {
      const { api } = fakeApi({ ...quiet, 'agents.detect': () => [{ ...claude, cliId: 'grok', version: '2.0.9', variant: 'unified', wrongAgent: why, problems }] });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      expect(w.findAll('[data-test^=agent-cli-]')).toHaveLength(1);
      const tile = w.get('[data-test=agent-cli-grok]');
      expect(tile.get('h3').text()).toBe('Grok Build (xAI)');
      expect(tile.get('[data-test=cli-found]').text()).toBe('Needs Grok 1.0.x');
      expect(tile.findAll('[data-test=cli-problems] li').map((l) => l.text())).toEqual([why]);
      expect(tile.find('[data-test=test-grok]').exists()).toBe(false);
      expect(tile.find('[data-test=terminal-grok]').exists()).toBe(false);
      w.unmount();
    }
  });

  describe('an older core that still lists Grok (unified), on Windows (notOnThisSystem)', () => {
    const WHY = "Grok 2.x cannot run in the Windows sandbox yet, so Grok (unified) does not work on Windows. A computer with Grok 1.0.x uses the 'Grok Build (xAI)' agent.";
    const mine = { id: 5, name: 'My Grok', baseCli: 'grok-unified', custom: true, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };
    // What the core answers there: found, the reason is wrongAgent and in problems too; not found, it is the install help.
    const refusedFound = offered({}, { installHelp: WHY, wrongAgent: WHY, problems: ['its folder is not on your PATH', WHY], notOnThisSystem: true });
    const refusedMissing: DetectedCli = { ...grokMissing, cliId: 'grok-unified', installHelp: WHY, wrongAgent: null, notOnThisSystem: true };
    const times = (text: string, part: string) => text.split(part).length - 1;

    for (const [what, cli] of [['found', refusedFound], ['found and signed in', { ...signedIn(), ...refusedFound, signIn: signedIn().signIn }], ['not found', refusedMissing]] as const) {
      it(`${what}: no word about Windows of the app's own, the core's reason once and nothing to start or sign in to, also on an agent based on it`, async () => {
        const { api } = fakeApi({ 'agentProfiles.list': () => [mine], 'agents.detect': () => [cli] });
        const w = mount(AgentsDialog, { props: { api } });
        await flushPromises();
        expect(w.get('[data-test=agent-cli-grok-unified] [data-test=cli-found]').text()).toBe(cli.found ? 'Needs Grok 2.x' : 'Not found');
        for (const tile of [w.get('[data-test=agent-cli-grok-unified]'), w.get('[data-test="agent-custom-My Grok"]')]) {
          expect(tile.text()).not.toContain('Not on Windows yet');
          expect(times(tile.text(), WHY)).toBe(1);
          for (const id of ['test-grok-unified', 'terminal-grok-unified', 'tile-install-btn', 'cli-signin-action', 'cli-signin-btn'])
            expect(tile.find(`[data-test=${id}]`).exists(), id).toBe(false);
          for (const id of ['tile-cmd', 'tile-model', 'tile-duplicate']) expect(tile.find(`[data-test=${id}]`).exists(), id).toBe(true);
          expect(tile.findAll('[data-test=cli-problems] li').map((l) => l.text())).toEqual(cli.found ? ['its folder is not on your PATH', WHY] : []);
        }
        expect(w.get('[data-test="agent-custom-My Grok"] [data-test=tile-chip]').text()).toBe('My agent · based on Grok (unified)');
        w.unmount();
      });
    }

    it('false, or a core without the field: the tile is as before', async () => {
      const wrong = 'grok 1.0.100 is installed; Grok (unified) needs Grok 2.x.';
      for (const flag of [{}, { notOnThisSystem: false }]) {
        const show = async (cli: DetectedCli) => {
          const { api } = fakeApi({ 'agentProfiles.list': () => [mine], 'agents.detect': () => [{ ...cli, ...flag }] });
          const w = mount(AgentsDialog, { props: { api } });
          await flushPromises();
          return { tile: w.get('[data-test=agent-cli-grok-unified]'), custom: w.get('[data-test="agent-custom-My Grok"]') };
        };
        const found = await show(offered());
        expect(found.tile.get('[data-test=cli-found]').text()).toBe('Found');
        expect(found.tile.find('[data-test=test-grok-unified]').exists()).toBe(true);
        expect(found.tile.find('[data-test=tile-update]').exists()).toBe(true);
        expect(found.tile.find('[data-test=cli-signin-btn]').exists()).toBe(true);
        expect(found.custom.find('[data-test=cli-found]').exists()).toBe(false);

        const other = await show(offered({}, { wrongAgent: wrong, problems: [wrong] }));
        expect(other.tile.get('[data-test=cli-found]').text()).toBe('Needs Grok 2.x');
        expect(other.tile.get('[data-test=cli-problems]').text()).toBe(wrong);

        const missing = await show({ ...grokMissing, cliId: 'grok-unified' });
        expect(missing.tile.get('[data-test=cli-found]').text()).toBe('Not found');
        expect(missing.tile.get('[data-test=cli-install-help]').text()).toBe(grokMissing.installHelp);
        expect(missing.custom.get('[data-test=cli-install-help]').text()).toContain('Grok (unified) is not installed: ');
      }
    });

    it('the pickers\' reason is the same on every system', () => {
      const no = (unavailableReason: string) => ({ ready: false, unavailableReason });
      expect(agentAvailability(refusedFound)).toEqual(no('Wrong CLI version'));
      expect(agentAvailability({ ...refusedFound, signIn: signedIn().signIn })).toEqual(no('Wrong CLI version'));
      expect(agentAvailability(refusedMissing)).toEqual(no('Not installed'));
      expect(agentAvailability(offered())).toEqual(no('Not signed in'));
      expect(agentAvailability(signedIn())).toEqual({ ready: true, unavailableReason: null });
    });
  });

  it('the Command line dialog shows what the sandbox gets for the CLI', async () => {
    const { api } = fakeApi({
      ...quiet,
      'agents.detect': () => [claude],
      'agents.commandLine': () => ({ cli: 'claude', model: { model: '', source: 'cli', label: "The CLI's default" },
        headless: { argv: ['claude', '-p', '<prompt>'], env: ['CLAUDE_CONFIG_DIR'] }, interactive: { argv: ['claude'], env: [] } }),
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=agent-cli-claude] [data-test=tile-cmd]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=cli-readonly]').text()).toBe('/home/u/.local/share/claude/versions');
    expect(w.get('[data-test=cli-config]').text()).toContain('/home/u/.claude');
  });

  it('detects again on demand (no cache) and shows a failed detect as it is', async () => {
    let n = 0;
    const { api, calls } = fakeApi({
      ...quiet,
      'agents.detect': () => {
        n++;
        if (n === 2) throw new Error("Error invoking remote method 'core:call': Error: the core is restarting");
        return n === 1 ? [grokMissing] : [{ ...grokMissing, found: true, executablePath: '/home/u/.grok/downloads/grok-1.0.77', version: '1.0.77', installKind: 'native' }];
      },
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=agents-redetect]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe('the core is restarting');
    await w.get('[data-test=agents-redetect]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.detect')).toHaveLength(3);
    expect(w.get('[data-test=agent-cli-grok] [data-test=cli-version]').text()).toBe('1.0.77');
  });

  it('Terminal shows Starting… with a spinner (both buttons disabled) until the session has started', async () => {
    let release!: (v: unknown) => void;
    const { api } = fakeApi({
      ...quiet,
      'agents.detect': () => [claude, grokMissing],
      'agents.test': () => new Promise((r) => { release = r; }),
    });
    terminalPane.open = false;
    terminalPane.target = null;
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=terminal-claude]').trigger('click');
    await flushPromises();
    const term = w.get('[data-test=terminal-claude]');
    expect(term.text()).toBe('Starting…');
    expect(term.find('.btn-spinner').exists()).toBe(true);
    expect(term.attributes('disabled')).toBeDefined();
    expect(w.get('[data-test=test-claude]').attributes('disabled')).toBeDefined();
    expect(terminalPane.open).toBe(false);
    release({ channel: 'agent-test:claude', diagnostic: false, runId: 'r1' });
    await flushPromises();
    expect(w.get('[data-test=terminal-claude]').text()).toBe('Terminal');
    expect(w.get('[data-test=terminal-claude]').attributes('disabled')).toBeUndefined();
    expect(terminalPane.open).toBe(true);
    w.unmount();
  });

  it('Test always sends the diagnostic and Stop ends it; there is no diagnostic checkbox', async () => {
    const { api, calls } = fakeApi({
      ...quiet,
      'agents.detect': () => [claude, grokMissing],
      'agents.test': (p) => ({ channel: `agent-test:${p.cli}`, diagnostic: p.diagnostic }),
      'agents.stopTest': () => ({ stopped: true }),
    });
    terminalPane.open = false;
    terminalPane.target = null;
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    expect(w.find('[data-test=agents-diagnostic]').exists()).toBe(false);
    expect(w.text()).not.toContain('Test sends a diagnostic prompt');
    expect(w.find('[data-test=agents-test-note]').exists()).toBe(false);

    await w.get('[data-test=test-claude]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'agents.test')!.params).toEqual({ cli: 'claude', diagnostic: true });
    expect(terminalPane.open).toBe(true);
    expect(terminalPane.target).toMatchObject({ kind: 'channel', channel: 'agent-test:claude', title: 'Test · Claude Code · global policy' });
    expect(w.find('[data-test=agents-test-note]').exists()).toBe(true);

    const target = terminalPane.target as unknown as { stop?: () => Promise<void> };
    await target.stop!();
    expect(calls.at(-1)).toEqual({ method: 'agents.stopTest', params: { cli: 'claude' } });

    await w.get('[data-test=test-claude]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.test').at(-1)!.params).toEqual({ cli: 'claude', diagnostic: true });
  });

  it('Terminal opens the built-in with no prompt, in the terminal pane titled for it; only on a found CLI', async () => {
    const { api, calls } = fakeApi({
      ...quiet,
      'agents.detect': () => [claude, grokMissing],
      'agents.test': (p) => ({ channel: `agent-test:${p.cli}`, diagnostic: p.diagnostic }),
      'agents.stopTest': () => ({ stopped: true }),
    });
    terminalPane.open = false;
    terminalPane.target = null;
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    expect(w.find('[data-test=agent-cli-grok] [data-test=terminal-grok]').exists()).toBe(false);

    await w.get('[data-test=agent-cli-claude] [data-test=terminal-claude]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'agents.test')!.params).toEqual({ cli: 'claude', diagnostic: false });
    expect(terminalPane.open).toBe(true);
    expect(terminalPane.target).toMatchObject({ kind: 'channel', channel: 'agent-test:claude', title: 'Terminal · Claude Code · global policy' });
  });

  it('a custom agent has Terminal and Test, each sending its name as agent; a not-found base has neither', async () => {
    const mine = { id: 7, name: 'Claude fast', baseCli: 'claude', custom: true, defaultModel: 'haiku', argsBefore: ['--x'], argsAfter: [], removedArgs: [] };
    const grokMine = { id: 8, name: 'Grok quiet', baseCli: 'grok', custom: true, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };
    const builtin = (name: string) => ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });
    const { api, calls } = fakeApi({
      'agents.detect': () => [claude, grokMissing],
      'agentProfiles.list': () => [builtin('claude'), builtin('grok'), mine, grokMine],
      'agents.versionStatus': (p) => ({ cli: p.cli, detected: null, lastRun: null, changed: false }),
      'agents.test': (p) => ({ channel: `agent-test:${p.cli}`, diagnostic: p.diagnostic }),
      'agents.stopTest': () => ({ stopped: true }),
    });
    terminalPane.open = false;
    terminalPane.target = null;
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    const t = w.get('[data-test="agent-custom-Claude fast"]');
    const g = w.get('[data-test="agent-custom-Grok quiet"]');
    expect(g.find('[data-test=terminal-grok]').exists()).toBe(false);
    expect(g.find('[data-test=test-grok]').exists()).toBe(false);

    await t.get('[data-test=terminal-claude]').trigger('click');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.test').at(-1)!.params).toEqual({ cli: 'claude', agent: 'Claude fast', diagnostic: false });
    expect(terminalPane.target).toMatchObject({ channel: 'agent-test:claude', title: 'Terminal · Claude fast · global policy' });

    // One session per base CLI: starting the Test stops the running Terminal first.
    await t.get('[data-test=test-claude]').trigger('click');
    await flushPromises();
    const methods = calls.map((c) => c.method);
    expect(methods.slice(-2)).toEqual(['agents.stopTest', 'agents.test']);
    expect(calls.at(-1)!.params).toEqual({ cli: 'claude', agent: 'Claude fast', diagnostic: true });
    expect(terminalPane.target).toMatchObject({ title: 'Test · Claude fast · global policy' });
  });

  it('shows the core refusing a Test (no launcher on this machine)', async () => {
    const { api } = fakeApi({
      ...quiet,
      'agents.detect': () => [claude],
      'agents.test': () => { throw new Error('RpcError: bubblewrap is not installed'); },
    });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=test-claude]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe('bubblewrap is not installed');
    expect(w.find('[data-test=agents-test-note]').exists()).toBe(false);
  });

  it('a Visitor in the cloud sees every agent with the changes disabled; a full-access viewer may use them all', async () => {
    applyRemoteAccess('read');
    try {
      const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [claude, grokMissing] }, true);
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      // Custom agents are listed in the cloud too; the Terminal / Test sessions are not asked for by a Visitor.
      expect(calls.map((c) => c.method)).toContain('agentProfiles.list');
      expect(calls.map((c) => c.method)).not.toContain('agents.testSessions');
      expect(w.get('[data-test=agent-cli-claude] [data-test=cli-found]').text()).toBe('Found');
      for (const b of ['terminal-claude', 'test-claude', 'tile-model', 'tile-update', 'tile-duplicate'])
        expect(w.get(`[data-test=agent-cli-claude] [data-test=${b}]`).attributes('disabled'), b).toBeDefined();
      expect(w.get('[data-test=agent-cli-claude] [data-test=tile-cmd]').attributes('disabled')).toBeUndefined();
      expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);

      applyRemoteAccess('full');
      await flushPromises();
      for (const b of ['terminal-claude', 'test-claude', 'tile-model', 'tile-update', 'tile-duplicate'])
        expect(w.get(`[data-test=agent-cli-claude] [data-test=${b}]`).attributes('disabled'), b).toBeUndefined();
      expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);
    } finally { applyRemoteAccess('full'); }
  });

  it('the renderer may call agents.* through the bridge', () => {
    expect(isUiMethod('agents.detect')).toBe(true);
    expect(isUiMethod('agents.test')).toBe(true);
  });
});

describe('agents screen: after Install', () => {
  it('updates by itself until the CLI is found signed in, and again when the window comes back', async () => {
    const { vi } = await import('vitest');
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let stage: 'missing' | 'found' | 'signed' = 'missing';
      const grok = () => (stage === 'missing' ? grokMissing
        : { ...grokMissing, found: true, executablePath: '/home/u/.grok/bin/grok', version: '1.0.0', signIn: { status: stage === 'signed' ? 'signed-in' : 'not-signed-in' } }) as DetectedCli;
      const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [claude, grok()], 'agents.install': () => ({ opened: true }) });
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      await w.get('[data-test=agent-cli-grok] [data-test=tile-install-btn]').trigger('click');
      await flushPromises();
      expect(w.text()).toContain('this list updates by itself');

      stage = 'found';
      await vi.advanceTimersByTimeAsync(4100);
      await flushPromises();
      expect(w.get('[data-test=agent-cli-grok] [data-test=cli-found]').text()).toBe('Found');
      expect(w.text()).toContain('Sign in to it in the terminal');

      stage = 'signed';
      await vi.advanceTimersByTimeAsync(4100);
      await flushPromises();
      expect(w.text()).toContain('is installed and signed in');
      const detects = calls.filter((c) => c.method === 'agents.detect').length;
      await vi.advanceTimersByTimeAsync(20_000);
      expect(calls.filter((c) => c.method === 'agents.detect').length).toBe(detects); // stopped once signed in

      window.dispatchEvent(new Event('focus'));
      await flushPromises();
      expect(calls.filter((c) => c.method === 'agents.detect').length).toBe(detects + 1);
      w.unmount();
    } finally {
      vi.useRealTimers();
    }
  });
});

describe('agents screen: Sign in to Grok (unified)', () => {
  const CARD = '[data-test=agent-cli-grok-unified]';
  const OPENED = 'A terminal opened to sign in to Grok (unified). Its card updates by itself.';
  const opened = () => ({ opened: true, command: COMMAND });
  async function open(detect: () => DetectedCli[], answers: Record<string, (p: any) => unknown> = {}, remote = false) {
    const f = signInApi({ ...quiet, 'agents.detect': detect, 'agents.signIn': opened, ...answers }, remote);
    const w = mount(AgentsDialog, { props: { api: f.api } });
    await flushPromises();
    const card = () => w.get(CARD);
    const press = async () => { await card().get('[data-test=cli-signin-btn]').trigger('click'); await flushPromises(); };
    const notice = () => (w.find('[data-test=agents-notice]').exists() ? w.get('[data-test=agents-notice]').text() : null);
    return { ...f, w, card, press, notice };
  }

  // The app's sign-in cannot help (no command): a note the core may still send is not shown either.
  it.each(REASONS)('%s with no command: the core\'s whole detail and nothing beside it, in the window and in a remote view', async (reason, detail) => {
    for (const [remote, access] of [[false, 'full'], [true, 'full'], [true, 'read']] as const) {
      applyRemoteAccess(access);
      try {
        const { w, card } = await open(() => [notSignedIn({ reason, detail, signInNote: NOTE })], {}, remote);
        expect(card().get('[data-test=cli-signin]').text()).toBe(detail);
        for (const id of ['action', 'btn', 'note', 'remote', 'command']) expect(card().find(`[data-test=cli-signin-${id}]`).exists(), id).toBe(false);
        expect(w.text()).not.toContain(NOTE);
        w.unmount();
      } finally { applyRemoteAccess('full'); }
    }
  });

  it('writes a refusal\'s instant into the core\'s sentence, with no command', async () => {
    const refusedAt = '2026-11-22T15:00:00Z';
    const { w, card } = await open(() => [notSignedIn({ reason: 'refused', detail: REFUSED, refusedAt })]);
    expect(card().get('[data-test=cli-signin]').text()).toBe(REFUSED.replace('request was', `request (${dateTime(refusedAt)}) was`));
    expect(dateTime(refusedAt)).not.toBe('');
    w.unmount();
  });

  it('signed in with a Cursor sign-in beside the Grok one: no button and no note', async () => {
    for (const signInCommand of [null, COMMAND]) {
      const { w, card } = await open(() => [signedIn({ signInNote: NOTE, signInCommand })]);
      expect(card().get('[data-test=cli-signin]').text()).toBe('Signed in on this computer.');
      expect(card().find('[data-test=cli-signin-action]').exists()).toBe(false);
      w.unmount();
    }
  });

  it.each(REASONS)('%s with a command: the core\'s sentence as it is, and Sign in', async (reason, detail) => {
    const { w, card } = await open(() => [offered({ reason, detail })]);
    expect(card().get('[data-test=cli-signin]').text()).toBe(detail);
    expect(card().get('[data-test=cli-signin-btn]').text()).toBe('Sign in');
    expect(card().find('[data-test=cli-signin-note]').exists()).toBe(false);
    expect(card().find('[data-test=cli-signin-remote]').exists()).toBe(false);
    w.unmount();
  });

  it('shows the note before the button is pressed', async () => {
    const { w, card, count } = await open(() => [offered({ signInNote: NOTE })]);
    expect(card().get('[data-test=cli-signin-note]').text()).toBe(NOTE);
    expect(card().find('[data-test=cli-signin-btn]').exists()).toBe(true);
    expect(count('agents.signIn')).toBe(0);
    w.unmount();
  });

  it('opens one terminal, with the busy label meanwhile, then says so', async () => {
    let answer!: (v: unknown) => void;
    const { w, card, press, notice, calls } = await open(() => [offered()], { 'agents.signIn': () => new Promise((r) => { answer = r; }) });
    await press();
    const button = card().get('[data-test=cli-signin-btn]');
    expect(button.text()).toBe('Opening…');
    expect(button.attributes('disabled')).toBeDefined();
    expect(notice()).toBeNull();
    await press();
    answer(opened());
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.signIn').map((c) => c.params)).toEqual([{ cli: 'grok-unified' }]);
    expect(card().get('[data-test=cli-signin-btn]').text()).toBe('Sign in');
    expect(card().get('[data-test=cli-signin-btn]').attributes('disabled')).toBeUndefined();
    expect(notice()).toBe(OPENED);
    w.unmount();
  });

  it('shows a refusal as it is, with no notice, and does not start checking', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const refusal = `No terminal could be opened. Run this yourself: ${COMMAND}`;
      const { w, card, press, notice, count } = await open(() => [offered()], { 'agents.signIn': () => { throw new Error(refusal); } });
      await press();
      expect(w.get('[data-test=agents-error]').text()).toBe(refusal);
      expect(notice()).toBeNull();
      expect(card().get('[data-test=cli-signin-btn]').attributes('disabled')).toBeUndefined();
      const detects = count('agents.detect');
      await vi.advanceTimersByTimeAsync(12_000);
      expect(count('agents.detect')).toBe(detects);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('checks again by itself: a Cursor sign-in shows its sentence, then a Grok one ends it in a sign-in\'s own words', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let now = offered();
      const { w, card, press, notice, count } = await open(() => [now]);
      await press();
      await vi.advanceTimersByTimeAsync(4100);
      expect(notice()).toBe(OPENED); // still signing in

      now = offered({ reason: 'cursor-only', detail: CURSOR_ONLY });
      await vi.advanceTimersByTimeAsync(4100);
      await flushPromises();
      expect(card().get('[data-test=cli-signin]').text()).toBe(CURSOR_ONLY);
      expect(card().find('[data-test=cli-signin-btn]').exists()).toBe(true);
      expect(notice()).toBeNull();

      now = signedIn();
      await vi.advanceTimersByTimeAsync(4100);
      await flushPromises();
      expect(card().find('[data-test=cli-signin-action]').exists()).toBe(false);
      expect(notice()).toBe('Grok (unified) is signed in.');
      const detects = count('agents.detect');
      await vi.advanceTimersByTimeAsync(20_000);
      expect(count('agents.detect')).toBe(detects);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('keeps saying the terminal opened when the sign-in was a Cursor one from the start', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      const { w, press, notice } = await open(() => [offered({ reason: 'cursor-only', detail: CURSOR_ONLY })]);
      await press();
      await vi.advanceTimersByTimeAsync(8200);
      await flushPromises();
      expect(notice()).toBe(OPENED);
      w.unmount();
    } finally { vi.useRealTimers(); }
  });

  it('checks when the window gets the focus back', async () => {
    let now = offered();
    const { w, card } = await open(() => [now]);
    now = offered({ reason: 'cursor-only', detail: CURSOR_ONLY });
    window.dispatchEvent(new Event('focus'));
    await flushPromises();
    expect(card().get('[data-test=cli-signin]').text()).toBe(CURSOR_ONLY);
    w.unmount();
  });

  it('starts no checking when the screen was left before the terminal opened', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    try {
      let answer!: (v: unknown) => void;
      const { w, press, count } = await open(() => [offered()], { 'agents.signIn': () => new Promise((r) => { answer = r; }) });
      await press();
      w.unmount();
      answer(opened());
      await flushPromises();
      const detects = count('agents.detect');
      await vi.advanceTimersByTimeAsync(12_000);
      expect(count('agents.detect')).toBe(detects);
    } finally { vi.useRealTimers(); }
  });

  it.each(['full', 'read'] as const)('a remote view with %s access has the command to run on the computer, and no button', async (access) => {
    applyRemoteAccess(access);
    try {
      const { w, card } = await open(() => [offered({ detail: CURSOR_ONLY, reason: 'cursor-only', signInNote: NOTE })], {}, true);
      expect(card().find('[data-test=cli-signin-btn]').exists()).toBe(false);
      expect(card().get('[data-test=cli-signin-remote]').text()).toBe(`The Sign in button is only in the app on the computer. On the computer, run: ${COMMAND}`);
      expect(card().get('code[data-test=cli-signin-command]').text()).toBe(COMMAND);
      expect(card().get('[data-test=cli-signin-note]').text()).toBe(NOTE);
      w.unmount();
    } finally { applyRemoteAccess('full'); }
  });

  it('has nothing beside the detail with an older core, once signed in, in the wrong build, or on legacy Grok', async () => {
    const detail = 'Not signed in: sign in with `grok login` in your own terminal.';
    const wrong = offered({}, { wrongAgent: 'needs Grok 2.x' });
    for (const [cli, remote] of [[olderCore(detail), false], [olderCore(detail), true], [signedIn(), false], [wrong, false]] as const) {
      const { w, card } = await open(() => [cli], {}, remote);
      expect(card().get('[data-test=cli-signin]').text()).toBe(cli.signIn!.detail);
      expect(card().find('[data-test=cli-signin-action]').exists()).toBe(false);
      w.unmount();
    }
    const { w } = await open(() => [legacy('Not signed in: run `grok` in your own terminal and sign in.')]);
    const grok = w.get('[data-test=agent-cli-grok]');
    expect(grok.get('[data-test=cli-signin]').text()).toBe('Not signed in: run `grok` in your own terminal and sign in.');
    expect(grok.find('[data-test=cli-signin-action]').exists()).toBe(false);
    w.unmount();
  });

  it('an agent of the person\'s own based on it has no button of its own', async () => {
    const mine = { id: 5, name: 'My Grok', baseCli: 'grok-unified', custom: true, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] };
    const { w } = await open(() => [offered()], { 'agentProfiles.list': () => [mine] });
    expect(w.findAll('[data-test=cli-signin-btn]')).toHaveLength(1);
    expect(w.get('[data-test="agent-custom-My Grok"]').find('[data-test=cli-signin-action]').exists()).toBe(false);
    w.unmount();
  });

  it('the window may call agents.signIn', () => { expect(isUiMethod('agents.signIn')).toBe(true); });
});

describe('agents screen: Yawble Agent', () => {
  const builtIn = (name: string) => ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });
  const yawbleMissing: DetectedCli = { ...grokMissing, cliId: 'yawble-agent', configFolders: [], installHelp: 'core install help' };
  const yawbleFound = (status: string, detail: string): DetectedCli => ({
    ...claude, cliId: 'yawble-agent', executablePath: 'C:/y/yawble-agent.exe', launcherPath: 'C:/y/yawble-agent.exe', version: '2026.12.01.1', installKind: 'other', signIn: { status, detail },
  });
  const withPlatform = (api: YawbleApi, platform: string): YawbleApi => Object.assign(api, { platform });

  const NOT_SIGNED_IN = 'Connect this computer to Yawble Cloud in Settings → Cloud Link to use yawble-agent.';
  const signedIn = { claude: { mode: 'subscription' }, grok: { mode: 'login' }, yawbleAgent: { mode: 'yawbleCloud', cloud: { state: 'ready', siteHost: 'cloud.yawble.ai', orgName: 'Acme', message: null } } };
  const refusal = (code: string, sentence: string) => new Error(`Error invoking remote method 'core:call': CoreRpcError[${code}]: ${sentence}`);
  const installed = { installed: true, version: '2026.12.09.1', path: 'C:\\Users\\u\\AppData\\Local\\Programs\\yawble-agent\\yawble-agent.exe' };

  it('is listed last as "Yawble Agent", not installed: Install, and no script to run on any system', async () => {
    for (const platform of ['linux', 'win32', 'darwin']) {
      const { api } = fakeApi({ 'agentProfiles.list': () => [builtIn('claude'), builtIn('antigravity'), builtIn('yawble-agent')], 'agents.detect': () => [claude, yawbleMissing], 'agents.commandLine': () => null, 'agents.versionStatus': () => null, 'credentials.status': () => signedIn });
      const w = mount(AgentsDialog, { props: { api: withPlatform(api, platform) } });
      await flushPromises();
      const tiles = w.findAll('[data-test=agent-tiles] > article');
      expect(tiles[tiles.length - 1].find('h3').text()).toBe('Yawble Agent');
      const t = w.get('[data-test=agent-cli-yawble-agent]');
      expect(t.get('[data-test=tile-install-btn]').text()).toBe('Install');
      expect(t.find('[data-test=cli-install-step]').exists()).toBe(false);
      for (const gone of ['install.sh', 'install.ps1', 'curl ', 'irm ', 'core install help', 'yawble-agent login'])
        expect(t.text()).not.toContain(gone);
      w.unmount();
    }
  });

  it('Install: "Installing…" while the core installs it, then the version, the list detected again, no terminal', async () => {
    let answer!: (v: unknown) => void;
    let now: DetectedCli = yawbleMissing;
    const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [now], 'credentials.status': () => signedIn,
      'agents.install': () => new Promise((r) => { answer = r; }) });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-install-btn]').trigger('click');
    await flushPromises();
    const busy = w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-install-btn]');
    expect(busy.text()).toContain('Installing…');
    expect(busy.attributes('aria-busy')).toBe('true');
    expect(busy.attributes('disabled')).toBeDefined();
    const detects = calls.filter((c) => c.method === 'agents.detect').length;
    now = yawbleFound('signed-in', 'yawble-agent has its access from Yawble Cloud.');
    answer(installed);
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.install').map((c) => c.params)).toEqual([{ cli: 'yawble-agent' }]);
    expect(w.get('[data-test=agents-notice]').text()).toBe('Yawble Agent version 2026.12.09.1 is installed.');
    expect(w.text()).not.toContain('A terminal opened');
    expect(calls.filter((c) => c.method === 'agents.detect').length).toBe(detects + 1);
    expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=cli-found]').text()).toBe('Found');
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
    w.unmount();
  });

  it("Install refused (the checksum did not match): the core's sentence as it is, nothing else changes", async () => {
    const sentence = 'The download did not match its checksum; nothing was installed.';
    const { api } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleMissing], 'credentials.status': () => signedIn,
      'agents.install': () => { throw refusal('unavailable', sentence); } });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-install-btn]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe(sentence);
    expect(w.find('[data-test=agents-notice]').exists()).toBe(false);
    const btn = w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-install-btn]');
    expect(btn.text()).toBe('Install');
    expect(btn.attributes('disabled')).toBeUndefined();
    expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=cli-found]').text()).toBe('Not found');
  });

  it('Update: a newer release says the new version; already current says so; neither opens a terminal', async () => {
    let answer: { updated: boolean; version: string; path: string } = { updated: true, version: '2026.12.09.1', path: installed.path };
    let hold: Promise<void> | null = null;
    const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('signed-in', 'yawble-agent has its access from Yawble Cloud.')], 'credentials.status': () => signedIn,
      'agents.update': async () => { if (hold) await hold; return answer; } });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    let release!: () => void;
    hold = new Promise<void>((r) => { release = r; });
    await w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').text()).toContain('Updating…');
    const detects = calls.filter((c) => c.method === 'agents.detect').length;
    release();
    hold = null;
    await flushPromises();
    expect(w.get('[data-test=agents-notice]').text()).toBe('Yawble Agent is updated to version 2026.12.09.1.');
    expect(calls.filter((c) => c.method === 'agents.detect').length).toBe(detects + 1);

    answer = { updated: false, version: '2026.12.09.1', path: installed.path };
    await w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-notice]').text()).toBe('Yawble Agent is up to date (version 2026.12.09.1).');
    expect(calls.filter((c) => c.method === 'agents.update').map((c) => c.params)).toEqual([{ cli: 'yawble-agent' }, { cli: 'yawble-agent' }]);
    expect(calls.some((c) => c.method === 'agents.checkForUpdates')).toBe(false);
    expect(w.text()).not.toContain('A terminal opened');
  });

  it("Update refused: the core's sentence as it is", async () => {
    const sentence = 'Yawble Cloud has no Yawble Agent release for this computer.';
    const { api } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('signed-in', 'x')], 'credentials.status': () => signedIn,
      'agents.update': () => { throw refusal('unavailable', sentence); } });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe(sentence);
    expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').text()).toBe('Update');
  });

  it("a Test or Terminal refused because Yawble Cloud is not signed in shows the core's sentence as it is", async () => {
    const { api } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('not-signed-in', NOT_SIGNED_IN)], 'credentials.status': () => signedIn,
      'agents.testSessions': () => [], 'agents.test': () => { throw refusal('unavailable', NOT_SIGNED_IN); } });
    const w = mount(AgentsDialog, { props: { api } });
    await flushPromises();
    await w.get('[data-test=test-yawble-agent]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe(NOT_SIGNED_IN);
    await w.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=agents-error]').text()).toBe(NOT_SIGNED_IN);
  });

  it('no Yawble Agent tile: credentials.status is not asked; a failed read shows no status and no error', async () => {
    const a = fakeApi({ ...quiet, 'agents.detect': () => [claude] });
    mount(AgentsDialog, { props: { api: a.api } });
    await flushPromises();
    expect(a.calls.some((c) => c.method === 'credentials.status')).toBe(false);
    const b = fakeApi({ ...quiet, 'agents.detect': () => [yawbleMissing], 'credentials.status': () => { throw new Error('unknown method'); } });
    const w = mount(AgentsDialog, { props: { api: b.api } });
    await flushPromises();
    expect(w.get('[data-test=yawble-model]').attributes('data-state')).toBe('unknown');
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
  });

  it('a cloud viewer sees the access status with no sign-in to allow; Update is for full access only', async () => {
    applyRemoteAccess('read');
    try {
      const { api } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('signed-in', 'x')], 'credentials.status': () => signedIn }, true);
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-status]').text()).toBe('Ready on cloud.yawble.ai: model calls are billed to Acme');
      expect(w.find('[data-test=yawble-cloud-signout]').exists()).toBe(false);
      expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').attributes('disabled')).toBeDefined();
      expect(w.find('[data-test=agents-remote-note]').exists()).toBe(false);
      applyRemoteAccess('full');
      await flushPromises();
      expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').attributes('disabled')).toBeUndefined();
      expect(w.find('[data-test=yawble-cloud-signout]').exists()).toBe(false);
      expect(w.get('[data-test=agents-remote-note]').text()).toContain("Yawble Agent's need no terminal");
    } finally { applyRemoteAccess('full'); }
  });
});

describe('Yawble Agent wherever an agent is picked', () => {
  it('is the last built-in, labelled Yawble Agent, and its models come from agents.models', async () => {
    const { agentClis, cliLabel, cliName } = await import('../../src/renderer/src/agentClis');
    expect(agentClis[agentClis.length - 1]).toEqual({ id: 'yawble-agent', label: 'Yawble Agent' });
    expect(cliLabel('yawble-agent')).toBe('Yawble Agent');
    expect(cliName('yawble-agent')).toBe('Yawble Agent');
    const { useAgentModels } = await import('../../src/renderer/src/agentModels');
    const { api, calls } = fakeApi({ 'agents.models': () => ({ models: ['gpt-5.2', 'grok-4'], source: 'cli', items: [{ model: 'gpt-5.2', from: 'cli', fromLabel: 'from yawble-agent models' }, { model: 'grok-4', from: 'cli', fromLabel: '' }] }) });
    const m = useAgentModels(api);
    await m.loadModels('yawble-agent');
    expect(calls).toEqual([{ method: 'agents.models', params: { cli: 'yawble-agent' } }]);
    expect(m.modelsOf('yawble-agent')).toEqual([{ model: 'gpt-5.2', from: 'cli', hint: 'from yawble-agent models' }, { model: 'grok-4', from: 'cli', hint: '' }]);
  });

  it('the backlog\'s new team picker (bulk bar, dispatch) offers it last', async () => {
    const { default: NewTeamAgentSelect } = await import('../../src/renderer/src/board/NewTeamAgentSelect.vue');
    const w = mount(NewTeamAgentSelect, { props: { api: fakeApi(quiet).api, modelValue: '' } });
    await flushPromises();
    expect(w.findAll('option').at(-1)!.text()).toBe('Yawble Agent');
  });
});

describe("agents screen: where each agent's sign-in is", () => {
  const builtIn = (name: string) => ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });
  const antigravity: DetectedCli = { ...claude, cliId: 'antigravity', executablePath: 'C:/agy/agy.exe', launcherPath: 'C:/agy/agy.exe' };
  const described = (cli: string, mode?: string) => ({
    cli, model: { model: '', source: 'cli', label: "The CLI's default" }, ...(mode ? { signInMode: mode } : {}),
    headless: { argv: [cli], env: [], ...(mode ? { signInMode: mode } : {}) }, interactive: { argv: [cli], env: [], ...(mode ? { signInMode: mode } : {}) },
  });

  it('shows "sign-in held by Yawble" and "sign-in copied into the run" (with why, for Antigravity) from agents.commandLine', async () => {
    const { api, calls } = fakeApi({
      'agentProfiles.list': () => [builtIn('claude'), builtIn('antigravity'), { ...builtIn('my-agy'), id: 7, custom: true, baseCli: 'antigravity' }],
      'agents.detect': () => [claude, antigravity],
      'agents.commandLine': (p) => described(p.cli, p.cli === 'antigravity' ? 'copied' : 'held'),
    });
    const w = mount(AgentsDialog, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=agent-cli-antigravity] [data-test=tile-signin-mode]').exists()).toBe(true));

    const held = w.get('[data-test=agent-cli-claude] [data-test=tile-signin-mode]');
    expect(held.text()).toBe('sign-in held by Yawble');
    expect(held.attributes('data-mode')).toBe('held');
    const copied = w.get('[data-test=agent-cli-antigravity] [data-test=tile-signin-mode]').text();
    expect(copied).toBe('sign-in copied into the run (its Google account sign-in talks to Google over TLS, which the gateway cannot hold)');
    // A custom agent shows its base CLI's mode; the built-ins are each described once, by CLI id.
    expect(w.get('[data-test=agent-custom-my-agy] [data-test=tile-signin-mode]').text()).toBe(copied);
    expect(calls.filter((c) => c.method === 'agents.commandLine').map((c) => c.params)).toEqual([{ cli: 'claude' }, { cli: 'antigravity' }]);

    // The Command line dialog shows both run kinds, each with its own mode.
    await w.get('[data-test=agent-cli-claude] [data-test=tile-cmd]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=cmd-headless-signin]').exists()).toBe(true));
    expect(w.get('[data-test=cmd-headless-signin]').text()).toBe('sign-in held by Yawble');
    expect(w.get('[data-test=cmd-interactive-signin]').text()).toBe('sign-in held by Yawble');
  });

  it('shows no sign-in line, and no error, when the core sends no signInMode or the call fails', async () => {
    const { api } = fakeApi({
      'agentProfiles.list': () => [builtIn('claude'), builtIn('grok')],
      'agents.detect': () => [claude, { ...claude, cliId: 'grok' }],
      'agents.commandLine': (p) => { if (p.cli === 'grok') throw new Error('describe failed'); return described(p.cli); },
    });
    const w = mount(AgentsDialog, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=agent-cli-claude] [data-test=tile-default-model]').exists()).toBe(true));
    await flushPromises();
    expect(w.find('[data-test=tile-signin-mode]').exists()).toBe(false);
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);

    await w.get('[data-test=agent-cli-claude] [data-test=tile-cmd]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=cmd-headless]').exists()).toBe(true));
    expect(w.find('[data-test=cmd-headless-signin]').exists()).toBe(false);
    expect(w.find('[data-test=cmd-interactive-signin]').exists()).toBe(false);
  });
});