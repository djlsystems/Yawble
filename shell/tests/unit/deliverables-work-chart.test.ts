// @vitest-environment happy-dom
// The work chart on the Deliverables page against a FAKE core (stats.workSeries as the core gives it): asked with the
// list's exact filter, the range, the bucket and this computer's zone; asked again when a filter changes (no reload);
// the bucket the range gets by default and the one remembered for the page; a core without the method shows no chart
// and no error. Fakes only.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { DeliverableCounts, DeliverableRow, DeliverablesListAnswer, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import type { WorkBucket } from '../../src/shared/workSeries';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { rememberBucket } from '../../src/renderer/src/charts/workChart';
import { applyCloudAllows, cloudAllows, onlyOnComputerText } from '../../src/renderer/src/cloudAllows';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';

const NOW = Date.parse('2026-11-19T10:00:00Z');
const counts: DeliverableCounts = { all: 1, open: 1, needsYou: 0, done: 0, closed: 0, running: 0, waiting: 0, idle: 1, stopped: 0, completed: 0, expired: 0, completedToday: 0 };
const row: DeliverableRow = {
  id: 10, title: 'Refund model', owner: 'Manager', ownerId: 1, state: 'open', undeclared: false, busy: [], ending: null,
  startedAt: new Date(NOW - 3_600_000).toISOString(), lastAt: new Date(NOW - 60_000).toISOString(), messages: 1, endedAt: null, expiredAt: null, expiresAt: null,
  question: null, time: null, team: 'payments', teamId: 1, status: 'idle', waitingFor: null, working: false, item: null, members: [],
} as unknown as DeliverableRow;
const series: WorkBucket[] = [
  { start: '2026-11-18T05:00:00.000Z', deliverables: { open: 1, completed: 2, closed: 0 }, agentMs: 7_200_000, scriptMs: 0 },
  { start: '2026-11-19T05:00:00.000Z', deliverables: { open: 1, completed: 0, closed: 1 }, agentMs: 1_800_000, scriptMs: 600_000 },
];

interface Fake { api: YawbleApi; calls: { method: string; params: any }[]; stats: 'ok' | 'missing' }
function fake(stats: Fake['stats'] = 'ok', buckets: WorkBucket[] = series): Fake {
  const f: Fake = { calls: [], stats, api: null as unknown as YawbleApi };
  f.api = {
    call: async (method: string, params: any) => {
      f.calls.push({ method, params });
      if (method === 'deliverables.list') return { deliverables: [row], counts, truncated: false, backlog: true, now: new Date(NOW).toISOString() } satisfies DeliverablesListAnswer;
      if (method === 'stats.workSeries') {
        if (f.stats === 'missing') throw Object.assign(new Error('Unknown method stats.workSeries'), { code: 'method_not_found' });
        return { buckets };
      }
      if (method === 'goals.list') return { goals: [] };
      return {};
    },
  } as unknown as YawbleApi;
  return f;
}
async function page(f = fake()) {
  const w = mount(DeliverablesView, { props: { teams: [{ id: 1, name: 'payments' }, { id: 2, name: 'billing' }] as TeamSummary[], api: f.api, pollMs: 600_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
const lastOf = (f: Fake, method: string) => [...f.calls].reverse().find((c) => c.method === method)?.params;
const countOf = (f: Fake, method: string) => f.calls.filter((c) => c.method === method).length;
/** The list's filter: its params without the row cap and the zone (the chart takes tz beside its filter, not in it). */
const withoutLimit = (p: Record<string, unknown>) => { const { limit: _limit, tz: _tz, ...rest } = p; return rest; };

enableAutoUnmount(afterEach);
beforeEach(() => {
  localStorage.clear();
  history.replaceState(null, '', '/');
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});
afterEach(() => { vi.useRealTimers(); vi.restoreAllMocks(); cloudAllows.value = null; applyRemoteAccess('full'); });

describe('the work chart on the Deliverables page', () => {
  it('asks stats.workSeries with the list\'s filter, the range, the default bucket and this computer\'s zone, and draws it', async () => {
    const f = fake();
    const w = await page(f);
    const ask = lastOf(f, 'stats.workSeries');
    expect(ask.filter).toEqual(withoutLimit(lastOf(f, 'deliverables.list')));
    expect(ask.bucket).toBe('day'); // the default range, the last 30 days
    expect(ask.tz).toBe(Intl.DateTimeFormat().resolvedOptions().timeZone);
    expect(new Date(ask.to).getTime()).toBe(NOW);
    const from = new Date(ask.from);
    expect([from.getHours(), from.getMinutes()]).toEqual([0, 0]); // local midnight
    expect(Math.round((NOW - from.getTime()) / 86_400_000)).toBeGreaterThanOrEqual(29);
    expect(Math.round((NOW - from.getTime()) / 86_400_000)).toBeLessThanOrEqual(30);
    const chart = w.find('[data-test=deliverables-work-chart]');
    expect(chart.exists()).toBe(true);
    expect(chart.findAll('[data-test=work-chart-line-deliverables] [data-marker=circle]')).toHaveLength(2);
    // Below the filter section.
    const html = w.html();
    expect(html.indexOf('data-test="deliverables-chips"')).toBeLessThan(html.indexOf('data-test="deliverables-work-chart"'));
    expect(html.indexOf('data-test="deliverables-work-chart"')).toBeLessThan(html.indexOf('data-test="deliverables-table"'));
  });

  it('a core with busy hours and agent counts: the Busy line, the agent line and the table columns, in local time', async () => {
    const f = fake('ok', [
      { ...series[0], agentMs: 13 * 3_600_000, busyMs: 5 * 3_600_000, agents: 8, peakAgents: 7 },
      { ...series[1], busyMs: 0, agents: 0, peakAgents: 0 },
    ]);
    const w = await page(f);
    expect(lastOf(f, 'stats.workSeries').tz).toBe(Intl.DateTimeFormat().resolvedOptions().timeZone);
    const chart = w.find('[data-test=deliverables-work-chart]');
    expect(chart.findAll('[data-test=work-chart-line-busy] [data-marker=diamond]')).toHaveLength(2);
    const svg = chart.find('[data-test=work-chart-svg]');
    await svg.trigger('keydown', { key: 'ArrowRight' });
    expect(chart.find('[data-test=work-chart-tooltip-agents]').text()).toBe('Agents: 8, up to 7 at once, 2.6 on average while busy');
    await svg.trigger('keydown', { key: 'ArrowRight' });
    expect(chart.find('[data-test=work-chart-tooltip-agents]').text()).toBe('no agent ran');
    await chart.find('[data-test=work-chart-table-toggle]').trigger('click');
    const rows = chart.findAll('[data-test=work-chart-table-row]').map((r) => r.findAll('th,td').map((c) => c.text()));
    expect(rows.map((r) => r.slice(6, 9))).toEqual([['5 h', '8', '7'], ['0 h', '0', '0']]);
    expect(chart.text()).not.toMatch(/\d{4}-\d{2}-\d{2}|T\d{2}:\d{2}|\bUTC\b/);
  });

  it('an older core without the new fields: no Busy points and no agent line, the other lines as before', async () => {
    const w = await page();
    const chart = w.find('[data-test=deliverables-work-chart]');
    expect(chart.findAll('[data-test=work-chart-line-busy] [data-marker=diamond]')).toHaveLength(0);
    expect(chart.findAll('[data-test=work-chart-line-agent] [data-marker=square]')).toHaveLength(2);
    await chart.find('[data-test=work-chart-svg]').trigger('keydown', { key: 'ArrowRight' });
    expect(chart.find('[data-test=work-chart-tooltip]').exists()).toBe(true);
    expect(chart.find('[data-test=work-chart-tooltip-agents]').exists()).toBe(false);
  });

  it('deliverables.list is asked in the same zone as stats.workSeries, so "completed today" counts the chart\'s today', async () => {
    const f = fake();
    const w = await page(f);
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    expect(zone).toBeTruthy();
    expect(lastOf(f, 'deliverables.list').tz).toBe(zone);
    expect(lastOf(f, 'deliverables.list').tz).toBe(lastOf(f, 'stats.workSeries').tz);
    expect(lastOf(f, 'stats.workSeries').filter.tz).toBeUndefined(); // beside the chart's filter, not in it
    // After a filter change, and on the poll, both still carry it.
    await w.find('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromises();
    expect(lastOf(f, 'deliverables.list')).toMatchObject({ state: 'all', tz: zone });
    expect(lastOf(f, 'stats.workSeries').tz).toBe(zone);
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    expect(lastOf(f, 'deliverables.list').tz).toBe(zone);
  });

  it('a zone the browser does not know: neither call sends tz (the core uses its own zone for both)', async () => {
    const real = Intl.DateTimeFormat;
    vi.spyOn(Intl, 'DateTimeFormat').mockImplementation(((...a: unknown[]) => {
      const d = new (real as any)(...a);
      const options = d.resolvedOptions.bind(d);
      d.resolvedOptions = () => ({ ...options(), timeZone: undefined });
      return d;
    }) as any);
    const f = fake();
    await page(f);
    expect('tz' in lastOf(f, 'deliverables.list')).toBe(false);
    expect('tz' in lastOf(f, 'stats.workSeries')).toBe(false);
  });

  it('a filter change asks again with the same filter as the list, without a reload', async () => {
    const f = fake();
    const w = await page(f);
    const before = countOf(f, 'stats.workSeries');
    await w.find('[data-test=deliverables-chip-all]').trigger('click');
    await flushPromises();
    expect(countOf(f, 'stats.workSeries')).toBe(before + 1);
    expect(lastOf(f, 'stats.workSeries').filter).toEqual(withoutLimit(lastOf(f, 'deliverables.list')));
    expect(lastOf(f, 'stats.workSeries').filter.state).toBe('all');
    await w.find('[data-test=deliverables-team-filter]').setValue('2');
    await flushPromises();
    expect(lastOf(f, 'stats.workSeries').filter).toEqual({ teamId: 2, state: 'all' });
    expect(lastOf(f, 'stats.workSeries').filter).toEqual(withoutLimit(lastOf(f, 'deliverables.list')));
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
  });

  it('the text filter: asked once the typing stops, with the trimmed text the list gets', async () => {
    vi.useRealTimers();
    const f = fake();
    const w = await page(f);
    await w.find('[data-test=deliverables-search]').setValue('  refund ');
    await new Promise((r) => setTimeout(r, 260));
    await flushPromises();
    expect(lastOf(f, 'stats.workSeries').filter.q).toBe('refund');
    expect(lastOf(f, 'stats.workSeries').filter).toEqual(withoutLimit(lastOf(f, 'deliverables.list')));
  });

  it('the same question is not asked again by the poll within a minute', async () => {
    const f = fake();
    const w = await page(f);
    const before = countOf(f, 'stats.workSeries');
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    expect(countOf(f, 'stats.workSeries')).toBe(before);
    vi.setSystemTime(NOW + 61_000);
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    expect(countOf(f, 'stats.workSeries')).toBe(before + 1);
  });

  it('a longer range gets its default bucket; a chosen bucket is remembered for the page', async () => {
    const f = fake();
    const w = await page(f);
    await w.find('[data-test=deliverables-work-range]').setValue('1y');
    await flushPromises();
    expect(lastOf(f, 'stats.workSeries').bucket).toBe('month');
    await w.find('[data-test=deliverables-work-range]').setValue('5y');
    await flushPromises();
    expect(lastOf(f, 'stats.workSeries').bucket).toBe('quarter');
    await w.find('[data-test=work-chart-bucket-week]').trigger('click');
    await flushPromises();
    expect(lastOf(f, 'stats.workSeries').bucket).toBe('week');
    w.unmount();

    // Opened again: the range and the chosen bucket are kept, whatever the range's default.
    const g = fake();
    await page(g);
    expect(lastOf(g, 'stats.workSeries').bucket).toBe('week');
    expect(Math.round((NOW - new Date(lastOf(g, 'stats.workSeries').from).getTime()) / 86_400_000)).toBeGreaterThan(1800);
  });

  it('a bucket remembered for another page does not apply here', async () => {
    rememberBucket('cloud-workgroup', 'year');
    const f = fake();
    await page(f);
    expect(lastOf(f, 'stats.workSeries').bucket).toBe('day');
  });

  it('a core without stats.workSeries: no chart and no error, the list as before', async () => {
    const f = fake('missing');
    const w = await page(f);
    expect(countOf(f, 'stats.workSeries')).toBe(1);
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
    expect(w.find('[data-test=deliverables-error]').exists()).toBe(false);
    expect(w.findAll('[data-test=deliverables-row]')).toHaveLength(1);
    // The poll does not ask it again every few seconds.
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    await flushPromises();
    expect(countOf(f, 'stats.workSeries')).toBe(1);
  });

  it('in a remote view (a Visitor too) only while Work statistics is on: off, it is not asked and the page says where to turn it on', async () => {
    applyRemoteAccess('read');
    const f = fake();
    (f.api as unknown as { remote: boolean }).remote = true;
    const w = await page(f);
    expect(countOf(f, 'stats.workSeries')).toBe(0);
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
    expect(w.get('[data-test=only-on-computer][data-group=workStats]').text()).toBe(onlyOnComputerText('workStats'));
    expect(w.findAll('[data-test=deliverables-row]')).toHaveLength(1);

    // Turned on at the computer: the next overview says so (a Visitor's shows the on read groups), and the chart is asked at once.
    applyCloudAllows({ cloudAllows: { hostPrograms: false, workStats: true } });
    await flushPromises();
    expect(countOf(f, 'stats.workSeries')).toBe(1);
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
    expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);

    // And off again: the chart goes, the line comes back.
    applyCloudAllows({ cloudAllows: { workStats: false } });
    await flushPromises();
    expect(countOf(f, 'stats.workSeries')).toBe(1);
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
    expect(w.find('[data-test=only-on-computer][data-group=workStats]').exists()).toBe(true);
  });

  it('the desktop window draws it whatever the Cloud Link groups say', async () => {
    applyCloudAllows({ cloudAllows: { workStats: false } });
    const f = fake();
    const w = await page(f);
    expect(countOf(f, 'stats.workSeries')).toBe(1);
    expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);
  });
});
