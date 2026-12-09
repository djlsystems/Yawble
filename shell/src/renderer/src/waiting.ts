import type { KernelMemoryHold, MemoryWait, WorkerWaitState } from '../../shared/coreTypes';
import { displayName } from './faces/faces';
import { gbText } from './runMemory';
export { cardState } from './faces/faces';

// What a member's not-started work waits for, in the same words on every screen (the Deliverables page's Who column
// and status tip, the member pane, the team tiles). Only "queued" is a wait for a run slot (or, when the core says so,
// for memory); the rest never were.

export const WorkerWaitStates: readonly WorkerWaitState[] = ['queued', 'waits-for-run', 'held', 'pending'];
export const isWaitState = (s: unknown): s is WorkerWaitState => WorkerWaitStates.includes(s as WorkerWaitState);

/** A memory wait the core sent, or null when it sent none (or an older core, or not two numbers): then a run slot is waited for. */
export function memoryWaitOf(w: MemoryWait | null | undefined): MemoryWait | null {
  if (!w || typeof w !== 'object') return null;
  const { inUseMb, budgetMb } = w;
  return Number.isFinite(inUseMb) && Number.isFinite(budgetMb) ? { inUseMb, budgetMb } : null;
}

/** "waiting for memory (6.3 GB of 9.5 GB in use)": the core's words for a queued run held by Memory for agent runs, GB rounded down like the Settings row. */
export function memoryWaitText(w: MemoryWait): string {
  return `waiting for memory (${gbText(w.inUseMb)} GB of ${gbText(w.budgetMb)} GB in use)`;
}

/** A kernel memory hold the core sent, or null when it sent none (or an older core, or not three numbers). */
export function kernelHoldOf(h: KernelMemoryHold | null | undefined): KernelMemoryHold | null {
  if (!h || typeof h !== 'object') return null;
  const { pagedPoolMb, percentOfRam, holdPercent } = h;
  return [pagedPoolMb, percentOfRam, holdPercent].every(Number.isFinite) ? { pagedPoolMb, percentOfRam, holdPercent } : null;
}

/** A percentage of this computer's memory as shown: a whole number. */
export const percentText = (p: number) => String(Math.round(p));

/** "held: the kernel paged pool is 6.2 GB (41% of RAM, hold at 40%); a reboot clears it, or Run anyway in Needs You". */
export function kernelHoldText(h: KernelMemoryHold): string {
  return `held: the kernel paged pool is ${gbText(h.pagedPoolMb)} GB (${percentText(h.percentOfRam)}% of RAM, hold at ${percentText(h.holdPercent)}%); ` +
    'a reboot clears it, or Run anyway in Needs You';
}

/** What holds a queued run, in words: the kernel memory hold first (no memory frees it), then memory; null for a run slot. */
export function holdText(w: { memoryWait?: MemoryWait | null; kernelMemoryHold?: KernelMemoryHold | null }): string | null {
  const k = kernelHoldOf(w.kernelMemoryHold);
  if (k) return kernelHoldText(k);
  const m = memoryWaitOf(w.memoryWait);
  return m ? memoryWaitText(m) : null;
}

/** What a queued run waits for: the kernel hold or "waiting for memory (…)" when the core says so, else `slotText`. */
export function queuedWaitText(memoryWait: MemoryWait | null | undefined, slotText = 'waiting for a run slot', kernelMemoryHold?: KernelMemoryHold | null): string {
  return holdText({ memoryWait, kernelMemoryHold }) ?? slotText;
}

/** The same with a capital first letter, for a line that starts with it. */
export const capitalized = (s: string) => s.charAt(0).toUpperCase() + s.slice(1);

/**
 * "queued for a run slot" (or "waiting for memory (X GB of Y GB in use)"), "waits for Developer Ada's run to end",
 * "waits: team paused", "has work waiting". A waits-for-run without a sender says "another member's"; a state this build
 * does not know reads as pending.
 */
export function waitSays(state: string, waitsFor?: string | null, memoryWait?: MemoryWait | null, kernelMemoryHold?: KernelMemoryHold | null): string {
  switch (state) {
    case 'queued': return queuedWaitText(memoryWait, 'queued for a run slot', kernelMemoryHold);
    case 'waits-for-run': return `waits for ${waitsFor?.trim() ? `${displayName(waitsFor.trim())}'s` : "another member's"} run to end`;
    case 'held': return 'waits: team paused';
    default: return 'has work waiting';
  }
}

/** A deliverable worker's words: running, the heavy-work lease, or what its delivery waits for. */
export function workerSays(m: { state: string; waitsFor?: string | null; memoryWait?: MemoryWait | null; kernelMemoryHold?: KernelMemoryHold | null }): string {
  if (m.state === 'running') return 'running';
  if (m.state === 'lease') return 'waiting for the heavy-work lease';
  return waitSays(m.state, m.waitsFor, m.memoryWait, m.kernelMemoryHold);
}
