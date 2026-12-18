// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import HealthPanel from '../../src/renderer/src/components/HealthPanel.vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';
import { closeHostRun, hostRunsNow, setHostRuns, teamHostRuns } from '../../src/renderer/src/hostRuns';
import { resetMemberViews } from '../../src/renderer/src/memberPaneView';
import { MonitorModel } from '../../src/renderer/src/monitor/model';
import { MonitorScene } from '../../src/renderer/src/monitor/scene';
import { hostTasksOf } from '../../src/shared/hostTasks';
import type { AgentCard, DoctorCheck, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The core names a team by its uid string and a deliverable by its identifier ("ENG-D12"): the Health fix link, the
// Host runs line, the Monitor focus and the member card's deliverable links all take those, never integers.
// Fakes only; a scripted core.

const UID = 'k7Qm2xRt';
const OTHER = 'p9Zc4vBn';

const api = (answers: Record<string, (p: any) => unknown> = {}): YawbleApi => ({
  getInfo: async () => { throw new Error('no'); }, getAvailableBackends: async () => [],
  call: async (method: string, params?: unknown) => {
    const a = answers[method];
    if (!a) throw new Error(`unexpected ${method}`);
    return a(params) as any;
  },
  onEvent: () => () => {},
} as unknown as YawbleApi);

const mounted: VueWrapper[] = [];
const keep = <T extends VueWrapper>(w: T) => { mounted.push(w); return w; };
beforeEach(() => { localStorage.clear(); resetMemberViews(); hostRunsNow.value = []; closeHostRun(); deliverablesRequest.value = null; });
afterEach(() => { while (mounted.length) mounted.pop()!.unmount(); document.body.innerHTML = ''; });

describe('Health: open-deliverables:<uid>', () => {
  const check = (fixId: string): DoctorCheck => ({
    id: 'teams', title: 'Teams', status: 'warn', detail: 'web: 2 open deliverables nobody is working',
    fix: { id: fixId, label: "Open web's deliverables", kind: 'open', confirm: false },
    fixes: [{ id: fixId, label: "Open web's deliverables", kind: 'open', confirm: false }],
  });
  async function click(fixId: string) {
    const w = keep(mount(HealthPanel, { props: { api: api({ 'ops.doctorLast': () => ({ checks: [check(fixId)], checkedAt: new Date().toISOString() }) }) } }));
    await flushPromises();
    await w.get('[data-test=health-fix]').trigger('click');
    return w;
  }

  it('opens the Deliverables page for the uid string', async () => {
    await click(`open-deliverables:${UID}`);
    expect(deliverablesRequest.value).toMatchObject({ teamId: UID });
  });

  it('an old integer, an empty id or junk opens every team, never an empty filter', async () => {
    for (const id of ['open-deliverables:7', 'open-deliverables:', 'open-deliverables: ', 'open-deliverables:a b!']) {
      deliverablesRequest.value = null;
      await click(id);
      expect(deliverablesRequest.value).not.toBeNull();
      expect((deliverablesRequest.value as any).teamId ?? null).toBeNull();
    }
  });
});

describe('Host runs line: the overview sends the team uid', () => {
  const overview = {
    hostTasks: [
      { runId: 'ENG-T7', task: 'test-ref', teamId: UID, team: 'Yawble Ops', startedAt: new Date().toISOString(), state: 'running', member: 'Manager', deliverable: 'ENG-D12' },
      { runId: 'ENG-T8', task: 'build', teamId: UID, team: 'Yawble Ops', startedAt: new Date().toISOString(), state: 'queued', waitsFor: 'ENG-T7', deliverable: 'eng-d13' },
      { runId: 'ENG-T9', task: 'build', teamId: OTHER, team: 'Other', startedAt: new Date().toISOString(), state: 'running' },
      { runId: 'ENG-T10', task: 'build', teamId: 4, team: 'Old core', startedAt: new Date().toISOString(), state: 'running', deliverable: 12 },
    ],
  };

  it('keeps uid team ids and "ENG-D12" deliverables, and an older core\'s numbers', () => {
    const t = hostTasksOf(overview)!;
    expect(t.map((x) => x.teamId)).toEqual([UID, UID, OTHER, 4]);
    expect(t.map((x) => x.deliverable)).toEqual(['ENG-D12', 'ENG-D13', undefined, 12].map((x) => x ?? null));
  });

  it('teamHostRuns picks a team\'s runs by uid, none for no team', () => {
    const t = hostTasksOf(overview)!;
    expect(teamHostRuns(t, UID).map((r) => r.runId)).toEqual(['ENG-T7', 'ENG-T8']);
    expect(teamHostRuns(t, OTHER).map((r) => r.runId)).toEqual(['ENG-T9']);
    expect(teamHostRuns(t, '')).toEqual([]);
    expect(teamHostRuns(t, null)).toEqual([]);
    expect(teamHostRuns(t, 4).map((r) => r.runId)).toEqual(['ENG-T10']);
  });

  it('the team page shows "Host runs:" with the uid team\'s chips only', async () => {
    setHostRuns(hostTasksOf(overview));
    const team = { id: UID, name: 'Yawble Ops', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, hostRunning: 1, hostQueued: 1 } as unknown as TeamSummary;
    const w = keep(mount(TeamView, {
      props: { team, api: api({ 'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }) }), pollMs: 100000 },
      global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } },
    }));
    await flushPromises();
    const line = w.get('[data-test="team-host-runs"]');
    expect(line.text()).toContain('Host runs:');
    expect(line.findAll('button')).toHaveLength(2);
    expect(line.text()).toContain('ENG-T7');
    expect(line.text()).not.toContain('ENG-T9');
  });
});

describe('Monitor focus zoom with a uid team', () => {
  function wall() {
    vi.stubGlobal('requestAnimationFrame', () => 0); vi.stubGlobal('cancelAnimationFrame', () => {});
    const canvas = document.createElement('canvas');
    const ctx = new Proxy({}, { get: (_t, p) => (p === 'measureText' ? (s: string) => ({ width: s.length * 6 }) : () => ({ addColorStop() {} })), set: () => true }) as unknown as CanvasRenderingContext2D;
    Object.defineProperty(canvas, 'getContext', { value: () => ctx });
    Object.defineProperty(canvas, 'clientWidth', { value: 800 });
    Object.defineProperty(canvas, 'clientHeight', { value: 600 });
    document.body.appendChild(canvas);
    const scene = new MonitorScene(canvas);
    const member = (name: string) => ({ id: 'm1', name, role: 'manager' as const, state: 'idle' as const, queued: 0, statusLine: null, cli: 'claude' });
    const teams = [
      { id: UID, name: 'Payments', members: [member('Manager')] },
      { id: OTHER, name: 'Alpha', members: [member('Manager')] },
    ] as any;
    const m = new MonitorModel();
    m.reconcile(teams, 0);
    scene.model = m;
    scene.setTeams(teams);
    return scene;
  }
  afterEach(() => { vi.unstubAllGlobals(); });

  it('setFocus(uid) focuses that team, the rest dim; null leaves; an empty string is none', () => {
    const scene = wall();
    scene.setFocus(UID);
    expect(scene.focus).toBe(UID);
    expect(scene.focusTeam()).toBe('payments');
    scene.setFocus(OTHER);
    expect(scene.focusTeam()).toBe('alpha');
    scene.setFocus('  ');
    expect(scene.focus).toBeNull();
    scene.setFocus(UID);
    scene.setFocus(null);
    expect(scene.focus).toBeNull();
    expect(scene.focusTeam()).toBeNull();
    scene.setFocus(Number.NaN);
    expect(scene.focus).toBeNull();
    scene.destroy();
  });

  it('a focus on a uid that is not on the wall is no team', () => {
    const scene = wall();
    scene.setFocus('gone0000');
    expect(scene.focusTeam()).toBeNull();
    scene.destroy();
  });
});

describe('member card: "#ENG-D12" links from identifier runDeliverables', () => {
  const member = { id: 'm7', teamId: UID, team: 'payments', name: 'DeveloperMarlo', role: 'member', cli: 'claude', instructions: '', model: '', credential: 'default' } as const;
  const card = (over: Record<string, unknown> = {}): AgentCard => ({
    member: { ...member }, state: 'running', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: 'ENG-S7',
    runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [],
    runDeliverables: ['ENG-D12', 'ENG-D15'], ...over,
  } as unknown as AgentCard);
  const Screen = defineComponent({ setup: () => () => h('div') });
  const pane = (c: AgentCard) => keep(mount(MemberPane, { props: { card: c, api: api() } as any, global: { stubs: { TerminalScreen: Screen } } }));

  it('shows one link per identifier, and a click opens it for the member\'s team uid', async () => {
    const w = pane(card());
    const links = w.findAll('[data-test=agent-run-deliverable]');
    expect(links.map((l) => l.text())).toEqual(['#ENG-D12', '#ENG-D15']);
    expect(links.map((l) => l.attributes('data-id'))).toEqual(['ENG-D12', 'ENG-D15']);
    await links[1].trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: UID, deliverable: 'ENG-D15' });
  });

  it('drops anything that is not a deliverable identifier, and repeats', () => {
    const w = pane(card({ runDeliverables: ['eng-d12', 'ENG-D12', 'ENG-3', 'ENG-S7', 12, 0, '', null] }));
    expect(w.findAll('[data-test=agent-run-deliverable]').map((l) => l.text())).toEqual(['#ENG-D12']);
  });

  it('shows none while the member is not running', () => {
    expect(pane(card({ state: 'idle' })).find('[data-test=agent-run-deliverables]').exists()).toBe(false);
  });
});
