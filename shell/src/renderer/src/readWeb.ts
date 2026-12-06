import type { ReadWebGroup, ReadWebState } from '../../shared/coreTypes';

/**
 * Team settings > Network > Read the web: the words the switch, its confirmation and its lists show, and the Monitor's
 * one activity line per run and host. Pure: the component (TeamReadWeb.vue) and the Monitor's model use them.
 */

/** A byte count in words: 512 B, 1.5 KB, 20 MB. */
export function bytesText(n: number): string {
  if (!Number.isFinite(n) || n < 1024) return `${Math.max(0, Math.round(Number.isFinite(n) ? n : 0))} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v >= 10 || Number.isInteger(v) ? Math.round(v) : v.toFixed(1)} ${units[i]}`;
}

/** Exactly what turning Read the web on allows, one line each, with the core's caps. */
export function readWebAllows(limits: ReadWebState['limits']): string[] {
  return [
    `Agents on this team can read public https sites that are not on their allowlist: ${limits.methods.join(' and ')} requests only. Each request is logged with its address, status and size.`,
    'Any other method (POST, PUT, DELETE...), a request with a body or a method-override header is still refused and asks you, as a network request does.',
    'Private, loopback and link-local addresses (your network, this computer, cloud metadata) are always refused, whatever a name resolves to.',
    `Caps: an address of at most ${limits.maxUrlBytes} bytes, ${bytesText(limits.maxResponseBytes)} per response, ${bytesText(limits.maxRunBytes)} per run. The gateway follows no redirect itself (the agent's next request is checked again), and a site whose certificate this computer does not trust is refused.`,
    "Only this team's runs trust the app's Read the web certificate: curl, git, Node.js and Python (OpenSSL), through the certificate files and variables the app gives each run. Programs that use only the system's certificate store (.NET and PowerShell on Windows, .NET on macOS) are not given it and cannot read these sites.",
  ];
}

/** The warning's first words: why a team that holds something needs an explicit confirmation. */
export const READ_WEB_DATA_WARNING = 'A GET can carry data out in its address (its path and query). Any public site could receive whatever an agent puts there. This team\'s runs hold:';

/** The box the person ticks before Read the web is turned on for a team that holds something. */
export const READ_WEB_CONFIRM_LABEL = "I understand a GET can carry this team's data out in its address";

/** What the team's runs hold that a GET could carry out, one line each; none: empty (no warning, no confirmation). */
export function readWebRiskLines(risks: ReadWebState['risks']): string[] {
  const lines: string[] = [];
  if (risks.repository) lines.push('a repository of yours (its code and history)');
  if (risks.variables.length) lines.push(`${risks.variables.length === 1 ? 'a variable' : `${risks.variables.length} variables`} (Environment): ${risks.variables.join(', ')}`);
  if (risks.connections.length) lines.push(`${risks.connections.length === 1 ? 'a Connection' : `${risks.connections.length} Connections`} reaching its work: ${risks.connections.join(', ')}`);
  return lines;
}

/** Whether turning it on needs the explicit confirmation: the core's own word, or any line above. */
export const readWebNeedsConfirm = (risks: ReadWebState['risks']): boolean => risks.any || readWebRiskLines(risks).length > 0;

/** The Monitor's line for one run's reads of one host: "example.com: 12 reads, 1.5 MB" (and how many were refused). */
export function readWebGroupText(g: Pick<ReadWebGroup, 'host' | 'requests' | 'refused' | 'bytes'>): string {
  const parts = [`${g.requests} read${g.requests === 1 ? '' : 's'}`, bytesText(g.bytes)];
  if (g.refused > 0) parts.push(`${g.refused} refused`);
  return `${g.host}: ${parts.join(', ')}`;
}

/** A monitor.readWeb group as the core sent it, or null for anything else (an older core, a damaged row). */
export function readReadWebGroup(raw: unknown): ReadWebGroup | null {
  if (!raw || typeof raw !== 'object') return null;
  const r = raw as Record<string, unknown>;
  const str = (k: string) => (typeof r[k] === 'string' && (r[k] as string).length > 0 ? (r[k] as string) : null);
  const num = (k: string) => (typeof r[k] === 'number' && Number.isFinite(r[k]) && (r[k] as number) >= 0 ? (r[k] as number) : null);
  const key = str('key'), team = str('team'), member = str('member'), host = str('host'), firstAt = str('firstAt'), lastAt = str('lastAt');
  const run = num('run'), requests = num('requests'), refused = num('refused'), bytes = num('bytes');
  if (key === null || team === null || member === null || host === null || firstAt === null || lastAt === null
    || run === null || requests === null || refused === null || bytes === null) return null;
  return { key, run, team, member, host, requests, refused, bytes, firstAt, lastAt };
}
