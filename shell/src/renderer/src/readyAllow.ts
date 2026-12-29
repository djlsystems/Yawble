import { ref } from 'vue';
import type { ReadyItem, TeamUid } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

// Allow in the Ready box: an MCP server, a CLI or a program that is off for this team. What the person allows is what stands on
// screen: just before the call the checklist is read again, and when the item is gone or its command, arguments or address is no
// longer the one shown, nothing is allowed and the new one is shown with a sentence.

/** One change at a time over the whole box: every Allow button is off while one runs. */
export const readyBusy = ref(false);

/** The words that make an item what it is for an Allow: its kind and row, and the command or address it would start. */
export function allowTarget(it: ReadyItem): string {
  return JSON.stringify([it.what, it.sort ?? null, it.id ?? null, it.name, it.transport ?? null, it.command ?? null, it.args ?? null, it.url ?? null, it.path ?? null, it.program ?? null, it.workdir ?? null]);
}

/** The line a person reads for what would start: the whole command line, or the address. */
export function allowLine(it: ReadyItem): string {
  if (it.what === 'program') return it.command ?? '';
  if (it.sort === 'mcp') return it.transport === 'http' ? (it.url ?? '') : (it.commandLine ?? [it.command, ...(it.args ?? [])].filter(Boolean).join(' '));
  return it.command ?? '';
}

/** What an item now reads in the sentence after a change: the line, and the folder or the place found, which an Allow also depends on. */
export function allowNow(it: ReadyItem): string {
  const parts = [allowLine(it)];
  if (it.what === 'program' && it.workdir) parts.push(`in the folder ${it.workdir}`);
  if (it.what !== 'program' && it.sort === 'cli' && it.path) parts.push(`found at ${it.path}`);
  return parts.filter(Boolean).join(', ');
}

/** `unchecked`: the item is still on the list, but this computer could not check it on that read (it has its row's id, and no `what`). */
export type ReadAgain = { same: true } | { same: false; gone: boolean; unchecked?: boolean; now: ReadyItem | null };

/** Reads the checklist again and compares the item with what is on screen. */
export async function readAgain(api: YawbleApi, teamId: TeamUid, shown: ReadyItem): Promise<ReadAgain> {
  const r = await api.call('teams.readyChecklist', { teamId });
  const items: ReadyItem[] = Array.isArray(r?.items) ? r.items : [];
  const sameRow = (i: ReadyItem) => i.kind === shown.kind && (i.sort ?? null) === (shown.sort ?? null) && i.id === shown.id;
  const now = items.find((i) => sameRow(i) && i.what === shown.what) ?? null;
  if (!now) {
    // An item the core could not check on this read stays on the list, with its row's id and without what it is: not gone.
    const unchecked = items.find((i) => i.unchecked === true && i.what === undefined && sameRow(i));
    return unchecked ? { same: false, gone: false, unchecked: true, now: unchecked } : { same: false, gone: true, now: null };
  }
  return allowTarget(now) === allowTarget(shown) ? { same: true } : { same: false, gone: false, now };
}
