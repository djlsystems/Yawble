// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import AlertMark from '../../src/renderer/src/components/AlertMark.vue';
import { alertPrompt, alertsPrompt, discussRequest } from '../../src/renderer/src/conciergeDiscuss';
import { shownAlerts } from '../../src/renderer/src/teamAlerts';
import type { TeamAlert } from '../../src/shared/coreTypes';

// Discuss with the Concierge on every bell row and on a team's alert mark: a draft naming the notification exactly.

const KINDS = ['question', 'approval', 'program', 'host', 'tool', 'folder', 'action', 'sync', 'stalled', 'blocked', 'kernelMemoryWarn', 'kernelMemoryHold', 'release', 'card'];
const alert = (kind: string, id: number, teamId: string | null = 'tm-3'): TeamAlert =>
  ({ kind, id, title: `Title of ${kind} ${id}`, team: teamId == null ? null : 'Acme', teamId, at: null });

beforeEach(() => { discussRequest.value = null; shownAlerts.value = []; });

describe('how an id reads in a draft', () => {
  const row = (kind: string, id?: string | number): TeamAlert => ({ kind, id, title: 'T', team: 'Acme', teamId: 'tm-3', at: null });
  const kindOf = (k: string) => k;
  const cases: [string, string | number | undefined, string | null][] = [
    ['stalled', 'tm-3/ENG-D12', 'id ENG-D12'],
    ['card', 'Acme/ENG-D12', 'id ENG-D12'],
    ['stalled', 'tm-3/12', 'id #12'],
    ['host', 42, 'id #42'],
    ['question', '7', 'id #7'],
    ['release', 'tm-3/windows', 'id tm-3/windows'],
    ['host', undefined, null],
    ['host', '', null],
  ];
  it.each(cases)('%s id %s', (kind, id, text) => {
    const one = alertPrompt(row(kind, id), kind);
    const two = alertsPrompt([row(kind, id), row('tool', 1)], kindOf);
    const firstLine = two.split('\n').find((l) => l.startsWith('1. ')) ?? '';
    if (text === null) {
      expect(one).not.toContain(', id');
      expect(firstLine).not.toContain(', id');
      expect(firstLine).toContain(`kind "${kind}"):`);
    } else {
      expect(one).toContain(text);
      expect(firstLine).toContain(text);
    }
    expect(one + two).not.toContain('#ENG-D12');
  });
});

describe('bell rows', () => {
  it.each(KINDS)('a %s row drafts its kind, id, team and title, and asks why it needs me', async (kind) => {
    const w = mount(AlertBell, { props: { alerts: [alert(kind, 42)] }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-discuss]').trigger('click');
    const r = discussRequest.value!;
    expect(r.teamId).toBe('tm-3');
    expect(r.text).toContain(`kind "${kind}"`);
    expect(r.text).toContain('id #42');
    expect(r.text).toContain('team Acme');
    expect(r.text).toContain(`Title of ${kind} 42`);
    expect(r.text).toContain('Explain why this needs me and what I should do.');
    expect(w.find('[data-test=alert-list]').exists()).toBe(false);
    w.unmount();
  });

  it('a row with no team drafts a chat with no team', async () => {
    const w = mount(AlertBell, { props: { alerts: [alert('blocked', 5, null)] }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-discuss]').trigger('click');
    expect(discussRequest.value!.teamId).toBeNull();
    expect(discussRequest.value!.text).toContain('team none');
    w.unmount();
  });

  it('each row discusses its own notification', async () => {
    const w = mount(AlertBell, { props: { alerts: [alert('host', 1), alert('tool', 2)] }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.findAll('[data-test=alert-discuss]')[1].trigger('click');
    expect(discussRequest.value!.text).toContain('Title of tool 2');
    expect(discussRequest.value!.text).not.toContain('Title of host 1');
    w.unmount();
  });
});

describe('a team alert mark', () => {
  it('lists every notification behind it in one draft for that team', async () => {
    shownAlerts.value = [alert('host', 1), alert('tool', 2), alert('question', 9, 'tm-4')];
    const w = mount(AlertMark, { props: { count: 2, teamId: 'tm-3' } });
    await w.get('[data-test=alert-mark-discuss]').trigger('click');
    const r = discussRequest.value!;
    expect(r.teamId).toBe('tm-3');
    expect(r.text).toContain('2 notifications need me');
    expect(r.text).toContain('kind "host", id #1');
    expect(r.text).toContain('kind "tool", id #2');
    expect(r.text).not.toContain('Title of question 9');
    expect(r.text).toContain('Explain why each needs me and what I should do.');
  });

  it('one notification behind the mark drafts like a bell row', async () => {
    shownAlerts.value = [alert('approval', 8)];
    const w = mount(AlertMark, { props: { count: 1, teamId: 'tm-3' } });
    await w.get('[data-test=alert-mark-discuss]').trigger('click');
    expect(discussRequest.value!.text).toContain('Explain why this needs me and what I should do.');
    expect(discussRequest.value!.text).toContain('id #8');
  });

  it('an info item\'s draft does not say it needs the person: a bell row, a quiet mark with one and with two', async () => {
    const info = (id: number, outcome: 'done' | 'failed'): TeamAlert => ({ ...alert('package', id), info: true, outcome });
    const w = mount(AlertBell, { props: { alerts: [info(1, 'failed')] }, attachTo: document.body });
    await w.get('[data-test=alert-bell-button]').trigger('click');
    await w.get('[data-test=alert-discuss]').trigger('click');
    const row = discussRequest.value!.text;
    w.unmount();
    expect(row).toContain('Failed (kind "package"');
    expect(row).toContain('Title of package 1');

    const texts = [row];
    for (const list of [[info(1, 'done')], [info(1, 'done'), info(2, 'failed')]]) {
      shownAlerts.value = list;
      await mount(AlertMark, { props: { count: 0, info: list.length, teamId: 'tm-3' } }).get('[data-test=alert-mark-discuss]').trigger('click');
      texts.push(discussRequest.value!.text);
    }
    expect(texts[2]).toContain('1. Done (kind "package"');
    expect(texts[2]).toContain('2. Failed (kind "package"');
    for (const t of texts) expect(t).not.toMatch(/needs? (me|you)/i);
  });

  it('a mark with an ask discusses the asks it counts, not the info items', async () => {
    shownAlerts.value = [{ ...alert('package', 1), info: true, outcome: 'done' }, alert('host', 2)];
    await mount(AlertMark, { props: { count: 1, info: 1, teamId: 'tm-3' } }).get('[data-test=alert-mark-discuss]').trigger('click');
    expect(discussRequest.value!.text).toContain('Title of host 2');
    expect(discussRequest.value!.text).not.toContain('Title of package 1');
  });

  it('a mark without a team has no Discuss button', () => {
    const w = mount(AlertMark, { props: { count: 1 } });
    expect(w.find('[data-test=alert-mark-discuss]').exists()).toBe(false);
  });
});
