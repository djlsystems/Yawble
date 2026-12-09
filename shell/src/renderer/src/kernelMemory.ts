// The kernel memory watchdog in words (Settings > Health's Kernel memory row) and its two thresholds (Settings >
// Guardrails > Limits, app.kernelPoolWarnPercent and app.kernelPoolHoldPercent), checked as the core checks them.
import type { KernelMemory } from '../../shared/coreTypes';
import { gbText } from './runMemory';
import { percentText } from './waiting';

/** The least and most either threshold may be, in % of this computer's memory. */
export const KernelPoolMinPercent = 5;
export const KernelPoolMaxPercent = 95;
export const KernelPoolWarnDefault = 25;
export const KernelPoolHoldDefault = 40;

const plural = (n: number, word: string) => `${n} ${word}${n === 1 ? '' : 's'}`;

/** How long the computer has been up: "3 days 4 hours", "5 hours 12 minutes", "8 minutes". */
export function uptimeText(seconds: number): string {
  const s = Number.isFinite(seconds) && seconds > 0 ? Math.floor(seconds) : 0;
  const days = Math.floor(s / 86400);
  const hours = Math.floor((s % 86400) / 3600);
  const minutes = Math.floor((s % 3600) / 60);
  if (days > 0) return hours > 0 ? `${plural(days, 'day')} ${plural(hours, 'hour')}` : plural(days, 'day');
  if (hours > 0) return minutes > 0 ? `${plural(hours, 'hour')} ${plural(minutes, 'minute')}` : plural(hours, 'hour');
  return plural(minutes, 'minute');
}

/** The paged pool and its share of memory: "paged pool 1.2 GB, 4% of RAM". */
export const poolText = (k: Pick<KernelMemory, 'pagedPoolMb' | 'percentOfRam'>) =>
  `paged pool ${gbText(k.pagedPoolMb)} GB, ${percentText(k.percentOfRam)}% of RAM`;

/** The row's line under its title for each state. */
export function kernelMemoryLine(k: KernelMemory): string {
  switch (k.state) {
    case 'ok': return capital(poolText(k));
    case 'warn':
      return `WARN: the kernel paged pool is ${gbText(k.pagedPoolMb)} GB (${percentText(k.percentOfRam)}% of RAM, warn at ${percentText(k.warnPercent)}%) ` +
        `after ${uptimeText(k.uptimeSeconds)} up; a reboot clears it.`;
    case 'hold':
      return `The kernel paged pool is ${gbText(k.pagedPoolMb)} GB (${percentText(k.percentOfRam)}% of RAM, hold at ${percentText(k.holdPercent)}%) ` +
        `after ${uptimeText(k.uptimeSeconds)} up, so new runs are held; a reboot clears it.`;
    default: return 'Not applicable on this system.';
  }
}
const capital = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

/** The thresholds as typed: why the core would refuse them (its rules), or null when it takes them. */
export function kernelPoolProblem(warnText: string, holdText: string): string | null {
  const parse = (t: string) => (t.trim() === '' ? NaN : Number(t));
  const warn = parse(warnText);
  const hold = parse(holdText);
  const range = `a whole number from ${KernelPoolMinPercent} to ${KernelPoolMaxPercent}`;
  const bad = (n: number) => !Number.isInteger(n) || n < KernelPoolMinPercent || n > KernelPoolMaxPercent;
  if (bad(warn)) return `Kernel memory warning: ${range} (% of RAM).`;
  if (bad(hold)) return `Kernel memory hold: ${range} (% of RAM).`;
  if (warn >= hold) return 'Kernel memory warning must be lower than the hold.';
  return null;
}
