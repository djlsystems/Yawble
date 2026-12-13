// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import AgentsDialog from '../../src/renderer/src/components/AgentsDialog.vue';
import type { AgentModelList, DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { terminalPane } from '../../src/renderer/src/terminalPane';

// Settings > Agents: Yawble Agent's Terminal / Test run the model picked on its tile. The picker's list is agents.models'
// for yawble-agent (whatever the core lists; nothing hard-coded here); nothing picked sends no model (the default as
// before); a custom agent based on it has its own pick; other CLIs have no picker. A scripted core only.
type Call = { method: string; params: any };

function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: Call[] = [];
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
  } as unknown as YawbleApi;
  return { api, calls };
}

const found = (cliId: string): DetectedCli => ({
  cliId, found: true, launcherPath: `/usr/bin/${cliId}`, executablePath: `/opt/${cliId}/${cliId}`, version: '1.0.0', installKind: 'other',
  readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'install it',
} as DetectedCli);
const builtin = (name: string) => ({ id: 0, name, baseCli: name, custom: false, defaultModel: '', argsBefore: [], argsAfter: [], removedArgs: [] });
const mine = { id: 9, name: 'Yawble quick', baseCli: 'yawble-agent', custom: true, defaultModel: 'model-b', argsBefore: [], argsAfter: [], removedArgs: [] };

// The cloud's list as the core would answer it (any names: the picker shows what agents.models says).
const cloudList: AgentModelList = {
  models: ['model-a', 'model-b', 'model-c'], source: 'cli', listed: true,
  items: [
    { model: 'model-a', from: 'cli', fromLabel: 'Yawble Cloud' },
    { model: 'model-b', from: 'cli', fromLabel: 'Yawble Cloud' },
    { model: 'model-c', from: 'cli', fromLabel: 'Yawble Cloud' },
  ],
};

function core(extra: Record<string, (p: any) => unknown> = {}) {
  return fakeApi({
    'agents.detect': () => [found('yawble-agent'), found('claude')],
    'agentProfiles.list': () => [builtin('yawble-agent'), builtin('claude'), mine],
    'agents.versionStatus': () => null,
    'agents.commandLine': () => ({}),
    'credentials.status': () => ({ yawbleAgent: { mode: 'yawbleCloud', cloud: { state: 'ready', message: null, siteHost: 'cloud.example', orgName: 'Acme' } } }),
    'agents.testSessions': () => [],
    'agents.models': () => cloudList,
    'agents.test': (p: any) => ({ channel: `agent-test:${p.cli}`, diagnostic: !!p.diagnostic, runId: 'r1', model: p.model ?? null }),
    'agents.stopTest': () => ({ stopped: true }),
    ...extra,
  });
}

const stubs = { global: { stubs: { TerminalScreen: true, TerminalApp: true, TerminalView: true } } };
enableAutoUnmount(afterEach);
beforeEach(() => { terminalPane.open = false; terminalPane.target = null; });

async function mounted(api: YawbleApi) {
  const w = mount(AgentsDialog, { props: { api, inline: true }, ...stubs });
  await flushPromises();
  return w;
}
const testCalls = (calls: Call[]) => calls.filter((c) => c.method === 'agents.test').map((c) => c.params);

describe('the Terminal / Test model on a Yawble Agent tile', () => {
  it('lists what agents.models answers for yawble-agent, asked once, with the default first', async () => {
    const { api, calls } = core();
    const w = await mounted(api);
    const tile = w.get('[data-test=agent-cli-yawble-agent]');
    const options = tile.get('[data-test=session-model-yawble-agent]').findAll('option').map((o) => o.text());
    expect(options[0]).toBe('Its default');
    expect(options.slice(1, 4)).toEqual(['model-a · from Yawble Cloud', 'model-b · from Yawble Cloud', 'model-c · from Yawble Cloud']);
    expect(options).toContain('Custom…');
    expect(calls.filter((c) => c.method === 'agents.models')).toEqual([{ method: 'agents.models', params: { cli: 'yawble-agent' } }]);
    // Another CLI's tile has no picker.
    expect(w.get('[data-test=agent-cli-claude]').find('[data-test=tile-session-model]').exists()).toBe(false);
  });

  it('a picked model goes with Terminal and Test; the default sends no model', async () => {
    const { api, calls } = core();
    const w = await mounted(api);
    const tile = w.get('[data-test=agent-cli-yawble-agent]');

    await tile.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls).at(-1)).toEqual({ cli: 'yawble-agent', diagnostic: false });

    await tile.get('[data-test=session-model-yawble-agent]').setValue('model-c');
    await tile.get('[data-test=test-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls).at(-1)).toEqual({ cli: 'yawble-agent', diagnostic: true, model: 'model-c' });

    // Back to the default: no model again.
    await tile.get('[data-test=session-model-yawble-agent]').setValue('');
    await tile.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls).at(-1)).toEqual({ cli: 'yawble-agent', diagnostic: false });
  });

  it('Custom… sends the typed name, trimmed; a custom agent on Yawble Agent has its own pick and its default in the label', async () => {
    const { api, calls } = core();
    const w = await mounted(api);
    const tile = w.get('[data-test=agent-cli-yawble-agent]');
    await tile.get('[data-test=session-model-yawble-agent]').setValue('__custom__');
    await tile.get('[data-test=session-model-yawble-agent-text]').setValue('  model-z  ');
    await tile.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls).at(-1)).toEqual({ cli: 'yawble-agent', diagnostic: false, model: 'model-z' });

    const custom = w.get('[data-test="agent-custom-Yawble quick"]');
    const select = custom.get('[data-test=session-model-yawble-agent]');
    expect(select.findAll('option')[0].text()).toBe('Its default (model-b)');
    await select.setValue('model-a');
    await custom.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls).at(-1)).toEqual({ cli: 'yawble-agent', diagnostic: false, agent: 'Yawble quick', model: 'model-a' });
    // The built-in tile's pick is its own, unchanged.
    expect((tile.get('[data-test=session-model-yawble-agent]').element as HTMLSelectElement).value).toBe('__custom__');
  });

  it('agents.models failing leaves the default and Custom… only, and Terminal still starts', async () => {
    const { api, calls } = core({ 'agents.models': () => { throw new Error('no list'); } });
    const w = await mounted(api);
    const tile = w.get('[data-test=agent-cli-yawble-agent]');
    expect(tile.get('[data-test=session-model-yawble-agent]').findAll('option').map((o) => o.text())).toEqual(['Its default', 'Custom…']);
    await tile.get('[data-test=terminal-yawble-agent]').trigger('click');
    await flushPromises();
    expect(testCalls(calls)).toEqual([{ cli: 'yawble-agent', diagnostic: false }]);
    expect(w.find('[data-test=agents-error]').exists()).toBe(false);
  });
});
