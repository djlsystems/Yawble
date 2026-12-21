import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest';

beforeAll(() => { process.env.TZ = 'America/New_York'; });
afterEach(() => { vi.useRealTimers(); });

const T = () => import('../../src/renderer/src/time');

describe('time module (viewer local zone, TZ=America/New_York)', () => {
  it('runs in the New York zone', () => {
    expect(new Date('2026-01-15T12:00:00Z').getTimezoneOffset()).toBe(300);
    expect(new Date('2026-07-15T12:00:00Z').getTimezoneOffset()).toBe(240);
  });

  it('accepts an ISO string, a Date or ms, and gives \'\' for bad input', async () => {
    const t = await T();
    const iso = '2026-07-15T18:30:00Z';
    for (const f of [t.clock, t.date, t.dateTime, t.localDay, t.localInput]) {
      expect(f(iso)).toBe(f(new Date(iso)));
      expect(f(iso)).toBe(f(Date.parse(iso)));
      expect(f('')).toBe('');
      expect(f('not a time')).toBe('');
      expect(f(null)).toBe('');
      expect(f(undefined)).toBe('');
      expect(f(NaN)).toBe('');
    }
    expect(t.relative('nope', Date.now())).toBe('');
    expect(t.relative(Date.now(), 'nope')).toBe('');
  });

  it('shows the local clock and day, not the UTC ones', async () => {
    const t = await T();
    expect(t.localInput('2026-07-15T18:30:00Z')).toBe('2026-07-15T14:30');
    expect(t.clock('2026-07-15T18:30:00Z')).toMatch(/^0?2:30\s?PM$/i);
    expect(t.dateTime('2026-07-15T18:30:00Z')).toContain('2:30');
    expect(t.date('2026-07-15T18:30:00Z')).toContain('15');
  });

  it('localDay changes at local midnight, not UTC midnight', async () => {
    const t = await T();
    expect(t.localDay('2026-07-16T03:59:59Z')).toBe('2026-07-15'); // 23:59:59 EDT
    expect(t.localDay('2026-07-16T04:00:00Z')).toBe('2026-07-16'); // 00:00:00 EDT
    expect(t.localDay('2026-12-20T04:59:59Z')).toBe('2026-12-19'); // 23:59:59 EST
    expect(t.localDay('2026-12-20T05:00:00Z')).toBe('2026-12-20');
    expect(t.localDay('2026-12-20T02:00:00Z')).toBe('2026-12-19'); // UTC day is already the 20th
  });

  it('localMidnight is the first instant of the local day and round-trips with localDay', async () => {
    const t = await T();
    expect(t.localMidnight('2026-07-16')!.toISOString()).toBe('2026-07-16T04:00:00.000Z');
    expect(t.localMidnight('2026-12-20')!.toISOString()).toBe('2026-12-20T05:00:00.000Z');
    for (const ymd of ['2026-03-07', '2026-03-08', '2026-03-09', '2026-10-31', '2026-11-01', '2026-11-02']) {
      const m = t.localMidnight(ymd)!;
      expect(t.localDay(m)).toBe(ymd);
      expect(t.localDay(m.getTime() - 1)).not.toBe(ymd);
    }
    expect(t.localMidnight('')).toBeNull();
    expect(t.localMidnight('2026-13-01')).toBeNull();
    expect(t.localMidnight('2026-02-30')).toBeNull();
    expect(t.localMidnight('12/20/2026')).toBeNull();
  });

  it('the spring-forward day is 23 hours and the fall-back day 25', async () => {
    const t = await T();
    const hours = (a: string, b: string) => (t.localMidnight(b)!.getTime() - t.localMidnight(a)!.getTime()) / 3600000;
    expect(hours('2026-03-08', '2026-03-09')).toBe(23);
    expect(hours('2026-11-01', '2026-11-02')).toBe(25);
    expect(hours('2026-03-07', '2026-03-08')).toBe(24);
    // the 25-hour day has the 01:30 wall time twice; both instants are on the same local day
    expect(t.localDay('2026-11-01T05:30:00Z')).toBe('2026-11-01'); // 01:30 EDT
    expect(t.localDay('2026-11-01T06:30:00Z')).toBe('2026-11-01'); // 01:30 EST
    expect(t.localDay('2026-11-02T04:59:59Z')).toBe('2026-11-01'); // 23:59:59 EST
    expect(t.localDay('2026-03-09T03:59:59Z')).toBe('2026-03-08'); // 23:59:59 EDT
  });

  it('localInput and fromLocalInput are inverse and read the box as local time', async () => {
    const t = await T();
    const at = '2026-07-15T18:30:00.000Z';
    expect(t.fromLocalInput(t.localInput(at))!.toISOString()).toBe(at);
    expect(t.fromLocalInput('2026-07-15T14:30')!.toISOString()).toBe(at);
    expect(t.fromLocalInput('')).toBeNull();
    expect(t.fromLocalInput('2026-07-15')).toBeNull();
    expect(t.fromLocalInput('2026-07-15T14:30:00Z')).toBeNull();
  });

  it('relative uses the fake clock and says just now / min / h / d, past and future', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-20T12:00:00Z'));
    const t = await T();
    const now = Date.now();
    expect(t.relative(now - 10_000)).toBe('just now');
    expect(t.relative(now + 10_000)).toBe('just now');
    expect(t.relative(now - 5 * 60_000)).toBe('5 min ago');
    expect(t.relative(now - 3 * 3600_000)).toBe('3 h ago');
    expect(t.relative(now - 2 * 86400_000)).toBe('2 d ago');
    expect(t.relative(now + 5 * 60_000)).toBe('in 5 min');
    expect(t.relative('2026-12-20T09:00:00Z', '2026-12-20T12:00:00Z')).toBe('3 h ago');
    expect(t.relative(now - 90 * 86400_000)).toBe(t.date(now - 90 * 86400_000));
  });

  it('localDayEnd is the last millisecond of the local day, also on the 23h and 25h days', async () => {
    const t = await T();
    expect(t.localDayEnd('2026-12-20')!.toISOString()).toBe('2026-12-21T04:59:59.999Z');
    expect(t.localDayEnd('2026-03-08')!.toISOString()).toBe('2026-03-09T03:59:59.999Z'); // 23h day: 05:00Z to 04:00Z
    expect(t.localDayEnd('2026-11-01')!.toISOString()).toBe('2026-11-02T04:59:59.999Z'); // 25h day: 04:00Z to 05:00Z
    expect(t.localDayEnd('2026-02-30')).toBeNull();
  });

  it('relative across local midnight counts elapsed time, not calendar days', async () => {
    const t = await T();
    // 23:50 EST on the 19th to 00:10 EST on the 20th is 20 minutes
    expect(t.relative('2026-12-20T04:50:00Z', '2026-12-20T05:10:00Z')).toBe('20 min ago');
    // across the 23h day: 24 elapsed hours is one day ago either way
    expect(t.relative('2026-03-08T12:00:00Z', '2026-03-09T12:00:00Z')).toBe('1 d ago');
  });
});
