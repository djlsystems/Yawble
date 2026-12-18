// Texts of the background team exports and imports (teams.backgroundOps) for the title bar's indicator.
import type { BackgroundOp } from '../../shared/methods';

/** A size as the person reads it: 512 B, 3.4 KB, 1.2 MB, 2.5 GB. */
export function bytesText(n: number): string {
  if (n < 1024) return `${n} B`;
  const units = ['KB', 'MB', 'GB', 'TB'];
  let v = n / 1024;
  let i = 0;
  while (v >= 1024 && i < units.length - 1) { v /= 1024; i++; }
  return `${v.toFixed(1).replace(/\.0$/, '')} ${units[i]}`;
}

/** "45s", "3m 05s", "1h 02m". */
export function elapsedText(startedAt: string, endedAt: string | null, now: number): string {
  const from = Date.parse(startedAt);
  if (Number.isNaN(from)) return '';
  const to = endedAt ? Date.parse(endedAt) : now;
  const s = Math.max(0, Math.floor(((Number.isNaN(to) ? now : to) - from) / 1000));
  if (s < 60) return `${s}s`;
  const pad = (x: number) => String(x).padStart(2, '0');
  if (s < 3600) return `${Math.floor(s / 60)}m ${pad(s % 60)}s`;
  return `${Math.floor(s / 3600)}h ${pad(Math.floor((s % 3600) / 60))}m`;
}

/** What the op is doing now. */
export function stepText(op: BackgroundOp): string {
  const d = op.stepDetail;
  switch (op.step) {
    case 'pausing': return d ? `Pausing the team: ${d}` : 'Pausing the team';
    case 'database': return 'Database';
    case 'documents': return 'Documents';
    case 'homes': return 'Member homes';
    case 'transcripts': return 'Transcripts';
    case 'repository': return d ? `Repository ${d} bundle` : 'Repository bundle';
    case 'zipping': return 'Zipping';
    case 'reading': return 'Reading the file';
    case 'checking': return 'Checking';
    default: return op.step === 'done' ? 'Done' : '';
  }
}

/** "1.2 MB written", with the percent when one is known ("about 40%" while the total is an estimate). */
export function progressText(op: BackgroundOp): string {
  const parts = [`${bytesText(op.bytesWritten)} written`];
  if (op.percent !== null && op.percent !== undefined) parts.push(`${op.totalIsEstimate ? 'about ' : ''}${Math.round(op.percent)}%`);
  return parts.join(', ');
}

export const isRunning = (op: BackgroundOp) => op.state === 'running' || op.state === 'cancelling';

/** The line a finished op shows. */
export function endText(op: BackgroundOp): string {
  const what = op.op === 'export' ? 'Export' : 'Import';
  if (op.state === 'done') {
    return op.op === 'export'
      ? `Exported to ${op.path}${op.sizeBytes !== null && op.sizeBytes !== undefined ? ` (${bytesText(op.sizeBytes)})` : ''}. The team stays paused.`
      : `Imported ${op.teamName}.`;
  }
  if (op.state === 'failed') return op.error || `${what} failed.`;
  if (op.state === 'cancelled') return `${what} cancelled.${op.teamPaused ? ' The team stays paused.' : ''}`;
  return '';
}
