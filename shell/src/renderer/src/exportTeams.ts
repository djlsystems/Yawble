// Export several teams: one .yawble-team file per team in one folder, one team at a time (each is paused only when its
// turn comes). A failure is listed and the rest carry on; Cancel stops after the current team.

// pausing: the team is being paused and drained; exporting: its file is written; done: written, and the team stays paused.
export type ExportState = 'waiting' | 'pausing' | 'exporting' | 'done' | 'failed' | 'skipped';
export interface ExportRow { id: number; name: string; state: ExportState; path?: string; error?: string; percent?: number }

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
