// @vitest-environment happy-dom
// The three tiles above the Deliverables page's chart, against a FAKE core that places completions in buckets as the
// core does (from the start of the bucket holding `from`): teams, agents working now, in progress / completed with the
// day the count begins. The status chip never changes them; a number that is not known is a dash, never 0.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import type { WorkBucket, WorkBucketSize } from '../../src/shared/workSeries';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { bucketsIn, completedOver, defaultBucket, fittingBucket, rememberBucket, rememberedBucket, sinceText } from '../../src/renderer/src/charts/workChart';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';

// Every time here is a local one, so the file holds in any zone the run is started in (TZ=Pacific/Auckland npx vitest ...).
const at = (y: number, m: number, d: number, h = 0, min = 0) => new Date(y, m - 1, d, h, min);
const NOW = at(2026, 12, 24, 12).getTime(); // a Thursday

function floor(d: Date, b: WorkBucketSize): Date {
  const [y, m, day] = [d.getFullYear(), d.getMonth(), d.getDate()];
  if (b === 'day') return new Date(y, m, day);
  if (b === 'week') return new Date(y, m, day - ((d.getDay() + 6) % 7));
  if (b === 'month') return new Date(y, m, 1);
  return b === 'quarter' ? new Date(y, Math.floor(m / 3) * 3, 1) : new Date(y, 0, 1);
}
function next(d: Date, b: WorkBucketSize): Date {
  const [y, m, day] = [d.getFullYear(), d.getMonth(), d.getDate()];
  if (b === 'day') return new Date(y, m, day + 1);
  if (b === 'week') return new Date(y, m, day + 7);
  return b === 'month' ? new Date(y, m + 1, 1) : b === 'quarter' ? new Date(y, m + 3, 1) : new Date(y + 1, 0, 1);
}
/** The core's buckets for a question, each completion in the bucket of its time; more than 1000 are refused. */
function bucketsOf(p: any, done: string[]): WorkBucket[] {
  const out: WorkBucket[] = [];
  const to = Date.parse(p.to);
  let from = floor(new Date(p.from), p.bucket);
  do {
    if (out.length === 1000) throw Object.assign(new Error('that is more than 1000'), { code: 'bad_params' });
    const end = next(from, p.bucket);
    const completed = done.filter((t) => Date.parse(t) >= from.getTime() && Date.parse(t) < end.getTime()).length;
    out.push({ start: from.toISOString(), deliverables: { open: 0, completed, closed: 0 }, agentMs: 0, scriptMs: 0 });
    from = end;
  } while (from.getTime() < to);
  return out;
}

const DONE = [at(2026, 12, 24, 10), at(2026, 12, 10, 10), at(2026, 11, 26, 10), at(2026, 11, 20, 10), at(2026, 6, 1, 10), at(2024, 2, 1, 10)].map((d) => d.toISOString());
interface Fake { api: YawbleApi; series: any[]; answer: (p: any) => unknown; list: (p: any) => unknown; open: number }
function fake(): Fake {
  const f: Fake = {
    series: [], open: 3, api: null as unknown as YawbleApi,
    // The chart's own question (a chip's state) gives other numbers than the one with every state.
    answer: (p) => ({ buckets: bucketsOf(p, p.filter.state === 'all' ? (p.filter.teamId ? DONE.slice(0, 1) : DONE) : p.filter.state === 'done' ? DONE.slice(0, 2) : []) }),
    list: (p) => ({ deliverables: [], counts: { all: 9, open: p.teamId ? 1 : f.open, needsYou: 0, done: 6, closed: 0, completedToday: 1, retros: 2 }, truncated: false, backlog: true, now: '' }),
  };
  f.api = {
    call: async (method: string, params: any) => {
      if (method === 'stats.workSeries') { f.series.push(params); return f.answer(params); }
      if (method === 'deliverables.list') return f.list(params);
      if (method === 'deliverables.get') return new Promise(() => {}); // an opened one stays loading
      return method === 'goals.list' ? { goals: [{ id: 4, name: 'G' }] } : {};
    },
  } as unknown as YawbleApi;
  return f;
}
const TEAMS = [{ id: 'tm1', name: 'payments', running: 2 }, { id: 'tm2', name: 'billing', running: 1 }, { id: 'tm3', name: 'old', running: 4, archived: true }] as TeamSummary[];
async function page(f: Fake, props: Record<string, unknown> = {}) {
  const w = mount(DeliverablesView, { props: { teams: TEAMS, api: f.api, pollMs: 600_000, ...props }, attachTo: document.body });
  await flushPromises();
  return w;
}
type Page = Awaited<ReturnType<typeof page>>;
const n = (w: Page, tile: string) => w.get(`[data-test=tile-${tile}] .n`).text();
const since = (w: Page) => w.get('[data-test=tile-deliverables-since]').text();
const poll = async (w: Page) => { await (w.vm as unknown as { $: { setupState: { load: () => Promise<void> } } }).$.setupState.load(); await flushPromises(); };
const chip = async (w: Page, c: string) => { await w.get(`[data-test=deliverables-chip-${c}]`).trigger('click'); await flushPromises(); };
const range = async (w: Page, r: string) => { await w.get('[data-test=deliverables-work-range]').setValue(r); await flushPromises(); };
const wholes = (f: Fake) => f.series.filter((p) => p.filter.state === 'all').length;
function hold() { let go!: (v: unknown) => void; const p = new Promise((r) => { go = r; }); return { p, go }; }

enableAutoUnmount(afterEach);
beforeEach(() => {
  localStorage.clear();
  history.replaceState(null, '', '/');
  vi.useFakeTimers({ toFake: ['Date'] });
  vi.setSystemTime(NOW);
});
afterEach(() => { vi.useRealTimers(); vi.unstubAllGlobals(); applyRemoteAccess('full'); });

describe('the tiles', () => {
  it('stand above the chart and the list, with their words, icons and numbers', async () => {
    const w = await page(fake());
    const html = w.html();
    const order = ['deliverables-chips', 'deliverables-tiles', 'deliverables-work-chart', 'deliverables-split'].map((t) => html.indexOf(`data-test="${t}"`));
    expect(order.every((x) => x >= 0)).toBe(true);
    expect([...order].sort((a, b) => a - b)).toEqual(order);
    expect([n(w, 'teams'), n(w, 'agents'), n(w, 'deliverables')]).toEqual(['2', '3', '3 / 3']); // the archived team is in neither
    expect(['teams', 'agents', 'deliverables'].map((t) => w.get(`[data-test=tile-${t}] .words`).text())).toEqual(['teams', 'agents working now', 'in progress / completed']);
    expect(w.findAll('[data-test=deliverables-tiles] svg')).toHaveLength(3);
    expect(w.get('[data-test=tile-agents] .tile-head').classes()).toContain('ok');
    expect(since(w)).toBe('since Nov 25'); // the 30th day back
    expect(w.find('[data-test=deliverables-summary]').exists()).toBe(true);
  });

  it('teams not loaded yet: a dash for teams and agents, the deliverables with their numbers', async () => {
    const w = await page(fake(), { teams: [], teamsLoading: true });
    expect([n(w, 'teams'), n(w, 'agents'), n(w, 'deliverables')]).toEqual(['–', '–', '3 / 3']);
    await w.setProps({ teams: [], teamsLoading: false });
    expect([n(w, 'teams'), n(w, 'agents')]).toEqual(['0', '0']);
  });

  it('the team filter: that team\'s agents and deliverables; the team count stays', async () => {
    const w = await page(fake());
    await w.get('[data-test=deliverables-team-filter]').setValue('tm2');
    await flushPromises();
    expect([n(w, 'teams'), n(w, 'agents'), n(w, 'deliverables')]).toEqual(['2', '1', '1 / 1']);
  });

  it('text, goal and the Retrospectives toggle are in the tile\'s question', async () => {
    const f = fake();
    const w = await page(f, { request: { goal: { id: 4, name: 'G' }, seq: 1 } });
    await w.get('[data-test=deliverables-retros-toggle]').setValue(true);
    await flushPromises();
    vi.useRealTimers();
    await w.get('[data-test=deliverables-search]').setValue('refund');
    expect(n(w, 'deliverables')).toBe('– / –'); // at once, before the question goes out
    await new Promise((r) => setTimeout(r, 260));
    await flushPromises();
    expect(f.series.at(-1).filter).toEqual({ q: 'refund', state: 'all', goal: 4, retros: true });
    expect(n(w, 'deliverables')).toMatch(/^3 \/ \d+$/);
  });

  it('on a phone: shown with the list, hidden (kept) while a deliverable is open', async () => {
    vi.stubGlobal('matchMedia', (q: string) => ({ matches: q.includes('max-width'), media: q, addEventListener() {}, removeEventListener() {} }));
    const f = fake();
    const row = { id: 'ENG-D1', title: 'One', state: 'open', status: 'idle', team: 'payments', teamId: 'tm1', members: [], item: null, time: null, startedAt: '2026-12-24T15:00:00Z', lastAt: '2026-12-24T15:00:00Z', messages: 1, busy: [] };
    const list = f.list;
    f.list = (p) => ({ ...(list(p) as object), deliverables: [row] });
    const w = await page(f);
    const tiles = w.get('[data-test=deliverables-tiles]').element as HTMLElement;
    expect(tiles.style.display).not.toBe('none');
    (w.vm as any).$.setupState.selected = 'ENG-D1';
    await flushPromises();
    expect(tiles.style.display).toBe('none');
  });

  it('over the Cloud Link they show, for a Visitor too', async () => {
    applyRemoteAccess('read');
    const f = fake();
    (f.api as unknown as { remote: boolean }).remote = true;
    const w = await page(f);
    expect([n(w, 'teams'), n(w, 'agents'), n(w, 'deliverables')]).toEqual(['2', '3', '3 / 3']);
  });
});

describe('the completed count and its day', () => {
  // The first bucket's day for each range in its default bucket, and the completions from that day on.
  for (const [id, bucket, day, done] of [
    ['7d', 'day', 'since Dec 18', 1], ['30d', 'day', 'since Nov 25', 3], ['90d', 'week', 'since Sep 21', 4], ['6m', 'week', 'since Jun 22', 4],
    ['1y', 'month', 'since Dec 1, 2025', 5], ['2y', 'month', 'since Dec 1, 2024', 5], ['5y', 'quarter', 'since Oct 1, 2021', 6],
  ] as const) {
    it(`${id} in its default ${bucket} buckets: ${day}, equal to the chart's sum`, async () => {
      const f = fake();
      const w = await page(f);
      await range(w, id);
      await chip(w, 'all');
      const ask = f.series.at(-1);
      expect(ask.bucket).toBe(bucket);
      expect(since(w)).toBe(day);
      expect(n(w, 'deliverables')).toBe(`3 / ${done}`);
      await w.get('[data-test=work-chart-table-toggle]').trigger('click');
      const sum = w.findAll('[data-test=work-chart-table-row]').reduce((s, r) => s + Number(r.findAll('td')[1].text()), 0);
      expect(sum).toBe(done);
    });
  }

  it('a period starting inside a bucket names and counts from the bucket\'s first day', async () => {
    const f = fake();
    const w = await page(f);
    await w.get('[data-test=work-chart-bucket-month]').trigger('click');
    await flushPromises();
    expect(new Date(f.series.at(-1).from).getDate()).toBe(25);
    expect(since(w)).toBe('since Nov 1');
    expect(n(w, 'deliverables')).toBe('3 / 4'); // 20 November is before the asked day, inside the first bucket
  });

  // Outside UTC one of these two moments has another date in UTC than here (the late one west of it, the early one east).
  for (const [h, min] of [[0, 5], [23, 55]] as const) {
    it(`is the local day where the UTC date differs (${h}:${min})`, async () => {
      vi.setSystemTime(at(2026, 12, 24, h, min));
      const f = fake();
      const w = await page(f);
      expect(f.series.at(-1).from).toBe(at(2026, 11, 25).toISOString());
      expect(since(w)).toBe('since Nov 25');
      expect(sinceText(at(2026, 11, 25, h, min).toISOString())).toBe('since Nov 25');
    });
  }

  it('Last 5 years with Day remembered: asked and shown by week, Day stays remembered and comes back', async () => {
    rememberBucket('deliverables', 'day');
    const f = fake();
    const w = await page(f);
    await range(w, '5y');
    expect(f.series.at(-1).bucket).toBe('week');
    expect(n(w, 'deliverables')).toBe('3 / 6');
    expect(w.get('[data-test=work-chart-bucket-week]').attributes('aria-pressed')).toBe('true');
    expect(rememberedBucket('deliverables')).toBe('day');
    // Opened anew at that range: the same, and no question more.
    w.unmount();
    const g = fake();
    const v = await page(g);
    expect(g.series.map((p) => p.bucket)).toEqual(['week', 'week']);
    expect(v.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
    await range(v, '30d');
    expect(g.series.at(-1).bucket).toBe('day');
  });
});

describe('the status chip', () => {
  it('leaves the tile as it is and does not ask its question again within the minute', async () => {
    const f = fake();
    const w = await page(f);
    expect(wholes(f)).toBe(1);
    for (const c of ['needs-you', 'done', 'closed', 'all', 'open']) {
      await chip(w, c);
      expect(n(w, 'deliverables'), c).toBe('3 / 3');
      expect(since(w), c).toBe('since Nov 25');
      expect(wholes(f), c).toBe(1);
    }
    vi.setSystemTime(NOW + 61_000);
    await poll(w);
    expect(wholes(f)).toBe(2);
  });

  it('All: one question serves the chart and the tile', async () => {
    localStorage.setItem('yawble.deliverables', JSON.stringify({ chip: 'all' }));
    const f = fake();
    const w = await page(f);
    expect(f.series).toHaveLength(1);
    expect(n(w, 'deliverables')).toBe('3 / 3');
    expect(w.find('[data-test=deliverables-work-chart]').exists()).toBe(true);
  });

  it('while a chip\'s list loads, the numbers stay', async () => {
    const f = fake();
    const w = await page(f);
    const late = hold();
    f.list = () => late.p;
    await chip(w, 'done');
    expect(n(w, 'deliverables')).toBe('3 / 3');
  });
});

describe('a number that is not known is a dash', () => {
  it('while loading, and when the core has no stats.workSeries or fails: the tiles stay, the chart is hidden', async () => {
    const f = fake();
    const first = hold();
    f.answer = () => first.p;
    const w = await page(f);
    expect(n(w, 'deliverables')).toBe('3 / –');
    expect(since(w)).toBe('');
    first.go({ buckets: 'none' });
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('3 / –');

    const g = fake();
    g.answer = () => { throw Object.assign(new Error('Unknown method'), { code: 'method_not_found' }); };
    const v = await page(g);
    expect(n(v, 'deliverables')).toBe('3 / –');
    expect(v.find('[data-test=deliverables-work-chart]').exists()).toBe(false);
  });

  it('the list failing: in progress is a dash, completed keeps its number', async () => {
    const f = fake();
    f.list = () => { throw new Error('gone'); };
    const w = await page(f);
    expect(n(w, 'deliverables')).toBe('– / 3');
  });

  it('from a change of range, bucket or filter until its own answer comes; an earlier question\'s answer is dropped', async () => {
    const f = fake();
    const w = await page(f);
    const real = f.answer;
    const held: { p: any; go: (v: unknown) => void }[] = [];
    f.answer = (p) => { const h = hold(); held.push({ p, go: h.go }); return h.p; };
    const whole = () => held.filter((h) => h.p.filter.state === 'all');

    await range(w, '7d');
    expect(n(w, 'deliverables')).toBe('3 / –');
    await range(w, '30d'); // back again: asked anew, and the 7 days' late answer is not taken
    whole()[0].go(real(whole()[0].p));
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('3 / –');
    whole()[1].go(real(whole()[1].p));
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('3 / 3');

    await w.get('[data-test=work-chart-bucket-week]').trigger('click');
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('3 / –');
    whole()[2].go(real(whole()[2].p));
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('3 / 3');

    await w.get('[data-test=deliverables-team-filter]').setValue('tm2');
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('1 / –');
  });

  it('a poll\'s repeat of the question keeps the number until the new answer; in progress follows each list', async () => {
    const f = fake();
    const w = await page(f);
    const later = hold();
    f.answer = () => later.p;
    f.open = 5;
    vi.setSystemTime(NOW + 61_000);
    await poll(w);
    expect(wholes(f)).toBe(2);
    expect(n(w, 'deliverables')).toBe('5 / 3');
    later.go({ buckets: [{ start: at(2026, 11, 25).toISOString(), deliverables: { open: 0, completed: 8, closed: 0 }, agentMs: 0, scriptMs: 0 }] });
    await flushPromises();
    expect(n(w, 'deliverables')).toBe('5 / 8');
  });
});

describe('the rules', () => {
  it('counts periods as the core does, and picks the next bucket within 1000', () => {
    expect(bucketsIn(at(2026, 12, 20), at(2026, 12, 21, 1), 'week')).toBe(2); // Sunday and Monday
    expect(bucketsIn(at(2026, 12, 21), at(2026, 12, 28), 'week')).toBe(1); // ends at the next week's first instant
    expect(bucketsIn(at(2025, 12, 31), at(2026, 1, 1, 1), 'quarter')).toBe(2);
    const to = at(2026, 12, 24, 12);
    const daysBack = (n: number) => new Date(2026, 11, 24 - (n - 1));
    expect(fittingBucket('day', daysBack(1000), to)).toBe('day');
    expect(fittingBucket('day', daysBack(1001), to)).toBe('week');
    expect(fittingBucket('day', at(1990, 1, 1), to)).toBe('month'); // 1,900 weeks do not fit either
    expect(fittingBucket('quarter', daysBack(1826), to)).toBe('quarter');
    for (const days of [7, 30, 90, 182, 365, 730, 1826]) {
      const b = defaultBucket(daysBack(days), to);
      expect(fittingBucket(b, daysBack(days), to)).toBe(b);
    }
  });

  it('completed is unknown without periods or counts; the year is named when it is not this year', () => {
    expect(completedOver(null)).toBeNull();
    expect(completedOver([])).toBeNull();
    expect(completedOver([{ start: 'x', agentMs: 0, scriptMs: 0 } as WorkBucket])).toBeNull();
    const now = new Date(NOW);
    expect(sinceText(at(2026, 11, 25).toISOString(), now)).toBe('since Nov 25');
    expect(sinceText(at(2025, 11, 25).toISOString(), now)).toBe('since Nov 25, 2025');
    expect(sinceText(at(2025, 12, 31, 23, 59).toISOString(), now)).toBe('since Dec 31, 2025'); // the local year, not UTC's
    expect(sinceText(at(2026, 1, 1).toISOString(), now)).toBe('since Jan 1');
    expect(sinceText('nonsense', now)).toBe('');
  });
});
