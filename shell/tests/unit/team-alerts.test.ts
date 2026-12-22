// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { describe, expect, it } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import AlertMark from '../../src/renderer/src/components/AlertMark.vue';
import Sidebar from '../../src/renderer/src/components/Sidebar.vue';
import { alertCounts, alertKindSays, alertSays, alertsOf, alertsSay, infoSay, isInfo, waitsOnYou } from '../../src/renderer/src/teamAlerts';
import type { Overview, TeamAlert, TeamSummary } from '../../src/shared/coreTypes';

// What waits for the person: the bell in the title bar lists it with each one's team, and the same bell marks the
// team in the sidebar.

const team = (id: number, name: string, waiting = 0, archived = false): TeamSummary =>
  ({ id: `tm-${id}`, name, repoPath: null, members: 2, running: 0, queued: 0, waiting, archived });
const slots = { running: 0, limit: 4, queued: 0 };
const alert = (kind: string, title: string, teamName: string | null, teamId: number | null, at: string | null = new Date().toISOString()): TeamAlert =>
  ({ kind, title, team: teamName, teamId: teamId === null ? null : `tm-${teamId}`, at });
const info = (title: string, outcome: TeamAlert['outcome'], teamName: string | null = 'Payments', teamId: number | null = 1): TeamAlert =>
  ({ ...alert('package', title, teamName, teamId), info: true, outcome });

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
    expect([infoSay(1), infoSay(2)]).toEqual(['1 notification', '2 notifications']);
  });

  it('names an info item by how it ended, and it never waits on the person', () => {
    expect([info('x', 'done'), info('x', 'failed'), info('x', null), info('x', undefined)].map(alertSays)).toEqual(['Done', 'Failed', 'Info', 'Info']);
    expect(alertSays({ kind: 'question' })).toBe('Question');
    expect(alertSays({ kind: 'new-kind' })).toBe('Needs you');
    expect(waitsOnYou({ kind: 'question', info: true })).toBe(false);
  });

  it('takes kind package for info from a core that does not say, and the core\'s own word when it does', () => {
    expect(isInfo({ kind: 'package' })).toBe(true);
    expect(isInfo({ kind: 'question' })).toBe(false);
    expect(isInfo({ kind: 'package', info: false })).toBe(false);
    expect(isInfo({ kind: 'new-kind', info: true })).toBe(true);
    expect(alertSays({ kind: 'package' })).toBe('Info');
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

  it.each([
    ['asks only', 2, 0, false, '2', '2 things need you'],
    ['one info item only', 0, 1, true, '1', '1 notification'],
    ['info items only', 0, 2, true, '2', '2 notifications'],
    ['both: the asks alone are counted', 1, 4, false, '1', '1 thing needs you'],
  ])('%s', (_name, count, infoCount, quiet, number, words) => {
    const mark = mount(AlertMark, { props: { count, info: infoCount } }).get('[data-test=alert-mark]');
    expect(mark.classes('quiet')).toBe(quiet);
    expect(mark.get('[data-test=alert-count]').text()).toBe(number);
    expect(mark.attributes('title')).toBe(words);
    expect(mark.attributes('aria-label')).toBe(words);
  });

  it('has no pulse and no ask colour while quiet', () => {
    const css = readFileSync(join(__dirname, '../../src/renderer/src/components/AlertMark.vue'), 'utf8');
    const rule = /\.alert-mark\.quiet \{([^}]*)\}/.exec(css)![1];
    expect(rule).toContain('animation: none');
    expect(rule).not.toContain('--state-decision');
  });
});

describe('a bell row: the team name shortens the same way on every row', () => {
  const css = readFileSync(join(__dirname, '../../src/renderer/src/components/AlertBell.vue'), 'utf8').replace(/\r\n/g, '\n');
  const rule = (sel: string) => new RegExp(`^${sel.replace(/\./g, '\\.')} \\{([^}]*)\\}`, 'm').exec(css)?.[1] ?? '';
  it('is one column that can shrink, so the kind text never decides the name\'s width', () => {
    expect(rule('.bell-row')).toContain('grid-template-columns: minmax(0, 1fr);');
    expect(rule('.bell-row')).not.toMatch(/\bauto\b/);
  });
  it('keeps the name cut with an ellipsis and the kind text whole (it wraps, never cut)', () => {
    expect(rule('.bell-team')).toMatch(/text-overflow: ellipsis/);
    const kind = rule('.bell-kind');
    expect(kind).not.toMatch(/nowrap|ellipsis|overflow: hidden/);
    expect(kind).toMatch(/overflow-wrap: anywhere/);
  });
  it('lists the name, then the kind text, then the pill and title, in that order', () => {
    const w = mount(AlertBell, { props: { alerts: [alert('question', 'Ship it?', 'A very long team name indeed', 1)] } });
    return w.get('[data-test=alert-btn], button').trigger('click').then(() => {
      const row = w.get('[data-test=alert-row]');
      const cls = row.findAll(':scope > span').map((s) => s.classes()[0]);
      expect(cls.slice(0, 2)).toEqual(['bell-team', 'bell-kind']);
      expect(cls).toContain('bell-title');
    });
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
    expect(w.get('[data-test=alert-bell-button]').attributes('aria-label')).toBe('Notifications (2)');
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

  it.each([
    ['asks only', [alert('question', 'q', 'Payments', 1)], false],
    ['info only', [info('Exported', 'done'), info('Exported again', 'done')], true],
    ['both', [info('Exported', 'done'), alert('question', 'q', 'Payments', 1)], false],
  ])('%s: the number and the words are every item listed; purple only with an ask', async (_name, alerts, quiet) => {
    const w = mount(AlertBell, { props: { alerts }, attachTo: document.body });
    const button = w.get('[data-test=alert-bell-button]');
    const words = `Notifications (${alerts.length})`;
    expect(button.attributes('title')).toBe(words);
    expect(button.attributes('aria-label')).toBe(words);
    expect(button.get('[data-test=alert-mark]').attributes('title')).toBe(words);
    expect(button.get('[data-test=alert-mark]').classes('quiet')).toBe(quiet);
    expect(button.get('[data-test=alert-count]').text()).toBe(String(alerts.length));
    await button.trigger('click');
    expect(w.get('[data-test=alert-head]').text()).toBe(words);
    w.unmount();
  });

  it('lists an info item as Done, Failed or Info, never as needing the person', async () => {
    const reason = `The disk is full. ${'x'.repeat(300)}`;
    const alerts = [info('Exported to D:/a.zip', 'done'), info(reason, 'failed'), info('Imported', null, null, null), alert('approval', 'gh pr merge', null, null)];
    const w = mount(AlertBell, { props: { alerts }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    const rows = w.findAll('[data-test=alert-row]');
    expect(rows.map((r) => r.get('[data-test=alert-kind]').text().split(' ')[0])).toEqual(['Done', 'Failed', 'Info', 'Approval']);
    expect(rows.map((r) => r.classes('info'))).toEqual([true, true, true, false]);
    expect(rows.map((r) => r.classes('failed'))).toEqual([false, true, false, false]);
    expect(rows.map((r) => r.get('[data-test=alert-team]').text())).toEqual(['Payments', 'Payments', 'No team', 'Needs you']);
    expect(rows[1].get('[data-test=alert-title]').text()).toBe(reason);
    expect(w.find('[data-test=alert-waiting]').exists()).toBe(false);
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

  it('is quiet with info items only, and counts the asks alone when there are both', () => {
    const w = mount(Sidebar, {
      props: { view: 'teams', conversations: [], teams: [team(1, 'Payments', 1), team(2, 'Billing')], conversationId: null, teamId: null, slots, remote: false, teamAlerts: { 'tm-1': 1 }, teamInfo: { 'tm-1': 3, 'tm-2': 2 } },
    });
    const marks = w.findAll('[data-test=team-item]').map((r) => r.get('[data-test=alert-mark]'));
    expect(marks.map((m) => m.classes('quiet'))).toEqual([false, true]);
    expect(marks.map((m) => m.attributes('title'))).toEqual(['1 thing needs you', '2 notifications']);
    w.unmount();
  });
});
