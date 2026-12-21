import type { DataDiagnosticsAnswer, TeamUid } from '../../shared/coreTypes';

// Export several teams: one .yawble-team file per team in one folder, one team at a time (each is paused only when its
// turn comes). A failure is listed and the rest carry on; Cancel stops after the current team.

// pausing: the team is being paused and drained; exporting: its file is written; done: written, and the team stays paused.
export type ExportState = 'waiting' | 'pausing' | 'exporting' | 'done' | 'failed' | 'skipped';
export interface ExportRow { id: TeamUid; name: string; state: ExportState; path?: string; error?: string; percent?: number }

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

/** "about 3.2 GB" (MB under 1 GB, KB under 1 MB); empty when the size is unknown. */
export function estimateText(bytes: number | undefined | null): string {
  if (typeof bytes !== 'number' || !isFinite(bytes) || bytes < 0) return '';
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
  return `Database ${rows.toLocaleString('en-US')} ${rows === 1 ? 'row' : 'rows'}, ${size(dbBytes)} · files ${size(fileBytes)}`;
}

/** One line for a left-out rule: "Tool caches left out: 12,345 files, 3.2 GB." */
export function leftOutLine(l: { rule: string; count: number; bytes: number }): string {
  const size = estimateText(l.bytes).replace(/^about /, '');
  const name = l.rule ? l.rule.charAt(0).toUpperCase() + l.rule.slice(1) : 'Files';
  return `${name} left out: ${l.count.toLocaleString('en-US')} ${l.count === 1 ? 'file' : 'files'}${size ? `, ${size}` : ''}.`;
}
