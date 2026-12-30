import { ref } from 'vue';
import type { ReadyItem } from '../../shared/coreTypes';

// The "Ready on this computer" box a person closed with its X: per team, which items it listed. It stays closed while it lists
// nothing else, and is back when something new needs doing. Kept by the window, on this computer only: closing fixes nothing.
const STORE = 'yawble.ready.closed';

function read(): Record<string, string[]> {
  try {
    const v = JSON.parse(localStorage.getItem(STORE) ?? '{}') as unknown;
    return v && typeof v === 'object' && !Array.isArray(v) ? v as Record<string, string[]> : {};
  } catch { return {}; }
}
const closed = ref(read());
function keep(next: Record<string, string[]>): void {
  closed.value = next;
  try { localStorage.setItem(STORE, JSON.stringify(next)); } catch { /* closed until the window reloads */ }
}

const keyOf = (it: ReadyItem): string => [it.kind, it.name, it.what ?? '', it.id ?? ''].join('|');

export function readyClosed(teamId: string | undefined, items: ReadyItem[]): boolean {
  const seen = teamId === undefined ? undefined : closed.value[teamId];
  return Array.isArray(seen) && items.every((it) => seen.includes(keyOf(it)));
}
export function closeReady(teamId: string, items: ReadyItem[]): void {
  keep({ ...closed.value, [teamId]: items.map(keyOf) });
}
export function reopenReady(teamId: string): void {
  const { [teamId]: _, ...rest } = closed.value;
  keep(rest);
}
