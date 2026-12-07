import type { MemoryWait, WorkerWaitState } from '../../shared/coreTypes';
import { displayName } from './faces/faces';
export { cardState } from './faces/faces';

// What a member's not-started work waits for, in the same words on every screen (the Deliverables page's Who column
// and status tip, the member pane, the team tiles). Only "queued" is a wait for a run slot (or, when the core says so,
// for memory); the rest never were.

export const WorkerWaitStates: readonly WorkerWaitState[] = ['queued', 'waits-for-run', 'held', 'pending'];
export const isWaitState = (s: unknown): s is WorkerWaitState => WorkerWaitStates.includes(s as WorkerWaitState);

/** MB as GB with one decimal: 6553 -> "6.4". */
const gb = (mb: number) => (mb / 1024).toFixed(1);

/** A memory wait the core sent, or null when it sent none (or an older core, or not two numbers): then a run slot is waited for. */
export function memoryWaitOf(w: MemoryWait | null | undefined): MemoryWait | null {
  if (!w || typeof w !== 'object') return null;
  const { inUseMb, budgetMb } = w;
  return Number.isFinite(inUseMb) && Number.isFinite(budgetMb) ? { inUseMb, budgetMb } : null;
}

/** "waiting for memory (6.4 GB of 9.6 GB in use)": the core's words for a queued run held by Memory for agent runs. */
export function memoryWaitText(w: MemoryWait): string {
  return `waiting for memory (${gb(w.inUseMb)} GB of ${gb(w.budgetMb)} GB in use)`;
}

/** What a queued run waits for: "waiting for memory (…)" when the core says memory, else `slotText`. */
export function queuedWaitText(memoryWait: MemoryWait | null | undefined, slotText = 'waiting for a run slot'): string {
  const w = memoryWaitOf(memoryWait);
  return w ? memoryWaitText(w) : slotText;
}

/** The same with a capital first letter, for a line that starts with it. */
export const capitalized = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

/**
 * "queued for a run slot" (or "waiting for memory (X GB of Y GB in use)"), "waits for Developer Ada's run to end",
 * "waits: team paused", "has work waiting". A waits-for-run without a sender says "another member's"; a state this build
 * does not know reads as pending.
 */
export function waitSays(state: string, waitsFor?: string | null, memoryWait?: MemoryWait | null): string {
  switch (state) {
    case 'queued': return queuedWaitText(memoryWait, 'queued for a run slot');
    case 'waits-for-run': return `waits for ${waitsFor?.trim() ? `${displayName(waitsFor.trim())}'s` : "another member's"} run to end`;
    case 'held': return 'waits: team paused';
    default: return 'has work waiting';
  }
}

/** A deliverable worker's words: running, the heavy-work lease, or what its delivery waits for. */
export function workerSays(m: { state: string; waitsFor?: string | null; memoryWait?: MemoryWait | null }): string {
  if (m.state === 'running') return 'running';
  if (m.state === 'lease') return 'waiting for the heavy-work lease';
  return waitSays(m.state, m.waitsFor, m.memoryWait);
}
