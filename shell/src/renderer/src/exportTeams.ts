import type { DataDiagnosticsAnswer, TeamUid } from '../../shared/coreTypes';
import type { BackgroundOp } from '../../shared/methods';

// Export several teams: one .yawble-team file per team in one folder, one team at a time (each is paused only when its
// turn comes). A failure is listed and the rest carry on; Cancel stops after the current team.

// pausing: the team is being paused and drained; exporting: its file is written; done: written, and the team stays paused.
export type ExportState = 'waiting' | 'pausing' | 'exporting' | 'done' | 'failed' | 'skipped';
/** opId: the background export the core started; op: that export as last seen in the core's list; gone: it left the list and its end was not seen. */
export interface ExportRow { id: TeamUid; name: string; state: ExportState; path?: string; error?: string; percent?: number; opId?: string; op?: BackgroundOp; gone?: boolean }

/** How the started exports stand: "1 running, 1 exported, 1 could not start"; "started" for one the core's list has not shown. */
export function startedSummary(rows: readonly ExportRow[]): string {
  const count = (f: (r: ExportRow) => boolean) => rows.filter(f).length;
  const ended = (state: BackgroundOp['state']) => count((r) => r.op?.state === state);
  const parts: [number, string][] = [
    [count((r) => r.state === 'waiting'), 'waiting'],
    [count((r) => r.state === 'done' && !r.op && !r.gone), 'started'],
    [ended('running') + ended('cancelling'), 'running'],
    [ended('done'), 'exported'],
    [ended('failed'), 'failed'],
    [ended('cancelled'), 'cancelled'],
    [count((r) => !!r.gone), 'no longer listed'],
    [count((r) => r.state === 'failed'), 'could not start'],
  ];
  return parts.filter(([n]) => n > 0).map(([n, word]) => `${n} ${word}`).join(', ');
}

/** A file name part that is safe on every operating system: no path separators or reserved characters. */
export function safePart(name: string): string {
  const s = [...name].map((c) => (c.charCodeAt(0) < 32 || '\\/:*?"<>|'.includes(c) ? '-' : c)).join('').replace(/\s+/g, ' ').trim().replace(/[. ]+$/, '');
  return s || 'team';
}

/** The file for a team in a folder: "<name>-<date>.yawble-team", a number added when two teams would share one. */
export function exportFilePath(folder: string, name: string, day: string, taken: Set<string>): string {
  const sep = folder.includes('\\') && !folder.includes('/') ? '\\' : '/';
  const dir = folder.replace(/[\\/]+$/, '');
  const base = `${safePart(name)}-${day}`;
  let file = `${base}.yawble-team`;
  for (let n = 2; taken.has(file.toLowerCase()); n++) file = `${base} (${n}).yawble-team`;
  taken.add(file.toLowerCase());
  return `${dir}${sep}${file}`;
}

/** "2 of 5 done", then "4 exported, 1 failed" once it ends. */
export function exportSummary(rows: readonly ExportRow[], finished: boolean): string {
  const done = rows.filter((r) => r.state === 'done').length;
  const failed = rows.filter((r) => r.state === 'failed').length;
  if (!finished) return `${done + failed} of ${rows.length} done`;
  const parts = [`${done} exported`];
  if (failed) parts.push(`${failed} failed`);
  const left = rows.filter((r) => r.state === 'skipped').length;
  if (left) parts.push(`${left} not started`);
  return parts.join(', ');
}

/** "about 3.2 GB" (MB under 1 GB, KB under 1 MB, at least 1 KB when not empty); "0 bytes" for nothing; empty when the size is unknown. */
export function estimateText(bytes: number | undefined | null): string {
  if (typeof bytes !== 'number' || !isFinite(bytes) || bytes < 0) return '';
  if (bytes === 0) return '0 bytes';
  const gb = bytes / 1024 ** 3;
  if (gb >= 1) return `about ${gb.toFixed(1)} GB`;
  const mb = bytes / 1024 ** 2;
  if (mb >= 1) return `about ${Math.round(mb)} MB`;
  return `about ${Math.max(1, Math.round(bytes / 1024))} KB`;
}

/** One line of what a team holds: "Database 1,204 rows, 3 MB · files 2.1 GB" (from the diagnostics). */
export function diagnosticsLine(d: DataDiagnosticsAnswer): string {
  const rows = d.groups.reduce((n, g) => n + g.rows, 0);
  const dbBytes = d.groups.reduce((n, g) => n + g.bytes, 0);
  const fileBytes = d.files.reduce((n, f) => n + f.bytes, 0);
  const size = (b: number) => estimateText(b).replace(/^about /, '');
  // A no-break space before the "·", so a wrapped line never starts with it.
  return `Database ${rows.toLocaleString('en-US')} ${rows === 1 ? 'row' : 'rows'}, ${size(dbBytes)}\u00a0· files ${size(fileBytes)}`;
}

const items = (n: number) => `${n.toLocaleString('en-US')} backlog ${n === 1 ? 'item' : 'items'}`;
/** The backlog items that go with the team: "12 backlog items, 4 of them archived"; empty when the core does not say. */
export function backlogLine(d: DataDiagnosticsAnswer): string {
  const b = d.backlog;
  if (!b) return '';
  if (!b.items) return 'No backlog items';
  return b.archived ? `${items(b.items)}, ${b.archived === b.items ? 'all' : `${b.archived.toLocaleString('en-US')} of them`} archived` : items(b.items);
}
/** What stays behind, whichever team is exported: the live items meant for no team; empty when there are none. */
export function noTeamLine(n: number | undefined): string {
  if (!n) return '';
  return `${items(n)} ${n === 1 ? 'is' : 'are'} meant for no team, so no export takes ${n === 1 ? 'it' : 'them'} along. To include ${n === 1 ? 'it' : 'them'}, set "Meant for" on the Backlog page first.`;
}

/** One line for a left-out rule: "Tool caches left out: 12,345 files, 3.2 GB." */
export function leftOutLine(l: { rule: string; count: number; bytes: number }): string {
  const size = estimateText(l.bytes).replace(/^about /, '');
  const name = l.rule ? l.rule.charAt(0).toUpperCase() + l.rule.slice(1) : 'Files';
  return `${name} left out: ${l.count.toLocaleString('en-US')} ${l.count === 1 ? 'file' : 'files'}${size ? `, ${size}` : ''}.`;
}
/** The optional parts by their key, as the person reads them (the core's own labels win in the export dialog). */
export const PART_LABELS: Record<string, string> = {
  closedDeliverables: 'Closed deliverables', transcripts: 'Transcripts', scriptRuns: 'Script runs', hostRuns: 'Host test runs',
  logs: 'Logs', homeFiles: 'Large files in member homes',
};

/** The "last N days" box: empty is all (null); a whole number from 1 to 36500 is the limit; anything else is undefined (not valid). */
export function parseDays(text: string): number | null | undefined {
  const t = text.trim();
  if (!t) return null;
  if (!/^\d+$/.test(t)) return undefined;
  const n = Number(t);
  return n >= 1 && n <= 36500 ? n : undefined;
}

/** What a package carries, from the import preview: "Essentials, with transcripts (last 30 days) and 2 large home files"; a legacy package is "Everything". */
export function packageLine(profile: string | undefined, parts: { key: string; days: number | null; files: string[] }[] | undefined): string {
  if (!profile || profile === 'everything') return 'Everything';
  const name = profile.charAt(0).toUpperCase() + profile.slice(1);
  const list = (parts ?? []).map((p) => {
    if (p.key === 'homeFiles') return `${p.files.length} large home ${p.files.length === 1 ? 'file' : 'files'}`;
    const label = (PART_LABELS[p.key] ?? p.key).toLowerCase();
    return p.days ? `${label} (last ${p.days} ${p.days === 1 ? 'day' : 'days'})` : label;
  });
  return list.length ? `${name}, with ${list.length > 1 ? `${list.slice(0, -1).join(', ')} and ${list[list.length - 1]}` : list[0]}` : name;
}
