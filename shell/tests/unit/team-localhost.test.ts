// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { TeamLocalhost, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { TEAM_LOCALHOST } from '../../src/shared/coreTypes';
import { TEAM_LOCALHOST_LABEL, TEAM_LOCALHOST_WARNING } from '../../src/shared/uiText';
import TeamManageDialog from '../../src/renderer/src/components/TeamManageDialog.vue';
import { applyRemoteAccess, READ_ONLY_TITLE } from '../../src/renderer/src/remoteAccess';

// Team settings > Network has "Allow localhost (macOS)" (teams.localhost, off by default) with the
// warning word for word. A Visitor sees it read-only (the core refuses a Visitor's set anyway). Fakes only.

const WARNING = "Agents on this team can open local ports and connect to any service listening on this Mac's localhost (your dev servers, local databases). Needed for classic `dotnet test` (VSTest) and some other test runners. While it is on, a server an agent starts on `0.0.0.0` can be reached from other machines on your network unless the macOS firewall blocks it. Keep the macOS firewall on. Outbound traffic still goes only through the gateway.";
const team = { id: 'tm4', name: 'payments', members: 1, running: 0, queued: 0, repoPath: null } as unknown as TeamSummary;

/** localhost null: a core without the setting; without system: a core that does not say which system it runs on. */
function fakeApi(localhost: TeamLocalhost | null) {
  const calls: { method: string; params: any }[] = [];
  const answers: Record<string, (p: any) => unknown> = {
    'teams.quiet': () => ({ quiet: true, working: [], openDeliverables: [] }), 'teams.env': () => ({}), 'teams.agents': () => [],
    'teams.push': () => ({ on: false, origin: null }), 'teams.approvals': () => [], 'teams.syncToBase': () => ({ on: true, note: null, baseBranch: 'main', behind: null }),
    'teams.repos': () => ({ main: null, extras: [] }), 'teams.deliverableExpiry': () => ({ days: 3 }),
    'integrations.list': () => ({ integrations: [], pendingAsks: 0 }), 'integrations.mcpList': () => [], 'integrations.apiList': () => [],
  };
  if (localhost) answers[TEAM_LOCALHOST] = (p: any) => { if (p.on !== undefined) localhost.on = p.on; return { ...localhost }; };
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

async function openNetwork(api: YawbleApi) {
  const w = mount(TeamManageDialog, { props: { team, api },
    global: { stubs: { IntegrationDialog: true, TeamNetworkAllows: true, Modal: { template: '<div><slot /></div>' } } } });
  await flushPromises();
  await w.get('[data-test=manage-tab-network]').trigger('click');
  await flushPromises();
  return w;
}

const toggle = (w: Awaited<ReturnType<typeof openNetwork>>) => w.get('[data-test=team-localhost-toggle]').element as HTMLInputElement;

describe('Team settings: Allow localhost (macOS)', () => {
  afterEach(() => applyRemoteAccess('full'));

  it('keeps the warning word for word', () => {
    expect(TEAM_LOCALHOST).toBe('teams.localhost');
    expect(TEAM_LOCALHOST_LABEL).toBe('Allow localhost (macOS)');
    expect(TEAM_LOCALHOST_WARNING).toBe(WARNING);
  });

  it('is off by default, shows the label and the warning, and turning it on sends teams.localhost { teamId, on: true }', async () => {
    const state = { on: false };
    const { api, calls } = fakeApi(state);
    const w = await openNetwork(api);
    const block = w.get('[data-test=team-localhost]');
    expect(block.text()).toContain('Allow localhost (macOS)');
    expect(toggle(w).checked).toBe(false);
    const warning = w.get('[data-test=team-localhost-warning]');
    expect(warning.text()).toBe(WARNING.replaceAll('`', ''));
    expect(warning.findAll('code').map((c) => c.text())).toEqual(['dotnet test', '0.0.0.0']);
    // Question 5497: the network exposure, the firewall and the gateway are said plainly.
    expect(warning.text()).toContain('a server an agent starts on 0.0.0.0 can be reached from other machines on your network unless the macOS firewall blocks it');
    expect(warning.text()).toContain('Keep the macOS firewall on.');
    expect(warning.text()).toContain('Outbound traffic still goes only through the gateway.');
    expect(calls.find((c) => c.method === 'teams.localhost')!.params).toEqual({ teamId: 'tm4' });

    toggle(w).checked = true;
    await w.get('[data-test=team-localhost-toggle]').trigger('change');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'teams.localhost').at(-1)!.params).toEqual({ teamId: 'tm4', on: true });
    expect(state.on).toBe(true);
    expect(toggle(w).checked).toBe(true);

    toggle(w).checked = false;
    await w.get('[data-test=team-localhost-toggle]').trigger('change');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'teams.localhost').at(-1)!.params).toEqual({ teamId: 'tm4', on: false });
    expect(state.on).toBe(false);
    w.unmount();
  });

  it('shows a team that has it on as on', async () => {
    const w = await openNetwork(fakeApi({ on: true }).api);
    expect(toggle(w).checked).toBe(true);
    w.unmount();
  });

  it('is read-only for a Visitor', async () => {
    applyRemoteAccess('read');
    const w = await openNetwork(fakeApi({ on: false }).api);
    expect(toggle(w).disabled).toBe(true);
    expect(toggle(w).title).toBe(READ_ONLY_TITLE);
    expect(w.get('[data-test=team-localhost-warning]').text()).toBe(WARNING.replaceAll('`', ''));
    w.unmount();
  });

  // No system: an older core, shown as on a Mac.
  for (const system of ['macos', undefined] as const) {
    for (const on of [false, true]) {
      it(`system ${system ?? 'absent'}, ${on ? 'on' : 'off'}: the checkbox with the warning`, async () => {
        const w = await openNetwork(fakeApi(system ? { on, system } : { on }).api);
        expect(toggle(w).checked).toBe(on);
        expect(w.get('[data-test=team-localhost-warning]').text()).toBe(WARNING.replaceAll('`', ''));
        expect(w.get('[data-test=team-localhost]').text()).toContain('Off by default.');
        expect(w.find('[data-test=team-localhost-mac-only]').exists()).toBe(false);
        w.unmount();
      });
    }
  }

  for (const system of ['windows', 'linux'] as const) {
    it(`system ${system}, off: the section is not shown`, async () => {
      const w = await openNetwork(fakeApi({ on: false, system }).api);
      expect(w.find('[data-test=team-localhost]').exists()).toBe(false);
      expect(w.get('[data-test=team-network]').text()).not.toContain('Localhost');
      w.unmount();
    });

    it(`system ${system}, on: the checkbox and one plain line, no warning; turning it off takes the section away`, async () => {
      const state: TeamLocalhost = { on: true, system };
      const { api, calls } = fakeApi(state);
      const w = await openNetwork(api);
      const block = w.get('[data-test=team-localhost]');
      expect(toggle(w).checked).toBe(true);
      const line = w.get('[data-test=team-localhost-mac-only]');
      expect(line.text()).toBe('This matters only when the team runs on a Mac.');
      expect(line.classes()).toContain('muted');
      expect(block.findAll('p')).toHaveLength(1);
      expect(block.find('.note').exists()).toBe(false);

      toggle(w).checked = false;
      await w.get('[data-test=team-localhost-toggle]').trigger('change');
      await flushPromises();
      expect(calls.filter((c) => c.method === 'teams.localhost').at(-1)!.params).toEqual({ teamId: 'tm4', on: false });
      expect(state.on).toBe(false);
      expect(w.find('[data-test=team-localhost]').exists()).toBe(false);
      w.unmount();
    });

    it(`system ${system}, on, a Visitor: read-only with the plain line`, async () => {
      applyRemoteAccess('read');
      const w = await openNetwork(fakeApi({ on: true, system }).api);
      expect(toggle(w).disabled).toBe(true);
      expect(toggle(w).title).toBe(READ_ONLY_TITLE);
      expect(w.find('[data-test=team-localhost-mac-only]').exists()).toBe(true);
      w.unmount();
    });
  }

  it('an older core without the setting: the block is not shown', async () => {
    const w = await openNetwork(fakeApi(null).api);
    expect(w.find('[data-test=team-localhost]').exists()).toBe(false);
    w.unmount();
  });
});
