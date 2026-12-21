// The words of a member's clean-up on Team settings > Data: what it is removing, and the short result it leaves on its row.
import type { DataCleanupAnswer, DataCleanupRunning } from '../../shared/coreTypes';
import { estimateText } from './exportTeams';

export interface CleanupSkipped { path: string; reason: string }
/** What a finished clean-up shows on its row. refused: the core's own words, with nothing skipped. all: the whole list is open. */
export interface CleanupResult { text: string; refused: boolean; skipped: CleanupSkipped[]; all: boolean }
/** A clean-up that runs. The removed numbers are absent until the core gives them. path: the one home entry this tab is deleting. */
export type CleanupOp = Pick<DataCleanupRunning, 'kinds' | 'startedAt'> & Partial<Pick<DataCleanupRunning, 'removedEntries' | 'removedBytes'>> & { path?: string };

/** How many left-behind paths show before "Show all". */
export const EXAMPLES = 5;

export const countText = (n: number): string => n.toLocaleString('en-US');
const entries = (n: number) => `${countText(n)} ${n === 1 ? 'entry' : 'entries'}`;
export const sizeWords = (bytes: number) => estimateText(bytes).replace(/^about /, '') || '0 bytes';

/** "Removing temp…", "Removing folder…", "Removing a large home entry…". */
export const removingText = (op: CleanupOp): string => `Removing ${op.kinds.map((k) => (k === 'homeEntry' ? 'a large home entry' : k)).join(', ')}…`;

/** "3.2 GB removed (4,409 entries)"; empty until something was removed. */
export function removedSoFar(op: CleanupOp): string {
  const n = op.removedEntries ?? 0;
  const bytes = op.removedBytes ?? 0;
  return n > 0 || bytes > 0 ? `${sizeWords(bytes)} removed (${entries(n)})` : '';
}

/** One reason with its count: "2,700 locked or in use", "11 links", "40 after <member> started running". */
function reasonText(reason: string, n: number): string {
  if (/^a link\b/i.test(reason)) return `${countText(n)} ${n === 1 ? 'link' : 'links'}`;
  if (/ started running$/.test(reason)) return `${countText(n)} after ${reason}`;
  return `${countText(n)} ${reason}`;
}

/** The reasons grouped and counted, the largest group first. */
export function reasonsText(skipped: readonly CleanupSkipped[]): string {
  const counts = new Map<string, number>();
  for (const s of skipped) counts.set(s.reason, (counts.get(s.reason) ?? 0) + 1);
  return [...counts].sort((a, b) => b[1] - a[1]).map(([reason, n]) => reasonText(reason, n)).join(', ');
}

/** "Removed 5.2 GB (4,409 entries); 2,711 left: 2,700 locked or in use, 11 links". */
export function cleanupResult(r: DataCleanupAnswer): CleanupResult {
  const skipped = Array.isArray(r.skipped) ? r.skipped : [];
  const removed = r.removedEntries > 0 || r.removedBytes > 0;
  const head = removed ? `Removed ${sizeWords(r.removedBytes)} (${entries(r.removedEntries)})` : skipped.length ? 'Nothing was removed' : 'There was nothing to remove';
  const left = skipped.length ? `; ${countText(skipped.length)} left: ${reasonsText(skipped)}` : '';
  return { text: head + left, refused: false, skipped, all: false };
}

export const refusedResult = (text: string): CleanupResult => ({ text, refused: true, skipped: [], all: false });
