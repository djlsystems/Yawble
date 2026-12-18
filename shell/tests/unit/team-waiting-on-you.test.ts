// @vitest-environment happy-dom
// A team whose member has an open needs_decision reads "Waiting on you" in the team header chip,
// the team list card and the sidebar dot, and the embed sends dot 'waiting'. The teams are fed in the shape the core's
// teams.list / app.overview really serializes TeamSummary (camelCase, every field: id, name, repoPath, members, running,
// queued, paused, archived, deliverableExpiryDays, waiting), plus an older core's shape with no 'waiting' at all.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import App from '../../src/renderer/src/App.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import TeamStateChip from '../../src/renderer/src/components/TeamStateChip.vue';
import { buildNav, type EmbedNavState } from '../../src/renderer/src/embed';
import { teamWaitsOnYou } from '../../src/renderer/src/teamAlerts';
import { holdOfLimitWait, localResetTime } from '../../src/renderer/src/usageHolds';
import type { TeamAlert, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

enableAutoUnmount(afterEach);

/** TeamSummary as System.Text.Json writes the core record (camelCase, all fields). */
const core = (n: number, name: string, o: { running?: number; queued?: number; paused?: boolean; waiting?: number } = {}) =>
  ({ id: `tm${n}`, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, deliverableExpiryDays: 3, waiting: 0, ...o });
/** An older core: no 'waiting' field. */
const older = (id: number, name: string) => {
  const { waiting: _w, ...rest } = core(id, name);
  return rest;
};

const teams = [
  core(1, 'asking', { waiting: 1 }),
  core(2, 'busy', { waiting: 1, running: 1 }),
  core(3, 'quiet', { waiting: 0 }),
  older(4, 'old'),
  core(5, 'held', { waiting: 2, paused: true }),
  core(6, 'lined', { waiting: 1, queued: 2 }),
  core(7, 'pausedOnly', { paused: true }),
];
const states = ['waiting', 'running', 'idle', 'idle', 'waiting', 'waiting', 'paused'];
const labels = ['Waiting on you', 'Running', 'Idle', 'Idle', 'Waiting on you', 'Waiting on you', 'Paused'];

const api = (): YawbleApi => ({
  getInfo: async () => { throw new Error('no'); },
  getAvailableBackends: async () => [],
  call: async (method: string) => {
    switch (method) {
      case 'app.overview': return { slots: { running: 1, limit: 8, queued: 2 }, teams } as any;
      case 'teams.list': return teams as any;
      case 'link.status': return { state: 'off', viewers: [] } as any;
      default: return [] as any;
    }
  },
  onEvent: () => () => {},
  openTerminal: async () => {},
} as unknown as YawbleApi);

describe('the app reads a waiting team as Waiting on you', () => {
  it('sidebar dots, team list cards and each team header chip', async () => {
    const w = mount(App, { props: { api: api(), pollMs: 60_000 } });
    await flushPromises();

    const dots = w.findAll('[data-test=team-item] .dot');
    expect(dots.map((d) => d.attributes('data-state'))).toEqual(states);
    expect(dots.map((d) => d.attributes('title'))).toEqual(labels);

    await w.get('[data-test=nav-teams]').trigger('click');
    // The Teams page is fetched when first opened, so its cards appear a moment after the click.
    await vi.waitFor(() => expect(w.findAll('[data-test=team-card]').length).toBe(teams.length));
    const cards = w.findAll('[data-test=team-card]');
    expect(cards.map((c) => c.attributes('data-state'))).toEqual(states);
    expect(cards.map((c) => c.classes().find((k) => k.startsWith('is-')))).toEqual(states.map((s) => `is-${s}`));
    expect(cards.map((c) => c.get('[data-test=team-state]').text())).toEqual(labels);

    for (let i = 0; i < teams.length; i++) {
      await w.findAll('[data-test=team-item]')[i].trigger('click');
      await vi.waitFor(() => expect(w.find('[data-test=team-page-state]').text()).toBe(labels[i]));
      const chip = w.get('[data-test=team-page-state]');
      expect([teams[i].name, chip.text(), chip.attributes('data-state')]).toEqual([teams[i].name, labels[i], states[i]]);
      expect(chip.classes()).toContain(`is-${states[i]}`);
    }
  });

  it('TeamStateChip: waiting 1 -> Waiting on you, no pulse; running wins; 0 or absent -> Idle', () => {
    const chip = (t: Partial<TeamSummary>) => mount(TeamStateChip, { props: { team: { running: 0, queued: 0, ...t } as any } });
    const a = chip(core(1, 'a', { waiting: 1 }));
    expect([a.text(), a.attributes('data-state'), a.classes().includes('is-waiting'), a.find('.pulse').exists()])
      .toEqual(['Waiting on you', 'waiting', true, false]);
    const b = chip(core(1, 'b', { waiting: 3, running: 1 }));
    expect([b.text(), b.attributes('data-state'), b.find('.pulse').exists()]).toEqual(['Running', 'running', true]);
    expect(chip(core(1, 'c')).text()).toBe('Idle');
    expect(chip(older(1, 'd')).text()).toBe('Idle');
    expect(chip(core(1, 'e', { waiting: 1, paused: true, queued: 4 })).text()).toBe('Waiting on you');
  });

  it('a timed limit wait alone is not Waiting on you; another Needs you item, or an untimed limit\'s question, still is', () => {
    const limitWait = { resumesAt: '2026-12-16T19:55:00Z', resetKnown: true, agent: 'claude', members: ['DeveloperMarlo'] };
    const stall: TeamAlert = { kind: 'stalled', team: 'payments', teamId: 'tm1', at: null, title: 'deliverable 3 stalled' };
    const question: TeamAlert = { kind: 'question', team: 'payments', teamId: 'tm1', at: null, title: 'Which one?' };
    // The core's flag (app.overview) decides when it is sent: it already leaves out a stall during a timed limit wait.
    expect(teamWaitsOnYou({ id: 'tm1', waitingOnYou: false, limitWait }, [stall])).toBe(false);
    expect(teamWaitsOnYou({ id: 'tm1', waitingOnYou: true, limitWait }, [])).toBe(true);
    // Without the flag: a stall alone during a timed wait is not the person's move ...
    expect(teamWaitsOnYou({ id: 'tm1', limitWait }, [stall])).toBe(false);
    // ... another Needs you item is ...
    expect(teamWaitsOnYou({ id: 'tm1', limitWait }, [stall, question])).toBe(true);
    expect(teamWaitsOnYou({ id: 'tm1', limitWait }, [{ ...question, kind: 'blocked' }])).toBe(true);
    // ... and with no timed wait (limitWait null: an untimed limit asks a question) the stall counts as before.
    expect(teamWaitsOnYou({ id: 'tm1', limitWait: null }, [stall])).toBe(true);
    expect(teamWaitsOnYou({ id: 'tm1', limitWait: null }, [question])).toBe(true);
    // Another team's stall never counts.
    expect(teamWaitsOnYou({ id: 'tm2' }, [stall])).toBe(false);
  });

  it('the header chip reads the core\'s limitWait in local time when no hold was read', () => {
    const hold = holdOfLimitWait({ resumesAt: '2026-12-16T19:55:00Z', resetKnown: true, agent: 'claude', members: ['DeveloperMarlo'] }, 'payments');
    expect(hold).not.toBeNull();
    const w = mount(TeamStateChip, { props: { team: core(1, 'payments') as any, hold } });
    expect(w.text()).toBe(`Waiting: Claude Code usage limit, resumes ${localResetTime('2026-12-16T19:55:00Z')}`);
    expect(w.text()).not.toContain('UTC');
    expect(w.attributes('data-state')).toBe('limit');
    expect(holdOfLimitWait(null, 'payments')).toBeNull();
    expect(holdOfLimitWait(undefined, 'payments')).toBeNull();
    // A running team keeps Running.
    expect(mount(TeamStateChip, { props: { team: core(1, 'p', { running: 1 }) as any, hold } }).text()).toBe('Running');
  });

  it('embed: buildNav sends dot waiting, the same as Sidebar.vue draws', () => {
    const s: EmbedNavState = {
      view: 'teams', conversations: [], teams: teams as unknown as TeamSummary[], conversationId: null, teamId: 'tm1',
      slots: { running: 1, limit: 8, queued: 2 }, readOnly: false, removing: null, openDeliverables: 0,
    };
    const nav = buildNav(s);
    expect(nav.teams.map((t) => t.dot)).toEqual(states);
    // Waiting carries no running badge.
    expect(nav.teams[0].badge).toBeNull();
    const side = mount(Sidebar, { props: { ...s, remote: true } as any });
    expect(side.findAll('[data-test=team-item] .dot').map((d) => d.attributes('data-state'))).toEqual(nav.teams.map((t) => t.dot));
    // The wire form is JSON: 'waiting' survives it.
    expect(JSON.parse(JSON.stringify(nav)).teams[0].dot).toBe('waiting');
  });
});
