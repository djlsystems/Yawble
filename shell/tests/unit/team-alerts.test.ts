// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import AlertMark from '../../src/renderer/src/components/AlertMark.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import { alertCounts, alertKindSays, alertsOf, alertsSay } from '../../src/renderer/src/teamAlerts';
import type { Overview, TeamAlert, TeamSummary } from '../../src/shared/coreTypes';

// What waits for the person: the bell in the title bar lists it with each one's team, and the same bell marks the
// team in the sidebar.

const team = (id: number, name: string, waiting = 0, archived = false): TeamSummary =>
  ({ id: `tm-${id}`, name, repoPath: null, members: 2, running: 0, queued: 0, waiting, archived });
const slots = { running: 0, limit: 4, queued: 0 };
const alert = (kind: string, title: string, teamName: string | null, teamId: number | null, at: string | null = new Date().toISOString()): TeamAlert =>
  ({ kind, title, team: teamName, teamId: teamId === null ? null : `tm-${teamId}`, at });

describe('what waits for the person, by team', () => {
  it('is what the core names, as it names it', () => {
    const alerts = [alert('question', 'Ship it?', 'Payments', 1), alert('host', 'api.example.com', 'Payments', 1), alert('folder', 'D:\\data', 'Billing', 2), alert('approval', 'github pr merge', null, null)];
    const overview = { slots, teams: [team(1, 'Payments', 1), team(2, 'Billing')], alerts } as Overview;
    expect(alertsOf(overview)).toEqual(alerts);
    expect(alertCounts(alerts)).toEqual({ 'tm-1': 2, 'tm-2': 1 });
  });

  it('with a core that names nothing, is each team with members waiting on a question', () => {
    const overview = { slots, teams: [team(1, 'Payments', 2), team(2, 'Billing'), team(3, 'Old', 1, true), team(4, 'Ops', 1)] } as Overview;
    expect(alertsOf(overview)).toEqual([
      { kind: 'question', team: 'Payments', teamId: 'tm-1', at: null, title: '2 members wait for your answer' },
      { kind: 'question', team: 'Ops', teamId: 'tm-4', at: null, title: 'A member waits for your answer' },
    ]);
    expect(alertsOf(null)).toEqual([]);
  });

  it('says each kind and the count in plain words', () => {
    expect(['question', 'approval', 'host', 'tool', 'folder', 'new-kind'].map(alertKindSays))
      .toEqual(['Question', 'Approval', 'Network access', 'Tool to install', 'Folder access', 'Needs you']);
    expect(alertKindSays('sync')).toBe('Team sync');
    expect([alertsSay(1), alertsSay(3)]).toEqual(['1 thing needs you', '3 things need you']);
  });
});

describe('the bell mark', () => {
  it('shows the count, and nothing when nothing waits', () => {
    const none = mount(AlertMark, { props: { count: 0 } });
    expect(none.find('[data-test=alert-mark]').exists()).toBe(false);
    const three = mount(AlertMark, { props: { count: 3 } });
    expect(three.get('[data-test=alert-count]').text()).toBe('3');
    expect(three.get('[data-test=alert-mark]').attributes('aria-label')).toBe('3 things need you');
    expect(mount(AlertMark, { props: { count: 250 } }).get('[data-test=alert-count]').text()).toBe('99+');
  });
});

describe('the title bar\'s bell', () => {
  it('is not there while nothing waits', () => {
    const w = mount(AlertBell, { props: { alerts: [] } });
    expect(w.find('[data-test=alert-bell]').exists()).toBe(false);
  });

  it('lists what waits with each one\'s team, and a chosen one is opened and the list closes', async () => {
    const alerts = [alert('question', 'Ship it?', 'Payments', 1), alert('approval', 'github pr merge', null, null)];
    const w = mount(AlertBell, { props: { alerts }, attachTo: document.body });
    expect(w.get('[data-test=alert-bell-button]').attributes('aria-label')).toBe('2 things need you');
    expect(w.get('[data-test=alert-count]').text()).toBe('2');
    expect(w.find('[data-test=alert-list]').exists()).toBe(false);

    await w.get('[data-test=alert-bell-button]').trigger('click');
    const rows = w.findAll('[data-test=alert-row]');
    expect(rows.map((r) => r.get('[data-test=alert-team]').text())).toEqual(['Payments', 'Needs you']);
    expect(rows.map((r) => r.get('[data-test=alert-title]').text())).toEqual(['Ship it?', 'github pr merge']);
    expect(rows[0].text()).toContain('Question');

    await rows[0].trigger('click');
    expect(w.emitted('open')).toEqual([[alerts[0]]]);
    expect(w.find('[data-test=alert-list]').exists()).toBe(false);
    w.unmount();
  });

  it('closes its list on Esc, on a press outside it, and when nothing waits any more', async () => {
    const alerts = [alert('question', 'Ship it?', 'Payments', 1)];
    const w = mount(AlertBell, { props: { alerts }, attachTo: document.body });
    const openList = async () => { await w.get('[data-test=alert-bell-button]').trigger('click'); expect(w.find('[data-test=alert-list]').exists()).toBe(true); };

    await openList();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await w.vm.$nextTick();
    expect(w.find('[data-test=alert-list]').exists()).toBe(false);

    await openList();
    document.body.dispatchEvent(new Event('pointerdown', { bubbles: true }));
    await w.vm.$nextTick();
    expect(w.find('[data-test=alert-list]').exists()).toBe(false);

    await openList();
    await w.setProps({ alerts: [] });
    expect(w.find('[data-test=alert-bell]').exists()).toBe(false);
    w.unmount();
  });
});

describe('a team\'s row in the sidebar', () => {
  it('wears the bell with its count while something of that team waits', () => {
    const w = mount(Sidebar, {
      props: { view: 'teams', conversations: [], teams: [team(1, 'Payments', 1), team(2, 'Billing')], conversationId: null, teamId: null, slots, remote: false, teamAlerts: { 'tm-1': 2 } },
    });
    const rows = w.findAll('[data-test=team-item]');
    expect(rows[0].get('[data-test=alert-count]').text()).toBe('2');
    expect(rows[1].find('[data-test=alert-mark]').exists()).toBe(false);
    w.unmount();
  });
});
