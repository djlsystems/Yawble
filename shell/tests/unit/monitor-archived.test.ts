// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSnapshot } from '../../src/renderer/src/monitor/model';
import { membersReader } from '../../src/renderer/src/monitor/readMembers';
import { archivedTeams, isArchived, unarchivedTeams } from '../../src/renderer/src/archivedTeams';

// Archived teams never show on the Monitor (the wall, the counts, the deliverables, the spacing); paused ones do.
// The wall is a fake scene that records what setTeams is handed.
const scenes: { teams: TeamSnapshot[][] }[] = [];
vi.mock('../../src/renderer/src/monitor/scene', async (orig) => {
  const real = await orig<typeof import('../../src/renderer/src/monitor/scene')>();
  class FakeScene {
    model: unknown; onHover?: unknown; onPick?: unknown; onOpenDeliverable?: unknown; effects: unknown[] = [];
    teams: TeamSnapshot[][] = [];
    constructor() { scenes.push(this); }
    setTeams(t: TeamSnapshot[]) { this.teams.push(t); }
    setPinned() {} setLayout() {} setUsageHolds() {} setPicked() {} destroy() {} fit() {} clearFiles() {}
  }
  return { ...real, MonitorScene: FakeScene };
});
const { default: MonitorView } = await import('../../src/renderer/src/monitor/MonitorView.vue');

type T = { id: string; name: string; repoPath: null; members: number; running: number; queued: number; paused?: boolean; archived?: boolean };
let teams: T[] = [];
const card = (id: number, name: string, state: string) => ({
  member: { id, name, role: 'member', cli: 'claude' }, state, queuedInstructions: 0, statusLine: null,
});
const membersOf: Record<string, unknown[]> = {
  tm1: [card(11, 'Ines', 'running')],
  tm2: [card(21, 'Omar', 'idle')],
  tm3: [card(31, 'Zed', 'running'), card(32, 'Yan', 'running')],
};
let deliverablesAsked: string[] = [];
let snapshotAnswers = true;
function api(): YawbleApi {
  return {
    call: async (method: string, args?: { teamId?: string }) => {
      switch (method) {
        case 'app.overview': return { slots: { running: 0, limit: 8, queued: 0 }, teams } as any;
        // The core's snapshot answers every team, archived or not: the shell leaves the archived ones out.
        case 'monitor.snapshot': if (!snapshotAnswers) throw new Error('unknown method'); return teams.map((t) => ({ id: t.id, members: membersOf[t.id] })) as any;
        case 'teams.agents': return membersOf[args!.teamId!] as any;
        case 'bus.deliverables': deliverablesAsked.push(args!.teamId!); return [] as any;
        case 'monitor.messages': return { end: 0, messages: [] } as any;
        case 'monitor.steps': return { end: 0, pending: false, steps: [] } as any;
        default: return [] as any;
      }
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
}
const settle = async (n = 6) => { for (let i = 0; i < n; i++) await flushPromises(); };
const mounted: VueWrapper[] = [];
const names = (s: { teams: TeamSnapshot[][] }) => (s.teams.at(-1) ?? []).map((t) => t.name);

beforeEach(() => {
  localStorage.clear(); document.body.innerHTML = ''; scenes.length = 0; deliverablesAsked = []; snapshotAnswers = true;
  teams = [
    { id: 'tm1', name: 'payments', repoPath: null, members: 1, running: 1, queued: 0 },
    { id: 'tm2', name: 'resting', repoPath: null, members: 1, running: 0, queued: 0, paused: true },
    { id: 'tm3', name: 'old', repoPath: null, members: 2, running: 2, queued: 0, archived: true },
  ];
  HTMLCanvasElement.prototype.getContext = (() => ({})) as any;
});
afterEach(() => { for (const w of mounted.splice(0)) w.unmount(); });

describe('the archived rule', () => {
  it('is the archived flag; a team without it (an older core) is not archived', () => {
    expect(isArchived({ archived: true })).toBe(true);
    expect(isArchived({ archived: false })).toBe(false);
    expect(isArchived({})).toBe(false);
    const list = [{ id: 'tm1' }, { id: 'tm2', archived: true }, { id: 'tm3', archived: false }];
    expect(unarchivedTeams(list).map((t) => t.id)).toEqual(['tm1', 'tm3']);
    expect(archivedTeams(list).map((t) => t.id)).toEqual(['tm2']);
  });
});

describe('membersReader', () => {
  it('leaves out archived teams and keeps paused ones, with monitor.snapshot', async () => {
    const got = await membersReader(api())(teams as any);
    expect(got.map((t) => t.name)).toEqual(['payments', 'resting']);
  });

  it('the same without monitor.snapshot (teams.agents per team): an archived team is not even asked for', async () => {
    snapshotAnswers = false;
    const a = api();
    const call = vi.spyOn(a, 'call');
    const got = await membersReader(a)(teams as any);
    expect(got.map((t) => t.name)).toEqual(['payments', 'resting']);
    expect(call.mock.calls.filter(([m]) => m === 'teams.agents').map(([, p]) => (p as { teamId: string }).teamId)).toEqual(['tm1', 'tm2']);
  });

  it('only archived teams: nothing to read', async () => {
    const got = await membersReader(api())([teams[2]] as any);
    expect(got).toEqual([]);
  });
});

describe('the Monitor view', () => {
  it('draws, counts and fetches deliverables for the live and paused teams only', async () => {
    const w = mount(MonitorView, { props: { api: api(), pollMs: 60_000 }, attachTo: document.body });
    mounted.push(w);
    await settle();
    expect(names(scenes.at(-1)!)).toEqual(['payments', 'resting']);
    // 2 teams, 2 members, 1 running: the archived team's two running members are not counted.
    expect(w.get('[data-test=monitor-counts]').text()).toContain('1 running');
    expect(w.text()).toContain('2 teams · 2 members');
    expect(deliverablesAsked).not.toContain(3);
  });

  it('an archive or unarchive while the Monitor is open shows at the next snapshot', async () => {
    const w = mount(MonitorView, { props: { api: api(), pollMs: 30 }, attachTo: document.body });
    mounted.push(w);
    await settle();
    const scene = scenes.at(-1)!;
    expect(names(scene)).toEqual(['payments', 'resting']);
    // Archive payments, unarchive old.
    teams = teams.map((t) => (t.id === 'tm1' ? { ...t, archived: true } : t.id === 'tm3' ? { ...t, archived: false } : t));
    await vi.waitFor(async () => { await settle(); expect(names(scene)).toEqual(['resting', 'old']); }, { timeout: 4000 });
    await vi.waitFor(async () => { await settle(); expect(w.text()).toContain('2 teams · 3 members'); }, { timeout: 4000 });
    expect(w.get('[data-test=monitor-counts]').text()).toContain('2 running');
  });
});
