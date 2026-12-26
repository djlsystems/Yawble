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
import { agentLine, defaultBucket, hoursText, niceScale, periodTitle, rememberBucket, rememberedBucket } from '../../src/renderer/src/charts/workChart';
import type { WorkBucket } from '../../src/shared/workSeries';

const H = 3_600_000;
const day = (n: number) => new Date(Date.UTC(2026, 10, 1 + n)).toISOString();
const b = (n: number, open: number, completed: number, closed: number, agentH: number, scriptH: number): WorkBucket =>
  ({ start: day(n), deliverables: { open, completed, closed }, agentMs: agentH * H, scriptMs: scriptH * H });
/** A bucket as a core with busy hours and agent counts gives it. */
const nb = (n: number, open: number, completed: number, closed: number, agentH: number, scriptH: number, busyH: number, agents: number, peakAgents: number): WorkBucket =>
  ({ ...b(n, open, completed, closed, agentH, scriptH), busyMs: busyH * H, agents, peakAgents });
const buckets: WorkBucket[] = [nb(0, 2, 1, 0, 3, 0.5, 2, 3, 2), nb(1, 3, 0, 1, 12, 0, 4.6, 8, 7), nb(2, 0, 0, 0, 0, 0, 0, 0, 0), nb(3, 1, 4, 0, 1.5, 2, 1.5, 1, 1)];
/** The same periods from an older core: no busyMs, agents or peakAgents. */
const older: WorkBucket[] = [b(0, 2, 1, 0, 3, 0.5), b(1, 3, 0, 1, 12, 0), b(2, 0, 0, 0, 0, 0), b(3, 1, 4, 0, 1.5, 2)];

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
  it('draws four lines told apart by dash and marker, not only colour', () => {
    const w = chart();
    const line = (id: string) => w.find(`[data-test=work-chart-line-${id}]`);
    expect(line('deliverables').find('.wc-line').attributes('data-dash')).toBe('solid');
    expect(line('agent').find('.wc-line').attributes('stroke-dasharray')).toBe('6 4');
    expect(line('busy').find('.wc-line').attributes('stroke-dasharray')).toBe('10 3 2 3');
    expect(line('script').find('.wc-line').attributes('stroke-dasharray')).toBe('2 3');
    expect(line('deliverables').findAll('[data-marker=circle]')).toHaveLength(4);
    expect(line('agent').findAll('[data-marker=square]')).toHaveLength(4);
    expect(line('busy').findAll('[data-marker=diamond]')).toHaveLength(4);
    expect(line('script').findAll('[data-marker=triangle]')).toHaveLength(4);
    const dashes = ['agent', 'busy', 'script'].map((id) => line(id).find('.wc-line').attributes('stroke-dasharray'));
    expect(new Set(dashes).size).toBe(3);
    const labels = w.findAll('.wc-key').map((k) => k.text());
    expect(labels).toEqual(['Deliverables', 'Agent hours (all agents added up)', 'Busy hours', 'Script run time', 'Host run time']);
    expect(w.text()).not.toContain('Agent work');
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
    expect(w.find('[data-test=work-chart-axis-right]').exists()).toBe(true); // Busy hours still on the hours axis
    const busy = w.find('[data-test=work-chart-legend-busy]');
    await busy.trigger('click');
    expect(busy.attributes('aria-pressed')).toBe('false');
    expect(w.find('[data-test=work-chart-line-busy]').exists()).toBe(false);
    await w.find('[data-test=work-chart-legend-host]').trigger('click');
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
    expect(w.findAll('[data-test=work-chart-table] thead th').map((c) => c.text())).toEqual(
      ['Period', 'Deliverables', 'Completed', 'Open', 'Closed', 'Agent hours', 'Busy hours', 'Agents', 'Peak', 'Script run time', 'Host run time']);
    expect(rows).toEqual([
      [periodTitle(day(0), 'day'), '3', '1', '2', '0', '3 h', '2 h', '3', '2', '0.5 h', '—'],
      [periodTitle(day(1), 'day'), '4', '0', '3', '1', '12 h', '4.6 h', '8', '7', '0 h', '—'],
      [periodTitle(day(2), 'day'), '0', '0', '0', '0', '0 h', '0 h', '0', '0', '0 h', '—'],
      [periodTitle(day(3), 'day'), '5', '4', '1', '0', '1.5 h', '1.5 h', '1', '1', '2 h', '—'],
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
    expect(tip.text()).toContain('Agent hours (all agents added up): 12 h');
    expect(tip.find('[data-test=work-chart-tooltip-busy]').text()).toBe('Busy hours: 4.6 h');
    expect(tip.find('[data-test=work-chart-tooltip-agents]').text()).toBe('Agents: 8, up to 7 at once, 2.6 on average while busy');
    const parts = tip.find('[data-test=work-chart-tooltip-breakdown]').findAll('li').map((l) => l.text().replace(/\s+/g, ' '));
    expect(parts).toEqual(['Desk PC: 1 deliverables, 2 h agent, 0 h script', 'Laptop: no data']);
    expect(w.find('[data-test=work-chart-footnote]').text()).toBe('2 of 3 computers');
    await svg.trigger('keydown', { key: 'Escape' });
    expect(w.find('[data-test=work-chart-tooltip]').exists()).toBe(false);
  });

  describe('tipNote', () => {
    const open = async (w: ReturnType<typeof chart>) => {
      const svg = w.find('[data-test=work-chart-svg]');
      await svg.trigger('keydown', { key: 'ArrowRight' });
      return w.find('[data-test=work-chart-tooltip]');
    };
    it('none (not given, or empty): no element in the popover or the table', async () => {
      for (const props of [{}, { tipNote: '' }]) {
        const w = chart(props);
        const tip = await open(w);
        expect(tip.find('[data-test=work-chart-tooltip-note]').exists()).toBe(false);
        await w.find('[data-test=work-chart-table-toggle]').trigger('click');
        expect(w.find('[data-test=work-chart-table-note]').exists()).toBe(false);
      }
    });
    it('one name: the popover\'s last line, after the breakdown', async () => {
      const w = chart({ tipNote: 'Desk PC', breakdowns: [{ label: 'Laptop', buckets: [] }] });
      const tip = await open(w);
      const note = tip.find('[data-test=work-chart-tooltip-note]');
      expect(note.text()).toBe('Desk PC');
      expect(tip.element.lastElementChild).toBe(note.element);
    });
    it('a long text, and one long name without spaces, stays in the popover and may wrap', async () => {
      const long = 'x'.repeat(400);
      const w = chart({ tipNote: `${long} and a long sentence that goes on and on` });
      const tip = await open(w);
      expect(tip.find('[data-test=work-chart-tooltip-note]').text()).toContain(long);
      const { readFileSync } = await import('node:fs');
      const css = readFileSync(join(__dirname, '../../src/renderer/src/charts/workChart.css'), 'utf8');
      const rule = /\.wc-tip-note \{([^}]*)\}/.exec(css)![1];
      expect(rule).toContain('overflow-wrap: anywhere');
      expect(rule).toContain('var(--muted');
      expect(/\.wc-tip \{[^}]*max-width/.test(css)).toBe(true);
    });
    it('markup in a note shows as text; no element is made', async () => {
      const w = chart({ tipNote: '<img src=x onerror=alert(1)><b>bold</b>' });
      const tip = await open(w);
      const note = tip.find('[data-test=work-chart-tooltip-note]');
      expect(note.text()).toBe('<img src=x onerror=alert(1)><b>bold</b>');
      expect(note.element.children).toHaveLength(0);
      expect(w.find('.wc-plot img, .wc-plot b').exists()).toBe(false);
    });
    it('the table view: the text under the table, outside its scrolling box, above the footnote', async () => {
      const w = chart({ tipNote: '<i>one</i> note', footnote: 'foot' });
      await w.find('[data-test=work-chart-table-toggle]').trigger('click');
      const note = w.find('[data-test=work-chart-table-note]');
      expect(note.text()).toBe('<i>one</i> note');
      expect(note.element.children).toHaveLength(0);
      expect(w.find('.wc-table-wrap').element.contains(note.element)).toBe(false);
      expect(w.find('.wc-table-wrap').element.nextElementSibling).toBe(note.element);
      expect(note.element.nextElementSibling).toBe(w.find('[data-test=work-chart-footnote]').element);
      expect(w.find('[data-test=work-chart-tooltip-note]').exists()).toBe(false);
    });
    it('no title in the plot (svg, lines, points, popover); the legend buttons keep theirs', async () => {
      const w = chart({ tipNote: 'a note' });
      await open(w);
      expect(w.find('.wc-plot').findAll('[title]')).toHaveLength(0);
      expect(w.find('.wc-plot').findAll('title')).toHaveLength(0);
      expect(w.findAll('.wc-legend button[title]')).toHaveLength(5);
    });
  });

  it('a period with no busy time says "no agent ran"', async () => {
    const w = chart();
    const svg = w.find('[data-test=work-chart-svg]');
    for (let k = 0; k < 3; k++) await svg.trigger('keydown', { key: 'ArrowRight' });
    const tip = w.find('[data-test=work-chart-tooltip]');
    expect(tip.text()).toContain(periodTitle(day(2), 'day'));
    expect(tip.find('[data-test=work-chart-tooltip-agents]').text()).toBe('no agent ran');
    expect(tip.find('[data-test=work-chart-tooltip-busy]').text()).toBe('Busy hours: 0 h');
  });

  it('an older core without busyMs, agents and peakAgents: no Busy points, no agent line, dashes in the table, not 0', async () => {
    const w = chart({ buckets: older });
    expect(w.find('[data-test=work-chart-legend-busy]').exists()).toBe(true);
    const busy = w.find('[data-test=work-chart-line-busy]');
    expect(busy.findAll('[data-marker=diamond]')).toHaveLength(0);
    expect(busy.find('.wc-line').attributes('d') ?? '').toBe('');
    // The other lines are as before.
    expect(w.find('[data-test=work-chart-line-agent]').findAll('[data-marker=square]')).toHaveLength(4);
    const svg = w.find('[data-test=work-chart-svg]');
    await svg.trigger('keydown', { key: 'ArrowRight' });
    await svg.trigger('keydown', { key: 'ArrowRight' });
    const tip = w.find('[data-test=work-chart-tooltip]');
    expect(tip.text()).toContain('Agent hours (all agents added up): 12 h');
    expect(tip.find('[data-test=work-chart-tooltip-agents]').exists()).toBe(false);
    expect(tip.find('[data-test=work-chart-tooltip-busy]').exists()).toBe(false);
    expect(tip.text()).not.toContain('no agent ran');
    await w.find('[data-test=work-chart-table-toggle]').trigger('click');
    const rows = w.findAll('[data-test=work-chart-table-row]').map((r) => r.findAll('th,td').map((c) => c.text()));
    expect(rows[1]).toEqual([periodTitle(day(1), 'day'), '4', '0', '3', '1', '12 h', '—', '—', '—', '0 h', '—']);
    expect(rows[2].slice(6, 9)).toEqual(['—', '—', '—']);
  });

  it('a period without busy hours is a gap in the Busy line, not a drop to 0', () => {
    const w = chart({ buckets: [buckets[0], older[1], buckets[2], buckets[3]] });
    const busy = w.find('[data-test=work-chart-line-busy]');
    expect(busy.findAll('[data-marker=diamond]')).toHaveLength(3);
    const d = busy.find('.wc-line').attributes('d')!;
    expect(d.match(/M/g)).toHaveLength(2);
    expect(d.match(/L/g)).toHaveLength(1);
  });

  describe('Host run time', () => {
    const withHost = buckets.map((bk, i) => ({ ...bk, hostMs: [2, 0, 0, 5.5][i] * H }));
    const hostLine = (w: ReturnType<typeof chart>) => w.find('[data-test=work-chart-line-host]');

    it('is drawn on the right axis with its own dash and marker when the buckets carry hostMs', () => {
      const w = chart({ buckets: withHost });
      const line = hostLine(w);
      expect(line.exists()).toBe(true);
      expect(line.find('.wc-line').attributes('stroke-dasharray')).toBe('1 3 6 3');
      expect(line.findAll('[data-marker=cross]')).toHaveLength(4);
      const dashes = ['agent', 'busy', 'script', 'host'].map((id) => w.find(`[data-test=work-chart-line-${id}]`).find('.wc-line').attributes('stroke-dasharray'));
      expect(new Set(dashes).size).toBe(4);
      expect(line.find('.wc-line').attributes('d')!.split(/[ML]/).filter(Boolean)).toHaveLength(4);
      expect(w.findAll('.wc-key').map((k) => k.text())).toEqual(['Deliverables', 'Agent hours (all agents added up)', 'Busy hours', 'Script run time', 'Host run time']);
      expect(w.find('[data-test=work-chart-legend-host]').attributes('title')).toContain('two runs for an hour are 2 h');
      // The right axis reaches the largest hours value, Host's 5.5 h included (not the agent line's 12 h alone: the axis is shared).
      expect(w.find('[data-test=work-chart-axis-right]').text()).toContain('h');
    });

    it('the legend button hides and shows it; the others stay', async () => {
      const w = chart({ buckets: withHost });
      const key = w.find('[data-test=work-chart-legend-host]');
      expect(key.attributes('aria-pressed')).toBe('true');
      await key.trigger('click');
      expect(key.attributes('aria-pressed')).toBe('false');
      expect(hostLine(w).exists()).toBe(false);
      for (const id of ['deliverables', 'agent', 'busy', 'script']) expect(w.find(`[data-test=work-chart-line-${id}]`).exists()).toBe(true);
      await key.trigger('click');
      expect(key.attributes('aria-pressed')).toBe('true');
      expect(hostLine(w).findAll('[data-marker=cross]')).toHaveLength(4);
    });

    it('the table has a Host run time column with the hours, a dash for a period without hostMs', async () => {
      const mixed = [withHost[0], older[1], withHost[2], withHost[3]];
      const w = chart({ buckets: mixed });
      await w.find('[data-test=work-chart-table-toggle]').trigger('click');
      const heads = w.findAll('[data-test=work-chart-table] thead th').map((c) => c.text());
      expect(heads[heads.length - 1]).toBe('Host run time');
      const rows = w.findAll('[data-test=work-chart-table-row]').map((r) => r.findAll('th,td').map((c) => c.text()));
      expect(rows.map((r) => r[r.length - 1])).toEqual(['2 h', '—', '0 h', '5.5 h']);
      expect(rows.every((r) => r.length === heads.length)).toBe(true);
    });

    it('the tooltip has a Host run time row; it is not added into Agent, Busy or Script', async () => {
      const w = chart({ buckets: withHost });
      const svg = w.find('[data-test=work-chart-svg]');
      await svg.trigger('keydown', { key: 'Home' });
      const tip = w.find('[data-test=work-chart-tooltip]');
      expect(tip.find('[data-test=work-chart-tooltip-host]').text()).toBe('Host run time: 2 h');
      expect(tip.text()).toContain('Agent hours (all agents added up): 3 h');
      expect(tip.find('[data-test=work-chart-tooltip-busy]').text()).toBe('Busy hours: 2 h');
      expect(tip.text()).toContain('Script run time: 0.5 h');
      await w.find('[data-test=work-chart-legend-host]').trigger('click');
      expect(w.find('[data-test=work-chart-tooltip-host]').exists()).toBe(false);
    });

    it('absent hostMs (an older core): no Host points, no tooltip row, no crash, never 0; the other lines are unchanged', async () => {
      for (const set of [buckets, older]) {
        const w = chart({ buckets: set });
        expect(w.find('[data-test=work-chart-legend-host]').exists()).toBe(true);
        expect(hostLine(w).findAll('[data-marker=cross]')).toHaveLength(0);
        expect(hostLine(w).find('.wc-line').attributes('d') ?? '').toBe('');
        expect(w.find('[data-test=work-chart-line-agent]').findAll('[data-marker=square]')).toHaveLength(4);
        expect(w.find('[data-test=work-chart-line-script]').findAll('[data-marker=triangle]')).toHaveLength(4);
        await w.find('[data-test=work-chart-svg]').trigger('keydown', { key: 'Home' });
        expect(w.find('[data-test=work-chart-tooltip]').text()).not.toContain('Host run time');
      }
    });

    it('a period without hostMs is a gap in the Host line, not a drop to 0', () => {
      const w = chart({ buckets: [withHost[0], older[1], withHost[2], withHost[3]] });
      const line = hostLine(w);
      expect(line.findAll('[data-marker=cross]')).toHaveLength(3);
      const d = line.find('.wc-line').attributes('d')!;
      expect(d.match(/M/g)).toHaveLength(2);
      expect(d.match(/L/g)).toHaveLength(1);
    });

    it('a negative or non-numeric hostMs is not drawn either', () => {
      const bad = [{ ...withHost[0], hostMs: -1 }, { ...withHost[1], hostMs: Number.NaN }, { ...withHost[2], hostMs: '3' as unknown as number }, withHost[3]];
      const w = chart({ buckets: bad });
      expect(hostLine(w).findAll('[data-marker=cross]')).toHaveLength(1);
    });
  });

  it('the agent line: agents, peak and the average while busy, each part only when given', () => {
    expect(agentLine(nb(0, 0, 0, 0, 13, 0, 5, 8, 7))).toBe('Agents: 8, up to 7 at once, 2.6 on average while busy');
    expect(agentLine(nb(0, 0, 0, 0, 2, 0, 2, 1, 1))).toBe('Agents: 1, up to 1 at once, 1.0 on average while busy');
    expect(agentLine(nb(0, 0, 0, 0, 0, 0, 0, 0, 0))).toBe('no agent ran');
    expect(agentLine(b(0, 0, 0, 0, 3, 0))).toBeNull();
    expect(agentLine({ ...b(0, 0, 0, 0, 3, 0), busyMs: 2 * H })).toBe('1.5 on average while busy');
    expect(agentLine({ ...b(0, 0, 0, 0, 3, 0), busyMs: 2 * H, peakAgents: 2 })).toBe('Up to 2 at once, 1.5 on average while busy');
  });

  it('every date shown is in local time: no ISO or UTC string in the axis, the tooltip or the table, at every period size', async () => {
    // Starts that are not UTC midnight, as the core gives them for a zone west or east of UTC.
    const starts = ['2026-11-02T05:00:00.000Z', '2026-11-03T05:00:00.000Z', '2026-11-03T23:00:00.000Z'];
    const local = starts.map((s, i) => ({ ...buckets[i], start: s }));
    const isoOrUtc = /\d{4}-\d{2}-\d{2}|T\d{2}:\d{2}|\bUTC\b|\bGMT\b|\d{2}:\d{2}(:\d{2})?(\.\d+)?Z\b/;
    for (const bucket of ['day', 'week', 'month', 'quarter', 'year'] as const) {
      const w = chart({ buckets: local, bucket });
      const svg = w.find('[data-test=work-chart-svg]');
      expect(w.find('.wc-axis-x').text()).not.toMatch(isoOrUtc);
      for (let i = 0; i < local.length; i++) {
        await svg.trigger('keydown', { key: 'ArrowRight' });
        const tip = w.find('[data-test=work-chart-tooltip]').text();
        expect(tip).not.toMatch(isoOrUtc);
        expect(tip).toContain(periodTitle(local[i].start, bucket));
      }
      expect(svg.attributes('aria-label')).not.toMatch(isoOrUtc);
      await w.find('[data-test=work-chart-table-toggle]').trigger('click');
      const table = w.find('[data-test=work-chart-table]');
      expect(table.text()).not.toMatch(isoOrUtc);
      expect(table.findAll('[data-test=work-chart-table-row] th').map((c) => c.text())).toEqual(local.map((l) => periodTitle(l.start, bucket)));
      w.unmount();
    }
    // The labels are the local calendar day, not the UTC one.
    const d = new Date(starts[2]);
    expect(periodTitle(starts[2], 'day')).toBe(d.toLocaleDateString(undefined, { weekday: 'short', year: 'numeric', month: 'short', day: 'numeric' }));
    expect(periodTitle(starts[2], 'year')).toBe(String(d.getFullYear()));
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

  it('tipNote is a property once connected (not on a new element), and a set value (or the tip-note attribute) shows inside the shadow root', async () => {
    const { defineWorkChart } = await import('../../src/renderer/src/charts/widget');
    defineWorkChart();
    // Vue defines a custom element's property accessors when the element is connected, not when it is created: before
    // that `'tipNote' in el` is false (so it cannot tell a widget that knows the property from one that does not).
    // A page asks a connected element instead.
    const probe = document.createElement('yawble-work-chart');
    expect('tipNote' in probe).toBe(false);
    (probe as HTMLElement & Record<string, unknown>).buckets = buckets;
    (probe as HTMLElement & Record<string, unknown>).bucket = 'day';
    document.body.appendChild(probe);
    await nextTick();
    expect('tipNote' in probe).toBe(true);
    probe.remove();
    const el = document.createElement('yawble-work-chart') as HTMLElement & Record<string, unknown>;
    el.buckets = buckets; el.bucket = 'day'; el.tipNote = 'Set as a property';
    document.body.appendChild(el);
    await nextTick(); await nextTick();
    const root = el.shadowRoot!;
    const svg = root.querySelector('[data-test=work-chart-svg]') as SVGSVGElement;
    svg.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowRight', bubbles: true }));
    await nextTick();
    expect(root.querySelector('[data-test=work-chart-tooltip-note]')?.textContent).toBe('Set as a property');
    el.setAttribute('tip-note', 'From the attribute');
    await nextTick();
    expect(root.querySelector('[data-test=work-chart-tooltip-note]')?.textContent).toBe('From the attribute');
    el.remove();
  });
});
