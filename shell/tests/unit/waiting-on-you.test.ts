// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import TeamMembers from '../../src/renderer/src/components/TeamMembers.vue';
import { alertKindSays, blockedMembersByTeam, teamWaitsOnYou, waitsOnYou } from '../../src/renderer/src/teamAlerts';
import type { NeedsYouBlocked, Overview, TeamAlert } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// "Waiting on you": the team header, the bell row and the member tile say it when the next move is the person's.

const alert = (kind: string, n = 1): TeamAlert => ({ kind, title: `${kind} item`, team: `Team ${n}`, teamId: `tm${n}`, at: null });

describe('which alerts are the person\'s move', () => {
  it.each(['question', 'blocked', 'stalled'])('%s waits on you', (kind) => expect(waitsOnYou({ kind })).toBe(true));
  it.each(['approval', 'host', 'tool', 'folder', 'sync', 'kernelMemoryHold'])('%s does not carry the mark', (kind) => expect(waitsOnYou({ kind })).toBe(false));
  it('a blocked alert is named', () => expect(alertKindSays('blocked')).toBe('Blocked on you'));
});

describe('the team header', () => {
  it('uses the core\'s flag when it sends one, true or false', () => {
    expect(teamWaitsOnYou({ id: 'tm1', waitingOnYou: true }, [])).toBe(true);
    expect(teamWaitsOnYou({ id: 'tm1', waitingOnYou: false }, [alert('question')])).toBe(false);
  });
  it('from a core without the flag, reads the team\'s own alerts of the waiting kinds', () => {
    expect(teamWaitsOnYou({ id: 'tm1' }, [alert('stalled')])).toBe(true);
    expect(teamWaitsOnYou({ id: 'tm1' }, [alert('stalled', 2)])).toBe(false);
    expect(teamWaitsOnYou({ id: 'tm1' }, [alert('host')])).toBe(false);
    expect(teamWaitsOnYou({ id: 'tm1' }, [])).toBe(false);
  });
});

describe('the bell', () => {
  it('marks the rows that wait on you and not the others', async () => {
    const w = mount(AlertBell, { props: { alerts: [alert('blocked'), alert('host'), alert('stalled'), alert('question')], api: null }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const rows = w.findAll('[data-test=alert-row]');
    expect(rows.map((r) => r.find('[data-test=alert-waiting]').exists())).toEqual([true, false, true, true]);
    expect(rows[0].get('[data-test=alert-waiting]').text()).toBe('Waiting on you');
    w.unmount();
  });
});

describe('blockedMembersByTeam', () => {
  const b = (teamId: string, member: string): NeedsYouBlocked => ({ kind: 'blocked', team: 't', teamId, deliverable: 'ENG-D1', deliverableTitle: 'D', member, ask: 'a', links: [], at: '2026-01-01T00:00:00Z', actions: ['reply'] });
  it('groups the blocked entries\' members by team', () => {
    const o = { blocked: [b('tm1', 'Manager'), b('tm2', 'Ana'), b('tm1', 'Bo')] } as unknown as Overview;
    expect(blockedMembersByTeam(o)).toEqual({ tm1: ['Manager', 'Bo'], tm2: ['Ana'] });
  });
  it('is empty for no overview and for a core without blocked', () => {
    expect(blockedMembersByTeam(null)).toEqual({});
    expect(blockedMembersByTeam({ teams: [] } as unknown as Overview)).toEqual({});
  });
});

describe('the member tile', () => {
  const card = (name: string, attention?: string) => ({ member: { id: name, name, team: 'T', role: 'member', cli: 'claude' }, state: 'idle', attention, statusLine: null });
  const api = (cards: unknown[]) => ({ remote: false, call: vi.fn(async () => cards) }) as unknown as YawbleApi;

  it('says Waiting on you for a member with an open question and for one a blocked entry names', async () => {
    const w = mount(TeamMembers, { props: { teamId: 'tm1', api: api([card('Ana', 'decision'), card('Bo'), card('Cy')]), fallback: 'x', waitingOn: ['Cy'] } });
    await flushPromises();
    const tiles = w.findAll('[data-test=team-member]');
    expect(tiles.map((t) => t.attributes('data-waiting-on-you'))).toEqual(['true', undefined, 'true']);
    expect(tiles[0].attributes('title')).toContain('Waiting on you');
    expect(tiles[2].attributes('title')).toContain('Waiting on you');
    expect(tiles[1].attributes('title')).not.toContain('Waiting on you');
  });
});
