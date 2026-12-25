import type { MoveRemoveItem, MoveRemovePreview } from '../../shared/coreTypes';

/** The sentence the confirmation always ends with. */
export const REMOVE_SENTENCE = 'This removes these entries and their secrets; this team\'s scripts that use them will stop working.';
export const REMOVE_EXPIRED_SENTENCE = 'The 14 days in which the move\'s entries could be removed are over. Nothing was removed; any of them can still be removed by hand.';
export const REMOVE_NOTHING_SENTENCE = 'Nothing was left to remove.';
export const REMOVE_CHANGED_SENTENCE = 'What there is to remove changed while this was open. Nothing was removed. The list below is the new one; check it and choose again.';
export const DISMISS_ENDS_OFFER = 'Dismiss also ends the offer to remove what the move made.';

const KINDS: Record<string, string> = {
  email: 'Mailbox', api: 'API', website: 'Website', mcp: 'MCP server', cli: 'CLI', connection: 'Connection',
};
/** The plain word of an entry's kind; an unknown kind is shown as the core sent it. */
export const kindWord = (kind: string): string => KINDS[kind] ?? kind;

/** Why an entry is kept, in plain words. */
export function keepWords(why: string): string {
  switch (why) {
    case 'changed': return 'changed since the move';
    case 'used': return 'used by or turned on for other teams';
    case 'gone': return 'already gone';
    default: return why;
  }
}

/** Two entries can have one name with another kind: a row is keyed on both. */
export const rowKey = (x: { kind: string; name: string }): string => `${x.kind}\u0000${x.name}`;

/** The lists can be absent from an older core; a preview without a list of items has nothing. */
export function normalizePreview(p: unknown): MoveRemovePreview {
  const o = (p ?? {}) as Partial<MoveRemovePreview>;
  const items: MoveRemoveItem[] = Array.isArray(o.items) ? o.items.filter((i) => i && typeof i.name === 'string' && typeof i.kind === 'string') : [];
  return { until: typeof o.until === 'string' && o.until ? o.until : undefined, items };
}

const list = (a: string[] | undefined): string[] => (Array.isArray(a) ? a : []);

/** Two previews are the same when they say the same about the same entries; the order of the entries does not matter. */
export function previewKey(p: MoveRemovePreview): string {
  const items = [...p.items].map((i) => [i.kind, i.name, !!i.holdsSecret, list(i.scripts), list(i.watches), list(i.programs), i.keep ?? ''] as const)
    .sort((a, b) => (a[0] + a[1] < b[0] + b[1] ? -1 : a[0] + a[1] > b[0] + b[1] ? 1 : 0));
  return JSON.stringify([p.until ?? '', items]);
}

/** The end of the 14 days as the person reads it; a value that is not a date is shown as it came. */
export function untilWords(until: string): string {
  const d = new Date(until);
  return Number.isNaN(d.getTime()) ? until : d.toLocaleString();
}
