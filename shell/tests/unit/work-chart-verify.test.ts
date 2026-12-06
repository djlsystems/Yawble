// @vitest-environment happy-dom
// Verify of the work chart in the shell: the Work statistics switch's bypass inputs (WorkStats, 'true', 1, a missing key,
// no cloudAllows at all, odd shapes) all mean off in a remote view, for a full viewer and a Visitor, on a desktop width
// and on a phone: the Deliverables page shows the "Turn on 'Work statistics'" line and asks no stats.workSeries; only
// exactly workStats: true asks it. The chart's accessibility (lines told apart by dash and marker as well as colour,
// legend toggles with aria-pressed, the table with a row per period, the keyboard), its phone width, and the custom
// element's bucket-change detail ([bucket], once on mount, no loop) that the cloud's pages rely on. Fakes only.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { nextTick } from 'vue';
import type { DeliverableCounts, DeliverableRow, DeliverablesListAnswer, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import type { WorkBucket } from '../../src/shared/workSeries';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import WorkChart from '../../src/renderer/src/charts/WorkChart.vue';
import { rememberBucket } from '../../src/renderer/src/charts/workChart';
import { applyCloudAllows, cloudAllows, onlyOnComputerText } from '../../src/renderer/src/cloudAllows';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';

const NOW = Date.parse('2026-11-19T10:00:00Z');
const H = 3_600_000;
const counts: DeliverableCounts = { all: 1, open: 1, needsYou: 0, done: 0, closed: 0, running: 0, waiting: 0, idle: 1, stopped: 0, completed: 0, expired: 0, completedToday: 0 };
const row = {
  id: 10, title: 'Refund model', owner: 'Manager', ownerId: 1, state: 'open', undeclared: false, busy: [], ending: null,
  startedAt: new Date(NOW - H).toISOString(), lastAt: new Date(NOW - 60_000).toISOString(), messages: 1, endedAt: null, expiredAt: null, expiresAt: null,
  question: null, time: null, team: 'payments', teamId: 1, status: 'idle', waitingFor: null, working: false, item: null, members: [],
} as unknown as DeliverableRow;
const series: WorkBucket[] = [
  { start: '2026-11-17T00:00:00Z', deliverables: { open: 1, completed: 2, closed: 0 }, agentMs: 2 * H, scriptMs: 0 },
  { start: '2026-11-18T00:00:00Z', deliverables: { open: 1, completed: 0, closed: 1 }, agentMs: 0.5 * H, scriptMs: 0.25 * H },
  { start: '2026-11-19T00:00:00Z', deliverables: { open: 3, completed: 1, closed: 0 }, agentMs: 4 * H, scriptMs: 1 * H },
];

interface Fake { api: YawbleApi; calls: string[] }
function fake(remote: boolean): Fake {
  const f: Fake = { calls: [], api: null as unknown as YawbleApi };
  f.api = {
    remote,
    call: async (method: string) => {
      f.calls.push(method);
      if (method === 'deliverables.list') return { deliverables: [row], counts, truncated: false, backlog: true, now: new Date(NOW).toISOString() } satisfies DeliverablesListAnswer;
      if (method === 'stats.workSeries') return { buckets: series };
      if (method === 'goals.list') return { goals: [] };
      return {};
    },
  } as unknown as YawbleApi;
  return f;
}
async function page(f: Fake) {
  const w = mount(DeliverablesView, { props: { teams: [{ id: 1, name: 'payments' }] as TeamSummary[], api: f.api, pollMs: 600_000 }, attachTo: document.body });
  await flushPromises();
  return w;
}
const asked = (f: Fake) => f.calls.filter((m) => m === 'stats.workSeries').length;
function phoneWidth(on: boolean) {
  vi.stubGlobal('matchMedia', (q: string) => ({ matches: on && q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {}, addListener() {}, removeListener() {} }));
}

enableAutoUnmount(afterEach);
beforeEach(() => {
  localStorage.clear();
  history.replaceState(null, '', '/');
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});
afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); vi.restoreAllMocks(); cloudAllows.value = null; applyRemoteAccess('full'); });

const BYPASS: [string, unknown][] = [
  ['WorkStats: true', { cloudAllows: { WorkStats: true } }],
  ['workstats: true', { cloudAllows: { workstats: true } }],
  ["workStats: 'true'", { cloudAllows: { workStats: 'true' } }],
  ['workStats: 1', { cloudAllows: { workStats: 1 } }],
  ['workStats: [true]', { cloudAllows: { workStats: [true] } }],
  ['workStats: {}', { cloudAllows: { workStats: {} } }],
  ['workStats: null', { cloudAllows: { workStats: null } }],
  ['the key missing', { cloudAllows: { hostPrograms: true, logs: true } }],
  ['cloudAllows: {}', { cloudAllows: {} }],
  ['no cloudAllows', {}],
  ["cloudAllows: 'workStats'", { cloudAllows: 'workStats' }],
  ["cloudAllows: ['workStats']", { cloudAllows: ['workStats'] }],
  ['cloudAllows: true', { cloudAllows: true }],
  ['no overview', null],
];
const VIEWS = [['a full viewer', 'full'], ['a Visitor', 'read']] as const;
const WIDTHS = [['desktop', false], ['phone', true]] as const;

describe('a bypass input leaves Work statistics off', () => {
  for (const [who, access] of VIEWS) {
    for (const [width, phone] of WIDTHS) {
      it.each(BYPASS)(`${who} on a ${width}: %s -> the line, no stats.workSeries`, async (_name, overview) => {
        phoneWidth(phone);
        applyRemoteAccess(access);
        applyCloudAllows(overview);
        const f = fake(true);
        const w = await page(f);
        expect(asked(f)).toBe(0);
        expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
        const line = w.get('[data-test=only-on-computer][data-group=workStats]');
        expect(line.text()).toBe(onlyOnComputerText('workStats'));
        expect(line.text()).toContain("Turn on 'Work statistics'");
        expect(w.findAll('[data-test=deliverables-row]')).toHaveLength(1);
        if (phone) expect(w.get('[data-test=deliverables-view]').classes()).toContain('phone');
      });
    }
  }

  it.each(BYPASS)('turned on, then a bypass input in the next overview: off again, nothing more asked (%s)', async (_name, overview) => {
    phoneWidth(true);
    applyRemoteAccess('read');
    applyCloudAllows({ cloudAllows: { workStats: true } });
    const f = fake(true);
    const w = await page(f);
    expect(asked(f)).toBe(1);
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
    applyCloudAllows(overview);
    await flushPromises();
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
    expect(w.find('[data-test=only-on-computer][data-group=workStats]').exists()).toBe(true);
    // The poll asks the list again, never the chart while it is off.
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    vi.setSystemTime(NOW + 120_000);
    await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load();
    await flushPromises();
    expect(asked(f)).toBe(1);
  });

  for (const [who, access] of VIEWS) {
    it(`only exactly workStats: true asks it, for ${who} on a phone`, async () => {
      phoneWidth(true);
      applyRemoteAccess(access);
      applyCloudAllows({ cloudAllows: { workStats: true } });
      const f = fake(true);
      const w = await page(f);
      expect(asked(f)).toBe(1);
      expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
      expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);
    });
  }

  it('the desktop window draws it on a phone width whatever the overview said', async () => {
    phoneWidth(true);
    applyCloudAllows({ cloudAllows: { WorkStats: true } });
    const f = fake(false);
    const w = await page(f);
    expect(asked(f)).toBe(1);
    expect(w.find('[data-test=only-on-computer]').exists()).toBe(false);
  });
});

// ------------------------------------------------------------------ the chart's accessibility and width

function chart(props: Record<string, unknown> = {}) {
  return mount(WorkChart, { props: { buckets: series, bucket: 'day', storageKey: 'verify', ...props }, attachTo: document.body });
}

describe('the chart for every reader', () => {
  it('the three lines differ by dash and by marker, not only colour, in the plot and in the legend', () => {
    const w = chart();
    const lines = ['deliverables', 'agent', 'script'].map((id) => w.get(`[data-test=work-chart-line-${id}]`));
    const dashes = lines.map((l) => l.get('.wc-line').attributes('data-dash'));
    const markers = lines.map((l) => l.get('[data-marker]').attributes('data-marker'));
    expect(new Set(dashes).size).toBe(3);
    expect(new Set(markers).size).toBe(3);
    lines.forEach((l) => expect(l.findAll('[data-marker]')).toHaveLength(series.length));
    const swatches = ['deliverables', 'agent', 'script'].map((id) => w.get(`[data-test=work-chart-legend-${id}] .wc-line`).attributes('stroke-dasharray') ?? 'solid');
    expect(new Set(swatches).size).toBe(3);
  });

  it('each legend button says whether its line is shown, hides and shows it; the right axis goes with all three hour lines', async () => {
    const w = chart();
    for (const id of ['deliverables', 'agent', 'busy', 'script']) {
      const b = w.get(`[data-test=work-chart-legend-${id}]`);
      expect(b.element.tagName).toBe('BUTTON');
      expect(b.attributes('aria-pressed')).toBe('true');
      await b.trigger('click');
      expect(b.attributes('aria-pressed')).toBe('false');
      expect(w.find(`[data-test=work-chart-line-${id}]`).exists()).toBe(false);
    }
    expect(w.find('[data-test=work-chart-axis-right]').exists()).toBe(false);
    expect(w.find('[data-test=work-chart-axis-left]').exists()).toBe(false);
    await w.get('[data-test=work-chart-legend-agent]').trigger('click');
    expect(w.find('[data-test=work-chart-line-agent]').exists()).toBe(true);
    expect(w.find('[data-test=work-chart-axis-right]').exists()).toBe(true);
  });

  it('Show as table gives a row per period with a row header, the same numbers, and back', async () => {
    const w = chart({ bucket: 'day' });
    const toggle = w.get('[data-test=work-chart-table-toggle]');
    expect(toggle.attributes('aria-pressed')).toBe('false');
    await toggle.trigger('click');
    expect(toggle.attributes('aria-pressed')).toBe('true');
    const table = w.get('[data-test=work-chart-table]');
    expect(table.find('caption').exists()).toBe(true);
    const rows = w.findAll('[data-test=work-chart-table-row]');
    expect(rows).toHaveLength(series.length);
    rows.forEach((r) => expect(r.get('th').attributes('scope')).toBe('row'));
    expect(rows[2].findAll('td').map((c) => c.text())).toEqual(['4', '1', '3', '0', '4 h', '—', '—', '—', '1 h']); // an older core: no busy hours or agent counts, not 0
    expect(w.findAll('thead th').every((c) => c.attributes('scope') === 'col')).toBe(true);
    await toggle.trigger('click');
    expect(w.find('[data-test=work-chart-table]').exists()).toBe(false);
    expect(w.find('[data-test=work-chart-svg]').exists()).toBe(true);
  });

  it('the plot is an image with a description, focusable, and the arrow keys walk the periods with a tooltip', async () => {
    const w = chart();
    const svg = w.get('[data-test=work-chart-svg]');
    expect(svg.attributes('role')).toBe('img');
    expect(svg.attributes('tabindex')).toBe('0');
    expect(svg.attributes('aria-label')).toContain('3 periods');
    await svg.trigger('keydown', { key: 'ArrowRight' });
    expect(w.get('[data-test=work-chart-tooltip]').attributes('role')).toBe('status');
    await svg.trigger('keydown', { key: 'End' });
    expect(w.get('[data-test=work-chart-tooltip]').text()).toContain('4 deliverables');
    await svg.trigger('keydown', { key: 'Escape' });
    expect(w.find('[data-test=work-chart-tooltip]').exists()).toBe(false);
  });

  it('the period buttons are buttons that say which is chosen', () => {
    const w = chart({ bucket: 'week' });
    for (const b of ['day', 'week', 'month', 'quarter', 'year']) expect(w.get(`[data-test=work-chart-bucket-${b}]`).attributes('aria-pressed')).toBe(String(b === 'week'));
    expect(w.find('[data-test=work-chart-bucket-hour]').exists()).toBe(false);
  });

  it('on a phone width (under 420 px) it narrows, draws within its width and keeps its markers', async () => {
    vi.spyOn(HTMLElement.prototype, 'clientWidth', 'get').mockReturnValue(340);
    const w = chart();
    await nextTick();
    expect(w.get('[data-test=work-chart]').classes()).toContain('wc-narrow');
    const svg = w.get('[data-test=work-chart-svg]');
    expect(svg.attributes('width')).toBe('340');
    expect(svg.attributes('viewBox')).toBe('0 0 340 220');
    const xs = w.findAll('[data-test=work-chart-line-deliverables] [data-marker]').map((m) => Number(/M([\d.]+)/.exec(m.attributes('d')!)![1]));
    expect(Math.max(...xs)).toBeLessThanOrEqual(340);
    expect(Math.min(...xs)).toBeGreaterThanOrEqual(0);
  });
});

// ------------------------------------------------------------------ the custom element the cloud mounts

describe('<yawble-work-chart> as the cloud uses it', () => {
  it('on mount with a remembered bucket it sends bucket-change once with detail [bucket]; set to it, nothing more', async () => {
    const { defineWorkChart, TAG } = await import('../../src/renderer/src/charts/widget');
    defineWorkChart();
    defineWorkChart(); // twice does not throw
    rememberBucket('cloud-verify', 'month');
    const events: unknown[] = [];
    const el = document.createElement(TAG) as HTMLElement & Record<string, unknown>;
    el.addEventListener('bucket-change', (e) => {
      events.push((e as CustomEvent).detail);
      el.bucket = ((e as CustomEvent).detail as string[])[0]; // what the cloud page does
    });
    el.buckets = series;
    el.bucket = 'day';
    el.storageKey = 'cloud-verify';
    document.body.appendChild(el);
    await flushPromises();
    await nextTick();
    await flushPromises();
    expect(events).toEqual([['month']]);
    // The same bucket again from the page: no event; a button for another: one, [bucket] again.
    el.bucket = 'month';
    await flushPromises();
    expect(events).toHaveLength(1);
    const week = el.shadowRoot?.querySelector('[data-test=work-chart-bucket-week]') as HTMLButtonElement | null;
    expect(week).not.toBeNull();
    week!.click();
    await flushPromises();
    expect(events).toEqual([['month'], ['week']]);
    (el.shadowRoot?.querySelector('[data-test=work-chart-bucket-week]') as HTMLButtonElement).click();
    await flushPromises();
    expect(events).toHaveLength(2);
    el.remove();
  });
});
