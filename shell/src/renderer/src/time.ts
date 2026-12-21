// The one place the shell turns a stored instant (UTC ISO text, a Date or epoch ms) into what a person reads.
// Every time shown is in the viewer's LOCAL zone; stored and sent times stay UTC instants.

export type Instant = string | number | Date | null | undefined;

const pad = (n: number, w = 2) => String(n).padStart(w, '0');

/** The instant as a Date, or null for empty or unparsable input. */
export function toDate(instant: Instant): Date | null {
  if (instant === null || instant === undefined || instant === '') return null;
  const d = instant instanceof Date ? new Date(instant.getTime()) : new Date(instant);
  return Number.isNaN(d.getTime()) ? null : d;
}

/** Local time of day, e.g. "2:05 PM" (the viewer's locale). '' for bad input. */
export function clock(instant: Instant): string {
  const d = toDate(instant);
  return d ? d.toLocaleTimeString([], { hour: 'numeric', minute: '2-digit' }) : '';
}

/** Local date, e.g. "12/20/2026" (the viewer's locale). '' for bad input. */
export function date(instant: Instant): string {
  const d = toDate(instant);
  return d ? d.toLocaleDateString() : '';
}

/** Local date and time (the viewer's locale). '' for bad input. */
export function dateTime(instant: Instant): string {
  const d = toDate(instant);
  return d ? d.toLocaleString() : '';
}

/** The local calendar day of the instant as 'YYYY-MM-DD'. '' for bad input. */
export function localDay(instant: Instant): string {
  const d = toDate(instant);
  return d ? `${pad(d.getFullYear(), 4)}-${pad(d.getMonth() + 1)}-${pad(d.getDate())}` : '';
}

/** Whether the instant falls on the viewer's local calendar day of `now`. False for bad input. */
export function isLocalToday(instant: Instant, now: Instant = Date.now()): boolean {
  const day = localDay(instant);
  return day !== '' && day === localDay(now);
}

/** The local time of day when the instant is on the local day of `now` ("2:05 PM"), else the local date and time ("12/19/2026, 2:05 PM"). '' for bad input. */
export function dayClock(instant: Instant, now: Instant = Date.now()): string {
  const d = toDate(instant);
  if (!d) return '';
  return isLocalToday(d, now) ? clock(d) : `${date(d)}, ${clock(d)}`;
}

/** The instant of 00:00 local on a 'YYYY-MM-DD' day (the first instant of that day when midnight is skipped by DST). null for bad input. */
export function localMidnight(ymd: string): Date | null {
  const m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(ymd);
  if (!m) return null;
  const [y, mo, da] = [Number(m[1]), Number(m[2]), Number(m[3])];
  const d = new Date(y, mo - 1, da, 0, 0, 0, 0);
  d.setFullYear(y); // years below 100 map to 19xx in the constructor
  if (Number.isNaN(d.getTime()) || d.getMonth() !== mo - 1 || d.getDate() !== da) return null;
  return d;
}

/** The last millisecond of a 'YYYY-MM-DD' local day (the next local midnight less 1 ms, so a 23h or 25h day is exact). null for bad input. */
export function localDayEnd(ymd: string): Date | null {
  const start = localMidnight(ymd);
  if (!start) return null;
  const next = new Date(start.getFullYear(), start.getMonth(), start.getDate() + 1, 0, 0, 0, 0);
  return new Date(next.getTime() - 1);
}

/** The value a <input type="datetime-local"> holds for the instant: local 'YYYY-MM-DDTHH:mm'. '' for bad input. */
export function localInput(instant: Instant): string {
  const d = toDate(instant);
  return d ? `${localDay(d)}T${pad(d.getHours())}:${pad(d.getMinutes())}` : '';
}

/** The instant a <input type="datetime-local"> value names, read as LOCAL time. null for empty or bad input. */
export function fromLocalInput(value: string): Date | null {
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2})?$/.test(value)) return null;
  return toDate(value);
}

/** "just now", "5 min ago", "3 h ago", "2 d ago" (or "in 5 min" for the future); older than 30 days falls back to the local date. '' for bad input. */
export function relative(instant: Instant, now: Instant = Date.now()): string {
  const d = toDate(instant);
  const n = toDate(now);
  if (!d || !n) return '';
  const diff = n.getTime() - d.getTime();
  const sec = Math.round(Math.abs(diff) / 1000);
  if (sec < 45) return 'just now';
  const unit = sec < 3600 ? `${Math.max(1, Math.round(sec / 60))} min`
    : sec < 86400 ? `${Math.round(sec / 3600)} h`
    : sec < 30 * 86400 ? `${Math.round(sec / 86400)} d`
    : '';
  if (!unit) return date(d);
  return diff >= 0 ? `${unit} ago` : `in ${unit}`;
}
