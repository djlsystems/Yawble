// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { isUiMethod } from '../../src/shared/methods';
import { terminalPane } from '../../src/renderer/src/terminalPane';
import { cloudAllows, onlyOnComputerText } from '../../src/renderer/src/cloudAllows';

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
    const wrong = "The Grok CLI on this computer is 2.0.9, the unified CLI (grok 2.x). The 'Grok' agent runs the 1.0.x CLI: set the team or member to the 'Grok (unified)' agent, or reinstall Grok 1.0.x.";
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
    expect(legacy.get('[data-test=cli-problems]').text()).toContain("set the team or member to the 'Grok (unified)' agent");
    expect(legacy.get('[data-test=cli-found]').text()).toBe('Needs Grok 1.0.x');
    expect(legacy.find('[data-test=test-grok]').exists()).toBe(false);
    expect(unified.get('[data-test=cli-found]').text()).toBe('Found');
    expect(unified.find('[data-test=test-grok-unified]').exists()).toBe(true);

    // A CLI with one build (and an older core) shows no variant.
    expect(w.get('[data-test=agent-cli-claude]').find('[data-test=cli-variant]').exists()).toBe(false);
  });

  it('with only grok 1.0.100 installed, Grok (unified) says it needs Grok 2.x and has no Test or Terminal; Grok (xAI) is Found with Test', async () => {
    const wrong = "grok 1.0.100 is installed; Grok (unified) needs Grok 2.x. Install grok 2.x, or set the team or member to the 'Grok' agent, which runs 1.0.x.";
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

  it('a cloud viewer sees every agent; what its Cloud Link groups do not allow is disabled with the line that says where to allow it', async () => {
    cloudAllows.value = { hostPrograms: false, conciergeActions: false, installs: false, credentials: false, backups: false, logs: false, agentTerminals: false };
    try {
      const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [claude, grokMissing] }, true);
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      // Custom agents are listed in the cloud too; the Terminal / Test sessions are not asked for while their group is off.
      expect(calls.map((c) => c.method)).toContain('agentProfiles.list');
      expect(calls.map((c) => c.method)).not.toContain('agents.testSessions');
      expect(w.get('[data-test=agent-cli-claude] [data-test=cli-found]').text()).toBe('Found');
      for (const b of ['terminal-claude', 'test-claude', 'tile-model', 'tile-update', 'tile-duplicate'])
        expect(w.get(`[data-test=agent-cli-claude] [data-test=${b}]`).attributes('disabled'), b).toBeDefined();
      expect(w.get('[data-test=agent-cli-claude] [data-test=tile-cmd]').attributes('disabled')).toBeUndefined();
      expect(w.findAll('[data-test=only-on-computer]').map((p) => p.attributes('data-group'))).toEqual(['agentTerminals', 'installs', 'hostPrograms']);
      expect(w.get('[data-group=installs]').text()).toBe(onlyOnComputerText('installs'));

      cloudAllows.value = { ...cloudAllows.value, agentTerminals: true, installs: true };
      await flushPromises();
      expect(w.get('[data-test=agent-cli-claude] [data-test=test-claude]').attributes('disabled')).toBeUndefined();
      expect(w.get('[data-test=agent-cli-claude] [data-test=tile-update]').attributes('disabled')).toBeUndefined();
      expect(w.findAll('[data-test=only-on-computer]').map((p) => p.attributes('data-group'))).toEqual(['hostPrograms']);
    } finally { cloudAllows.value = null; }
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

describe('agents screen: Yawble Agent', () => {
  const builtIn = (name: string) => ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });
  const yawbleMissing: DetectedCli = { ...grokMissing, cliId: 'yawble-agent', configFolders: [], installHelp: 'core install help' };
  const yawbleFound = (status: string, detail: string): DetectedCli => ({
    ...claude, cliId: 'yawble-agent', executablePath: 'C:/y/yawble-agent.exe', launcherPath: 'C:/y/yawble-agent.exe', version: '2026.12.01.1', installKind: 'other', signIn: { status, detail },
  });
  const withPlatform = (api: YawbleApi, platform: string): YawbleApi => Object.assign(api, { platform });

  const NOT_SIGNED_IN = 'Sign in to Yawble Cloud in Settings → Agents → Yawble Agent to use Yawble Agent.';
  const signedIn = { claude: { mode: 'subscription' }, grok: { mode: 'login' }, yawbleAgent: { mode: 'yawbleCloud', cloud: { state: 'signedIn', siteHost: 'cloud.yawble.ai' } } };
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
    now = yawbleFound('signed-in', 'Signed in to Yawble Cloud.');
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
    const { api, calls } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('signed-in', 'Signed in to Yawble Cloud.')], 'credentials.status': () => signedIn,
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

  it('a cloud viewer without "Credentials, connections and sign-ins" sees the status, Sign out disabled and where to allow it; Update follows installs', async () => {
    cloudAllows.value = { hostPrograms: true, conciergeActions: false, installs: false, credentials: false, backups: false, logs: false, agentTerminals: true };
    try {
      const { api } = fakeApi({ ...quiet, 'agents.detect': () => [yawbleFound('signed-in', 'x')], 'credentials.status': () => signedIn }, true);
      const w = mount(AgentsDialog, { props: { api } });
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-status]').text()).toBe('Signed in on cloud.yawble.ai: model calls are billed to your organization');
      expect(w.get('[data-test=yawble-cloud-signout]').attributes('disabled')).toBeDefined();
      expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').attributes('disabled')).toBeDefined();
      expect(w.get('[data-group=credentials]').text()).toBe(onlyOnComputerText('credentials'));
      cloudAllows.value = { ...cloudAllows.value, credentials: true, installs: true };
      await flushPromises();
      expect(w.get('[data-test=yawble-cloud-signout]').attributes('disabled')).toBeUndefined();
      expect(w.get('[data-test=agent-cli-yawble-agent] [data-test=tile-update]').attributes('disabled')).toBeUndefined();
      expect(w.find('[data-group=credentials]').exists()).toBe(false);
      expect(w.get('[data-test=agents-remote-note]').text()).toContain("Yawble Agent's need no terminal");
    } finally { cloudAllows.value = null; }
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

  it('the backlog pickers (bulk bar, dispatch) offer it last', async () => {
    const { readFileSync } = await import('node:fs');
    for (const f of ['src/renderer/src/board/BacklogBulkBar.vue', 'src/renderer/src/board/BacklogDispatch.vue']) {
      const select = /<select v-model="[^"]*newTeam\.cli">(.*?)<\/select>/.exec(readFileSync(f, 'utf8'))![1];
      expect(select.endsWith('<option value="yawble-agent">Yawble Agent</option>')).toBe(true);
    }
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