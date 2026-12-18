// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it, vi } from 'vitest';
import HealthPanel from '../../src/renderer/src/components/HealthPanel.vue';
import { checkedText } from '../../src/renderer/src/healthTime';
import { deliverablesRequest } from '../../src/renderer/src/deliverables/page';
import { logsRetentionRequest } from '../../src/renderer/src/logsLink';
import type { DoctorCheck } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Health against a fake API only: no core, no network.
function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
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
  };
  return { api, calls };
}

/** The doctor's calls only: the Kernel memory row's read (kernel-memory.test.ts) is no check run. */
const doctorCalls = (calls: { method: string }[]) => calls.map((c) => c.method).filter((m) => m.startsWith('ops.doctor'));

/** A local time today (the panel shows local time). */
const at = (h: number, m: number, day = 4) => new Date(2026, 11, day, h, m, 0);
const ok = (id: string): DoctorCheck => ({ id, title: id, status: 'ok', detail: `${id} fine`, fix: null, fixes: [] });
const teams: DoctorCheck = {
  id: 'teams', title: 'Teams', status: 'warn', detail: 'web: 2 open deliverables nobody is working',
  fix: { id: 'open-deliverables:k7Qm2xRt', label: "Open web's deliverables", kind: 'open', confirm: false },
  fixes: [{ id: 'open-deliverables:k7Qm2xRt', label: "Open web's deliverables", kind: 'open', confirm: false }],
};
const logs: DoctorCheck = {
  id: 'logs', title: 'Logs', status: 'warn', detail: '1.4 GB of logs, more than 1 GB: keep them for fewer days in Logs > Retention',
  fix: { id: 'open-logs-retention', label: 'Open log retention', kind: 'open', confirm: false },
  fixes: [{ id: 'open-logs-retention', label: 'Open log retention', kind: 'open', confirm: false }],
};

afterEach(() => { vi.useRealTimers(); deliverablesRequest.value = null; logsRetentionRequest.value = null; });

describe('Settings > Health runs on demand', () => {
  it('opening shows the kept result with its time and runs nothing; Run checks runs them and shows the new time', async () => {
    vi.useFakeTimers({ toFake: ['Date', 'setInterval', 'clearInterval'] });
    vi.setSystemTime(at(17, 5));
    const { api, calls } = fakeApi({
      'ops.doctorLast': () => ({ checks: [ok('database'), teams], checkedAt: at(14, 2).toISOString() }),
      'ops.doctor': () => ({ checks: [ok('database')], checkedAt: at(17, 5).toISOString() }),
    });
    const w = mount(HealthPanel, { props: { api } });
    await flushPromises();
    expect(doctorCalls(calls)).toEqual(['ops.doctorLast']);
    expect(w.findAll('[data-test=health-check]').map((r) => r.attributes('data-status'))).toEqual(['ok', 'warn']);
    expect(w.get('[data-test=health-checked-at]').text()).toBe('Checked 14:02, 3 hours ago');
    expect(w.get('[data-test=health-run]').text()).toBe('Run checks');
    expect(w.emitted('changed')).toBeUndefined();

    // The "ago" moves on while the tab stays open.
    vi.setSystemTime(at(18, 10));
    vi.advanceTimersByTime(30_000);
    await flushPromises();
    expect(w.get('[data-test=health-checked-at]').text()).toBe('Checked 14:02, 4 hours ago');

    await w.get('[data-test=health-run]').trigger('click');
    await flushPromises();
    expect(doctorCalls(calls)).toEqual(['ops.doctorLast', 'ops.doctor']);
    expect(w.findAll('[data-test=health-check]')).toHaveLength(1);
    expect(w.get('[data-test=health-checked-at]').text()).toBe('Checked 17:05, 1 hour ago');
    expect(w.emitted('changed')).toHaveLength(1);
    w.unmount();
  });

  it('with no kept result it says so and offers Run checks; nothing runs until it is clicked', async () => {
    const { api, calls } = fakeApi({
      'ops.doctorLast': () => ({ checks: null, checkedAt: null }),
      'ops.doctor': () => ({ checks: [ok('database')], checkedAt: new Date().toISOString() }),
    });
    const w = mount(HealthPanel, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=health-never]').text()).toContain('The checks have not run since Yawble started');
    expect(w.find('[data-test=health-check]').exists()).toBe(false);
    expect(w.find('[data-test=health-checked-at]').exists()).toBe(false);
    expect(doctorCalls(calls)).toEqual(['ops.doctorLast']);
    await w.get('[data-test=health-run]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=health-never]').exists()).toBe(false);
    expect(w.get('[data-test=health-checked-at]').text()).toMatch(/^Checked \d\d:\d\d, just now$/);
    w.unmount();
  });

  it('a kept result that cannot be read shows its error; Run checks still works', async () => {
    const { api } = fakeApi({
      'ops.doctorLast': () => { throw new Error('core is starting'); },
      'ops.doctor': () => ({ checks: [ok('database')], checkedAt: new Date().toISOString() }),
    });
    const w = mount(HealthPanel, { props: { api } });
    await flushPromises();
    expect(w.get('[data-test=health-error]').text()).toContain('core is starting');
    await w.get('[data-test=health-run]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=health-error]').exists()).toBe(false);
    expect(w.findAll('[data-test=health-check]')).toHaveLength(1);
    w.unmount();
  });

  it('the Teams and Logs warnings say what is wrong, and their links open Deliverables and Logs > Retention without a fix call', async () => {
    const { api, calls } = fakeApi({
      'ops.doctorLast': () => ({ checks: [teams, logs, { ...teams, id: 'other', fixes: [{ id: 'open-deliverables:', label: 'Open deliverables', kind: 'open', confirm: false }] }], checkedAt: new Date().toISOString() }),
    });
    const w = mount(HealthPanel, { props: { api } });
    await flushPromises();
    const rows = w.findAll('[data-test=health-check]');
    expect(rows[0].text()).toContain('web: 2 open deliverables nobody is working');
    expect(rows[1].text()).toContain('1.4 GB of logs, more than 1 GB: keep them for fewer days in Logs > Retention');

    const toDeliverables = rows[0].get('[data-test=health-fix]');
    expect(toDeliverables.text()).toBe("Open web's deliverables");
    expect(toDeliverables.classes()).toContain('link');
    await toDeliverables.trigger('click');
    expect(deliverablesRequest.value).toMatchObject({ teamId: 'k7Qm2xRt' });

    // A team the core could not name opens every team's deliverables.
    await rows[2].get('[data-test=health-fix]').trigger('click');
    expect(deliverablesRequest.value?.teamId).toBeUndefined();

    const toRetention = rows[1].get('[data-test=health-fix]');
    expect(toRetention.text()).toBe('Open log retention');
    await toRetention.trigger('click');
    const first = logsRetentionRequest.value;
    expect(first).toBeGreaterThan(0);
    await toRetention.trigger('click');
    expect(logsRetentionRequest.value).toBeGreaterThan(first!);

    expect(doctorCalls(calls)).toEqual(['ops.doctorLast']);
    expect(w.emitted('open')).toBeUndefined();
    w.unmount();
  });
});

describe('checkedText', () => {
  const now = at(17, 5).getTime();
  it('today: the local time and how long ago, in words with plurals', () => {
    expect(checkedText(at(14, 2).toISOString(), now)).toBe('Checked 14:02, 3 hours ago');
    expect(checkedText(at(16, 5).toISOString(), now)).toBe('Checked 16:05, 1 hour ago');
    expect(checkedText(at(17, 4).toISOString(), now)).toBe('Checked 17:04, 1 minute ago');
    expect(checkedText(at(16, 50).toISOString(), now)).toBe('Checked 16:50, 15 minutes ago');
    expect(checkedText(new Date(now - 30_000).toISOString(), now)).toBe('Checked 17:04, just now');
    expect(checkedText(at(0, 0).toISOString(), now)).toBe('Checked 00:00, 17 hours ago');
  });

  it('another day names the day; a time ahead of the clock is just now; an unreadable time says so', () => {
    expect(checkedText(at(9, 30, 2).toISOString(), now)).toMatch(/^Checked .*2.* 09:30, 2 days ago$/);
    expect(checkedText(at(23, 59, 3).toISOString(), now)).toMatch(/^Checked .*3.* 23:59, 17 hours ago$/);
    expect(checkedText(at(17, 6).toISOString(), now)).toBe('Checked 17:06, just now');
    expect(checkedText('not a time', now)).toBe('Checked at an unknown time');
  });
});
