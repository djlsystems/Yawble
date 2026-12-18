// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import {
  closeHostRun, hostBusy, hostCountChips, hostRunChip, hostRunsNow, hostRunTitle, hostWaitLine, hostWaitOf, openRunId, setHostRuns, teamHostRuns,
} from '../../src/renderer/src/hostRuns';
import { teamState } from '../../src/renderer/src/teamState';
import { categoryLabel, categoryVar, closeTimeline, openTimeline, TimeCategories } from '../../src/renderer/src/timeline/time';
import { membersReader } from '../../src/renderer/src/monitor/readMembers';
import { hostTasksOf, type HostTask } from '../../src/shared/hostTasks';
import HostRunChips from '../../src/renderer/src/components/HostRunChips.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import MemberPane from '../../src/renderer/src/components/MemberPane.vue';
import TeamStateChip from '../../src/renderer/src/components/TeamStateChip.vue';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import TasksPanel from '../../src/renderer/src/components/TasksPanel.vue';
import TimelineDialog from '../../src/renderer/src/timeline/TimelineDialog.vue';
import { resetMemberViews } from '../../src/renderer/src/memberPaneView';
import type { AgentCard, TaskRun, TeamSummary, Timeline } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A host run (a program run on this computer for a team) shows as activity: the team header's counts, the sidebar's
// busy dot, chips on the team page, Monitor and Board that open its live view, the member waiting on it, and the
// Timeline's own bucket. Fakes only: a scripted core; nothing runs.

const MIN = 60_000;
const ago = (ms: number) => new Date(Date.now() - ms).toISOString();
const run = (over: Partial<HostTask> = {}): HostTask => ({
  task: 'test-ref', team: 'Yawble Ops', teamId: 'tm3', runId: 59, startedAt: ago(6 * MIN + 5_000), script: null,
  state: 'running', values: null, requestedBy: 'Yawble Ops/Manager', waitsFor: null, member: 'Manager', deliverable: 12, ...over,
});
const team = (over: Partial<TeamSummary> = {}): TeamSummary =>
  ({ id: 'tm3', name: 'Yawble Ops', repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, ...over } as TeamSummary);

function fakeApi(answers: Record<string, (p: any) => unknown> = {}) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

const mounted: VueWrapper[] = [];
const keep = <T extends VueWrapper>(w: T) => { mounted.push(w); return w; };
beforeEach(() => { localStorage.clear(); resetMemberViews(); hostRunsNow.value = []; closeHostRun(); });
afterEach(() => { while (mounted.length) mounted.pop()!.unmount(); closeTimeline(); document.body.innerHTML = ''; });

describe('host run counts and words', () => {
  it('the header chips: "1 host run" and "1 queued"; queued only: "1 host run queued"; none or an older core: nothing', () => {
    expect(hostCountChips({ hostRunning: 1, hostQueued: 1 })).toEqual([{ kind: 'running', text: '1 host run' }, { kind: 'queued', text: '1 queued' }]);
    expect(hostCountChips({ hostRunning: 2 })).toEqual([{ kind: 'running', text: '2 host runs' }]);
    expect(hostCountChips({ hostQueued: 1 })).toEqual([{ kind: 'queued', text: '1 host run queued' }]);
    expect(hostCountChips({ hostQueued: 3, hostRunning: 0 })).toEqual([{ kind: 'queued', text: '3 host runs queued' }]);
    expect(hostCountChips({})).toEqual([]);
    expect(hostCountChips({ hostRunning: -1, hostQueued: Number.NaN })).toEqual([]);
  });

  it('a team with only a host run is busy (running); with only a queued one, queued; agents still come first', () => {
    expect(teamState(team({ hostRunning: 1 }))).toBe('running');
    expect(teamState(team({ hostQueued: 1 }))).toBe('queued');
    expect(teamState(team({ hostQueued: 1, waiting: 1 }))).toBe('waiting');
    expect(teamState(team())).toBe('idle');
    expect(hostBusy(team({ hostQueued: 1 }))).toBe(true);
    expect(hostBusy(team())).toBe(false);
  });

  it('a chip names the run, its task and its time; a queued one what it waits behind; with the team on a page of every team', () => {
    const now = Date.parse('2026-12-05T10:06:30Z');
    expect(hostRunChip(run({ startedAt: '2026-12-05T10:00:00Z' }), now)).toBe('Run #59 · test-ref · 6m');
    expect(hostRunChip(run({ runId: 60, task: 'build', state: 'queued', waitsFor: 59 }), now)).toBe('Run #60 · build · queued behind #59');
    expect(hostRunChip(run({ runId: 60, state: 'queued' }), now)).toBe('Run #60 · test-ref · queued');
    expect(hostRunChip(run({ startedAt: '' }), now)).toBe('Run #59 · test-ref · running');
    expect(hostRunChip(run({ startedAt: '2026-12-05T10:00:00Z' }), now, true)).toBe('Run #59 · Yawble Ops · test-ref · 6m');
    expect(hostRunTitle(run({ values: { commit: '1a2b3c4' } }))).toBe('Run #59 (test-ref, commit 1a2b3c4), of Yawble Ops, asked by Manager, in deliverable 12. Click to see its log live.');
    expect(hostRunTitle(run({ requestedBy: null, member: null, deliverable: null, team: null }))).toBe('Run #59 (test-ref), asked by you. Click to see its log live.');
  });

  it('the member line: "waiting on host run #59 (test-ref, 6m)"; queued: "(build, queued)"; not while the member runs', () => {
    const now = Date.parse('2026-12-05T10:06:30Z');
    const w = { runId: 59, task: 'test-ref', startedAt: '2026-12-05T10:00:00Z', state: 'running' as const };
    expect(hostWaitLine(w, now)).toBe('waiting on host run #59 (test-ref, 6m)');
    expect(hostWaitLine({ ...w, runId: 60, task: 'build', state: 'queued' }, now)).toBe('waiting on host run #60 (build, queued)');
    expect(hostWaitOf({ state: 'idle', waitingOnHostRun: w })).toBe(w);
    expect(hostWaitOf({ state: 'running', waitingOnHostRun: w })).toBeNull();
    expect(hostWaitOf({ state: 'idle', waitingOnHostRun: null })).toBeNull();
    expect(hostWaitOf({ state: 'idle' })).toBeNull();
  });

  it('the overview\'s member and deliverable are read; the runs of one team; an unread list (null) keeps what shows', () => {
    const [r] = hostTasksOf({ hostTasks: [{ task: 'test-ref', runId: 59, teamId: 'tm3', member: ' Manager ', deliverable: 12 }] })!;
    expect(r).toMatchObject({ member: 'Manager', deliverable: 12 });
    expect(hostTasksOf({ hostTasks: [{ task: 't', member: 5, deliverable: 'x' }] })![0]).toMatchObject({ member: null, deliverable: null });
    setHostRuns([run(), run({ runId: 70, teamId: 'tm4' })]);
    expect(teamHostRuns(hostRunsNow.value, 'tm3').map((x) => x.runId)).toEqual([59]);
    expect(teamHostRuns(hostRunsNow.value, null)).toEqual([]);
    setHostRuns(null);
    expect(hostRunsNow.value.length).toBe(2);
    setHostRuns([]);
    expect(hostRunsNow.value).toEqual([]);
  });
});

describe('chips that open the live view', () => {
  it('a click opens that run; the task name is plain text, never markup', async () => {
    const evil = '<img src=x onerror="window.__pwned=1"><b>x</b>';
    const w = keep(mount(HostRunChips, { props: { runs: [run(), run({ runId: 60, task: evil, state: 'queued', waitsFor: 59 })] } }));
    expect(w.get('[data-test="host-run-59"]').text()).toBe('Run #59 · test-ref · 6m');
    expect(w.get('[data-test="host-run-60"]').text()).toBe(`Run #60 · ${evil} · queued behind #59`);
    expect(w.find('img').exists()).toBe(false);
    expect(w.find('b').exists()).toBe(false);
    await w.get('[data-test="host-run-60"]').trigger('click');
    expect(openRunId.value).toBe(60);
  });

  it('no runs: nothing shows', () => {
    const w = keep(mount(HostRunChips, { props: { runs: [] } }));
    expect(w.find('[data-test="host-runs"]').exists()).toBe(false);
  });
});

describe('the sidebar team row', () => {
  const sidebar = (teams: TeamSummary[]) => keep(mount(Sidebar, {
    props: { view: 'teams', conversations: [], teams, conversationId: null, teamId: null, slots: { running: 0, limit: 4, queued: 0 }, remote: false } as any,
  }));

  it('shows busy while only a host run goes, with its count named', () => {
    const w = sidebar([team({ hostRunning: 1 })]);
    const dot = w.get('[data-test="team-dot"]');
    expect(dot.classes()).toContain('busy');
    expect(dot.attributes('data-state')).toBe('running');
    expect(dot.attributes('title')).toBe('Running · 1 host run');
    expect(w.get('[data-test="team-host"]').text()).toBe('1');
    expect(w.find('[data-test="team-running"]').exists()).toBe(false);
  });

  it('queued only: busy too, the dot says Queued', () => {
    const w = sidebar([team({ hostQueued: 1 })]);
    const dot = w.get('[data-test="team-dot"]');
    expect(dot.classes()).toContain('busy');
    expect(dot.attributes('data-state')).toBe('queued');
    expect(w.get('[data-test="team-host"]').attributes('title')).toBe('1 host run queued');
  });

  it('nothing going (or an older core): idle, no host pill', () => {
    const w = sidebar([team()]);
    expect(w.get('[data-test="team-dot"]').classes()).not.toContain('busy');
    expect(w.find('[data-test="team-host"]').exists()).toBe(false);
  });

  it('the state chip says Running for a team with only a host run', () => {
    const w = keep(mount(TeamStateChip, { props: { team: team({ hostRunning: 1 }) } }));
    expect(w.text()).toBe('Running');
  });
});

describe('the team page', () => {
  function page(t: TeamSummary, cards: AgentCard[] = []) {
    const { api } = fakeApi({ 'teams.agents': () => cards, 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.bottleneck': () => ({ bottleneck: null }) });
    return keep(mount(TeamView, { props: { team: t, api, pollMs: 100000 }, global: { stubs: { TaskAskCard: true, TeamSyncBanner: true } } }));
  }

  it('the header says "1 host run" and "1 queued" next to the agents, and lists the team\'s runs as chips', async () => {
    hostRunsNow.value = [run(), run({ runId: 60, task: 'build', state: 'queued', waitsFor: 59 }), run({ runId: 70, teamId: 'tm4', team: 'Other' })];
    const w = page(team({ hostRunning: 1, hostQueued: 1 }));
    await flushPromises();
    expect(w.get('[data-test="kpi-host-running"]').text()).toBe('· 1 host run');
    expect(w.get('[data-test="kpi-host-queued"]').text()).toBe('· 1 queued');
    expect(w.get('[data-test="team-title"]').text()).toContain('0 running · 0 queued · 1 host run · 1 queued');
    const chips = w.get('[data-test="team-host-runs"]');
    expect(chips.findAll('button').map((b) => b.text())).toEqual(['Run #59 · test-ref · 6m', 'Run #60 · build · queued behind #59']);
    await chips.get('[data-test="host-run-59"]').trigger('click');
    expect(openRunId.value).toBe(59);
  });

  it('queued only: "1 host run queued", no running chip', async () => {
    hostRunsNow.value = [run({ runId: 60, state: 'queued' })];
    const w = page(team({ hostQueued: 1 }));
    await flushPromises();
    expect(w.find('[data-test="kpi-host-running"]').exists()).toBe(false);
    expect(w.get('[data-test="kpi-host-queued"]').text()).toBe('· 1 host run queued');
    expect(w.get('[data-test="team-page-state"]').text()).toBe('Queued');
  });

  it('no host runs: the header and the page are as before', async () => {
    const w = page(team());
    await flushPromises();
    expect(w.find('[data-test^="kpi-host-"]').exists()).toBe(false);
    expect(w.find('[data-test="team-host-runs"]').exists()).toBe(false);
  });
});

describe('a member waiting on its host run', () => {
  const card = (over: Partial<AgentCard> = {}): AgentCard => ({
    member: { id: 7, teamId: 'tm3', team: 'Yawble Ops', name: 'Manager', role: 'manager', cli: 'claude', instructions: '', model: '', credential: 'default' } as any,
    state: 'idle', queuePosition: null, queueLength: 0, queuedInstructions: 0, statusLine: null, runId: null,
    runStartedAt: null, lastRunState: null, lastRunReason: null, net: 'model + bus', wallTimeout: '2 h', loosened: [], policyProblems: [], ...over,
  } as AgentCard);
  const wait = { runId: 59, task: 'test-ref', startedAt: ago(6 * MIN + 5_000), state: 'running' as const };
  const api = { call: async () => ({}), onEvent: () => () => {} } as unknown as YawbleApi;
  const pane = (c: AgentCard) => keep(mount(MemberPane, { props: { card: c, api }, global: { stubs: { TerminalApp: true, FolderAsks: true } } }));

  it('says "waiting on host run #59 (test-ref, 6m)" instead of idle; a click opens the run', async () => {
    const w = pane(card({ waitingOnHostRun: wait }));
    expect(w.get('[data-test="agent-face-state"]').text()).toBe('Waiting on a host run');
    const line = w.get('[data-test="agent-host-run-wait"]');
    expect(line.text()).toBe('waiting on host run #59 (test-ref, 6m)');
    await line.trigger('click');
    expect(openRunId.value).toBe(59);
  });

  it('queued: "waiting on host run #60 (build, queued)"', () => {
    const w = pane(card({ waitingOnHostRun: { runId: 60, task: 'build', startedAt: ago(MIN), state: 'queued' } }));
    expect(w.get('[data-test="agent-host-run-wait"]').text()).toBe('waiting on host run #60 (build, queued)');
  });

  it('a member that runs, or has no run going, shows as before', () => {
    const running = pane(card({ state: 'running', waitingOnHostRun: wait }));
    expect(running.find('[data-test="agent-host-run-wait"]').exists()).toBe(false);
    expect(running.get('[data-test="agent-face-state"]').text()).toBe('Running');
    const idle = pane(card());
    expect(idle.find('[data-test="agent-host-run-wait"]').exists()).toBe(false);
    expect(idle.get('[data-test="agent-face-state"]').text()).toBe('Idle');
  });

  it('a member with a question keeps "Waiting on you"; the run is still named', () => {
    const w = pane(card({ attention: 'decision', decisionId: 4, waitingOnHostRun: wait }));
    expect(w.get('[data-test="agent-face-state"]').text()).not.toBe('Waiting on a host run');
    expect(w.get('[data-test="agent-host-run-wait"]').text()).toBe('waiting on host run #59 (test-ref, 6m)');
  });

  it('the Monitor\'s wall says the same line under an idle member, and the agent\'s own line otherwise', async () => {
    const cards = [card({ waitingOnHostRun: wait, statusLine: 'old line' }), card({ member: { ...card().member, id: 8, name: 'DeveloperAda', role: 'member' }, statusLine: 'Writing tests' })];
    const { api: core } = fakeApi({ 'monitor.snapshot': () => [{ id: 'tm3', members: cards }] });
    const [t] = await membersReader(core)([team()]);
    expect(t.members.map((m) => m.statusLine)).toEqual(['waiting on host run #59 (test-ref, 6m)', 'Writing tests']);
  });
});

describe('the Board', () => {
  it('In Progress shows the host runs of the team and member filtered to; a click opens the run', async () => {
    const lanes = [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }];
    const hostTasks = [run(), run({ runId: 70, team: 'Other', teamId: 'tm4', member: 'DeveloperAda', task: 'build' })];
    const { api } = fakeApi({
      'board.list': () => ({ lanes, cards: [], teams: [{ id: 3, name: 'Yawble Ops' }, { id: 4, name: 'Other' }] }),
      'app.overview': () => ({ slots: { running: 0, limit: 4, queued: 0 }, teams: [], hostTasks }),
    });
    const w = keep(mount(BoardView, { props: { api, pollMs: 60_000 } }));
    await flushPromises();
    const box = () => w.find('[data-test="lane-in-progress"] [data-test="board-host-runs"]');
    expect(box().findAll('button').map((b) => b.text())).toEqual(['Run #59 · Yawble Ops · test-ref · 6m', 'Run #70 · Other · build · 6m']);
    await w.get('[data-test="board-team"]').setValue('Other');
    expect(box().findAll('button').map((b) => b.text())).toEqual(['Run #70 · build · 6m']);
    await w.get('[data-test="board-team"]').setValue('');
    await w.get('[data-test="board-member"]').setValue('Manager');
    expect(box().findAll('button').map((b) => b.attributes('data-test'))).toEqual(['host-run-59']);
    await box().get('[data-test="host-run-59"]').trigger('click');
    expect(openRunId.value).toBe(59);
  });
});

describe('Settings > Programs Recent runs', () => {
  it('a run\'s details open its live view', async () => {
    const r = { id: 59, task: 'test-ref', teamId: 'tm3', state: 'running', startedAt: '2026-12-05T10:00:00Z', endedAt: null, commit: null, headAfter: null, definitionHash: null,
      filesHash: null, program: 'npm', exitCode: null, timedOut: false, killedBy: null, outputBytes: 0, truncated: false, logPath: null, dirtyAfter: null, askId: null,
      requestedBy: 'Yawble Ops/Manager', missingEnv: null } as TaskRun;
    const { api } = fakeApi({ 'tasks.list': () => ({ tasks: [], repos: ['main'] }), 'tasks.runs': () => [r], 'tasks.asks': () => [] });
    const w = keep(mount(TasksPanel, { props: { api, teams: [team()] } }));
    await flushPromises();
    await w.get('[data-test="task-run-59"]').trigger('click');
    const live = w.get('[data-test="run-live"]');
    expect(live.text()).toBe('Watch it live');
    await live.trigger('click');
    expect(openRunId.value).toBe(59);
    expect(w.get('[data-test="task-run-59"] [data-test="run-state"]').text()).toBe('running');
  });
});

describe('the Timeline: waiting on a host run', () => {
  it('has its own label and colour, after Waiting for a slot', () => {
    expect(categoryLabel('waiting-on-host-run')).toBe('Waiting on a host run');
    expect(categoryVar('waiting-on-host-run')).toBe('var(--tl-waiting-on-host-run)');
    const ids = TimeCategories.map((c) => c.id);
    expect(ids.indexOf('waiting-on-host-run')).toBe(ids.indexOf('waiting-for-slot') + 1);
  });

  it('the dialog\'s breakdown shows the bucket with the run named, and the run waited on longest opens its live view', async () => {
    const H = 3600_000;
    const t0 = '2026-12-05T08:00:00Z', t1 = '2026-12-05T09:00:00Z', t2 = '2026-12-05T10:00:00Z';
    const timeline: Timeline = {
      time: {
        createdAt: t0, startedAt: t0, endedAt: t2, endedHow: 'completed', open: false, overallMs: 2 * H, rebuilt: false,
        breakdown: [{ category: 'agent-working', ms: H }, { category: 'waiting-on-host-run', ms: H }],
        hostRunWait: { runId: 59, task: 'test-ref', ms: H, text: 'waiting on host run #59 (test-ref)' },
      },
      rows: [{ card: 1, member: 'Manager', title: 'Run the tests', bands: [{ category: 'agent-working', start: t0, end: t1 }, { category: 'waiting-on-host-run', start: t1, end: t2 }] } as any],
      summary: [{ category: 'agent-working', start: t0, end: t1 }, { category: 'waiting-on-host-run', start: t1, end: t2 }] as any,
      markers: [],
    };
    const { api } = fakeApi({ 'timeline.get': () => timeline });
    const w = keep(mount(TimelineDialog, { props: { api }, attachTo: document.body }));
    openTimeline({ kind: 'deliverable', id: 'ENG-D12', title: 'Tests' });
    await flushPromises();
    const row = document.body.querySelector('[data-test="timeline-breakdown-row"][data-category="waiting-on-host-run"]')!;
    expect(row.textContent).toContain('Waiting on a host run · run #59 (test-ref)');
    expect(document.body.querySelector('[data-test="timeline-legend"]')!.textContent).toContain('Waiting on a host run');
    const longest = document.body.querySelector('[data-test="timeline-host-run-wait"]')!;
    expect(longest.textContent).toContain('Host run waited on longest: run #59 (test-ref) (1h 00m 00s)');
    (document.body.querySelector('[data-test="timeline-host-run-open"]') as HTMLElement).click();
    expect(openRunId.value).toBe(59);
    void w;
  });
});
