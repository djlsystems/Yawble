// @vitest-environment happy-dom
// The work-over-time chart (charts/WorkChart.vue) and its widget <yawble-work-chart> (charts/widget.ts), with fake
// stats.workSeries buckets: the bucket a range gets by default, the bucket remembered per page, the legend's toggles,
// the table's values, the lines told apart by dash and marker, the tooltip with a breakdown, the footnote, and the
// custom element mounting and emitting bucket-change. Fakes only.
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { enableAutoUnmount, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';
import { nextTick } from 'vue';
import WorkChart from '../../src/renderer/src/charts/WorkChart.vue';
import { defaultBucket, hoursText, niceScale, periodTitle, rememberBucket, rememberedBucket } from '../../src/renderer/src/charts/workChart';
import type { WorkBucket } from '../../src/shared/workSeries';

const H = 3_600_000;
const day = (n: number) => new Date(Date.UTC(2026, 10, 1 + n)).toISOString();
const b = (n: number, open: number, completed: number, closed: number, agentH: number, scriptH: number): WorkBucket =>
  ({ start: day(n), deliverables: { open, completed, closed }, agentMs: agentH * H, scriptMs: scriptH * H });
const buckets: WorkBucket[] = [b(0, 2, 1, 0, 3, 0.5), b(1, 3, 0, 1, 12, 0), b(2, 0, 0, 0, 0, 0), b(3, 1, 4, 0, 1.5, 2)];

enableAutoUnmount(afterEach);
beforeEach(() => localStorage.clear());

describe('the bucket a range gets by default', () => {
  const from = new Date('2026-01-01T00:00:00Z');
  const plus = (days: number) => new Date(from.getTime() + days * 86_400_000);
  it.each([[1, 'day'], [30, 'day'], [31, 'week'], [182, 'week'], [183, 'week'], [183.5, 'month'], [184, 'month'], [185, 'month'], [365, 'month'], [731, 'month'], [732, 'quarter'], [1826, 'quarter']] as const)(
    '%s days -> %s', (days, want) => expect(defaultBucket(from, plus(days))).toBe(want));
  it("has the core's edges (WorkSeries.DefaultBucket): the same bucket just at and just past each", () => {
    const core = readFileSync(join(__dirname, '../../../core/src/Yawble.Core/Stats/WorkSeries.cs'), 'utf8');
    const m = /return days <= (\d+) \? Day : days <= (\d+) \? Week : days <= (\d+) \? Month : Quarter;/.exec(core);
    expect(m, 'WorkSeries.DefaultBucket has its one-line form').not.toBeNull();
    const [day, week, month] = m!.slice(1).map(Number);
    expect([day, week, month]).toEqual([30, 183, 731]);
    const sizes = ['day', 'week', 'month', 'quarter'] as const;
    [day, week, month].forEach((edge, i) => {
      expect(defaultBucket(from, plus(edge))).toBe(sizes[i]);
      expect(defaultBucket(from, plus(edge + 0.5))).toBe(sizes[i + 1]);
      expect(defaultBucket(from, plus(edge + 1))).toBe(sizes[i + 1]);
    });
  });
  it('takes ISO strings too, and a bad range is Day', () => {
    expect(defaultBucket('2026-01-01T00:00:00Z', '2026-12-31T00:00:00Z')).toBe('month');
    expect(defaultBucket('not a date', '2026-12-31T00:00:00Z')).toBe('day');
  });
});

describe('the axes and the words', () => {
  it('whole steps for counts, fractional for hours, four steps reaching the highest value', () => {
    expect(niceScale(0, true)).toEqual({ max: 4, step: 1 });
    expect(niceScale(3, true)).toEqual({ max: 4, step: 1 });
    expect(niceScale(17, true)).toEqual({ max: 20, step: 5 });
    expect(niceScale(0.3, false).max).toBeCloseTo(0.4);
    expect(niceScale(12, false)).toEqual({ max: 20, step: 5 });
  });
  it('hours', () => {
    expect(hoursText(0)).toBe('0 h');
    expect(hoursText(0.5 * H)).toBe('0.5 h');
    expect(hoursText(3.44 * H)).toBe('3.4 h');
    expect(hoursText(42.4 * H)).toBe('42 h');
  });
  it('periods are labelled in the local zone', () => {
    const start = '2026-11-02T05:00:00.000Z';
    expect(periodTitle(start, 'quarter')).toBe(`Q${Math.floor(new Date(start).getMonth() / 3) + 1} ${new Date(start).getFullYear()}`);
    expect(periodTitle(start, 'week')).toBe(`Week of ${new Date(start).toLocaleDateString(undefined, { year: 'numeric', month: 'short', day: 'numeric' })}`);
  });
});

const chart = (props: Record<string, unknown> = {}) => mount(WorkChart, { props: { buckets, bucket: 'day', ...props }, attachTo: document.body });

describe('the chart', () => {
  it('draws three lines told apart by dash and marker, not only colour', () => {
    const w = chart();
    const line = (id: string) => w.find(`[data-test=work-chart-line-${id}]`);
    expect(line('deliverables').find('.wc-line').attributes('data-dash')).toBe('solid');
    expect(line('agent').find('.wc-line').attributes('stroke-dasharray')).toBe('6 4');
    expect(line('script').find('.wc-line').attributes('stroke-dasharray')).toBe('2 3');
    expect(line('deliverables').findAll('[data-marker=circle]')).toHaveLength(4);
    expect(line('agent').findAll('[data-marker=square]')).toHaveLength(4);
    expect(line('script').findAll('[data-marker=triangle]')).toHaveLength(4);
    // Every line has a point per period, the empty one at 0 (on the base line).
    expect(line('deliverables').find('.wc-line').attributes('d')!.split(/[ML]/).filter(Boolean)).toHaveLength(4);
    // The left axis counts, the right axis hours.
    expect(w.find('[data-test=work-chart-axis-left]').text()).toContain('4');
    expect(w.find('[data-test=work-chart-axis-right]').text()).toContain('h');
  });

  it('the legend buttons hide and show each line', async () => {
    const w = chart();
    const key = w.find('[data-test=work-chart-legend-agent]');
    expect(key.attributes('aria-pressed')).toBe('true');
    await key.trigger('click');
    expect(key.attributes('aria-pressed')).toBe('false');
    expect(w.find('[data-test=work-chart-line-agent]').exists()).toBe(false);
    expect(w.find('[data-test=work-chart-line-script]').exists()).toBe(true);
    await w.find('[data-test=work-chart-legend-script]').trigger('click');
    expect(w.find('[data-test=work-chart-axis-right]').exists()).toBe(false); // no hours line: no hours axis
    await w.find('[data-test=work-chart-legend-deliverables]').trigger('click');
    expect(w.find('[data-test=work-chart-axis-left]').exists()).toBe(false);
    await key.trigger('click');
    expect(key.attributes('aria-pressed')).toBe('true');
    expect(w.find('[data-test=work-chart-line-agent]').exists()).toBe(true);
  });

  it('Show as table gives the values of every period', async () => {
    const w = chart();
    await w.find('[data-test=work-chart-table-toggle]').trigger('click');
    expect(w.find('[data-test=work-chart-svg]').exists()).toBe(false);
    const rows = w.findAll('[data-test=work-chart-table-row]').map((r) => r.findAll('th,td').map((c) => c.text()));
    expect(rows).toEqual([
      [periodTitle(day(0), 'day'), '3', '1', '2', '0', '3 h', '0.5 h'],
      [periodTitle(day(1), 'day'), '4', '0', '3', '1', '12 h', '0 h'],
      [periodTitle(day(2), 'day'), '0', '0', '0', '0', '0 h', '0 h'],
      [periodTitle(day(3), 'day'), '5', '4', '1', '0', '1.5 h', '2 h'],
    ]);
    await w.find('[data-test=work-chart-table-toggle]').trigger('click');
    expect(w.find('[data-test=work-chart-svg]').exists()).toBe(true);
  });

  it('the tooltip splits the deliverables and breaks a point down; the footnote is shown', async () => {
    const w = chart({ breakdowns: [{ label: 'Desk PC', buckets: [b(1, 1, 0, 0, 2, 0)] }, { label: 'Laptop', buckets: [] }], footnote: '2 of 3 computers' });
    const svg = w.find('[data-test=work-chart-svg]');
    await svg.trigger('keydown', { key: 'ArrowRight' });
    await svg.trigger('keydown', { key: 'ArrowRight' });
    const tip = w.find('[data-test=work-chart-tooltip]');
    expect(tip.text()).toContain(periodTitle(day(1), 'day'));
    expect(tip.text()).toContain('4 deliverables: 0 completed, 3 open, 1 closed');
    expect(tip.text()).toContain('Agent work: 12 h');
    const parts = tip.find('[data-test=work-chart-tooltip-breakdown]').findAll('li').map((l) => l.text().replace(/\s+/g, ' '));
    expect(parts).toEqual(['Desk PC: 1 deliverables, 2 h agent, 0 h script', 'Laptop: no data']);
    expect(w.find('[data-test=work-chart-footnote]').text()).toBe('2 of 3 computers');
    await svg.trigger('keydown', { key: 'Escape' });
    expect(w.find('[data-test=work-chart-tooltip]').exists()).toBe(false);
  });

  it('no periods: says so, no lines', () => {
    const w = chart({ buckets: [] });
    expect(w.find('[data-test=work-chart-empty]').exists()).toBe(true);
    expect(w.find('[data-test=work-chart-svg]').exists()).toBe(false);
  });
});

describe('the bucket switch, remembered per page', () => {
  it('a choice is emitted and remembered under the page key only', async () => {
    const w = chart({ storageKey: 'page-a' });
    expect(w.find('[data-test=work-chart-bucket-day]').attributes('aria-pressed')).toBe('true');
    await w.find('[data-test=work-chart-bucket-month]').trigger('click');
    expect(w.emitted('bucket-change')).toEqual([['month']]);
    expect(rememberedBucket('page-a')).toBe('month');
    expect(rememberedBucket('page-b')).toBeNull();
  });

  it('a host that did not read the remembered bucket is told it on mount; another page is not', () => {
    rememberBucket('page-a', 'quarter');
    expect(chart({ storageKey: 'page-a' }).emitted('bucket-change')).toEqual([['quarter']]);
    expect(chart({ storageKey: 'page-b' }).emitted('bucket-change')).toBeUndefined();
    expect(chart({ storageKey: 'page-a', bucket: 'quarter' }).emitted('bucket-change')).toBeUndefined();
  });

  it('a stored value that is not a bucket is ignored', () => {
    localStorage.setItem('yawble.workChart.bucket:page-a', 'fortnight');
    expect(rememberedBucket('page-a')).toBeNull();
  });
});

describe('<yawble-work-chart>', () => {
  it('mounts with its styles in the shadow root and emits bucket-change', async () => {
    const { TAG, defineWorkChart } = await import('../../src/renderer/src/charts/widget');
    expect(TAG).toBe('yawble-work-chart');
    defineWorkChart(); // a second define does not throw
    expect(customElements.get('yawble-work-chart')).toBeTruthy();
    const el = document.createElement('yawble-work-chart') as HTMLElement & Record<string, unknown>;
    el.buckets = buckets; el.bucket = 'day'; el.footnote = '2 of 3 computers'; el.storageKey = 'cloud-wg';
    const got: unknown[] = [];
    el.addEventListener('bucket-change', (e) => got.push((e as CustomEvent).detail));
    document.body.appendChild(el);
    await nextTick(); await nextTick();
    const root = el.shadowRoot!;
    expect(root).toBeTruthy();
    expect(root.querySelector('[data-test=work-chart-line-agent]')).toBeTruthy();
    expect(root.querySelector('[data-test=work-chart-footnote]')?.textContent).toBe('2 of 3 computers');
    expect(root.querySelector('style')).toBeTruthy();
    (root.querySelector('[data-test=work-chart-bucket-week]') as HTMLButtonElement).click();
    await nextTick();
    expect(got).toEqual([['week']]);
    expect(rememberedBucket('cloud-wg')).toBe('week');
    el.remove();
  });
});
