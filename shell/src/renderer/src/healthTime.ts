const pad = (n: number) => String(n).padStart(2, '0');
const plural = (n: number, one: string) => `${n} ${one}${n === 1 ? '' : 's'}`;

/**
 * When Health's checks last ran, in local time: "Checked 14:02, 3 hours ago" today, "Checked 3 Dec 14:02, 2 days ago"
 * on another day. A time that cannot be read says so; a time ahead of the clock reads "just now".
 */
export function checkedText(at: string, now: number = Date.now()): string {
  const t = new Date(at);
  if (Number.isNaN(t.getTime())) return 'Checked at an unknown time';
  const today = new Date(now);
  const sameDay = t.getFullYear() === today.getFullYear() && t.getMonth() === today.getMonth() && t.getDate() === today.getDate();
  const clock = `${pad(t.getHours())}:${pad(t.getMinutes())}`;
  const when = sameDay ? clock : `${t.toLocaleDateString(undefined, { day: 'numeric', month: 'short' })} ${clock}`;
  const s = Math.max(0, (now - t.getTime()) / 1000);
  const ago = s < 60 ? 'just now'
    : s < 3600 ? `${plural(Math.floor(s / 60), 'minute')} ago`
    : s < 86400 ? `${plural(Math.floor(s / 3600), 'hour')} ago`
    : `${plural(Math.floor(s / 86400), 'day')} ago`;
  return `Checked ${when}, ${ago}`;
}
