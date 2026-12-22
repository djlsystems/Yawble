// What the person chose for each Connection and integration of a team file: used by the import's "Connect this team" step
// and by the "Ready on this computer" box. The file's text is never trusted: it is only compared and shown as plain text.
import { computed, ref, watch, type ComputedRef } from 'vue';
import type { ImportLink, LinkCandidate, LinkChoice } from '../../shared/coreTypes';

/** The choice for one entry. targetId null: Later. */
export interface LinkPick { targetId: number | null; withRules: boolean }
/** An entry that will be linked, and to what. */
export interface ChosenLink { link: ImportLink; target: LinkCandidate; withRules: boolean }

const LATER: LinkPick = { targetId: null, withRules: false };
const TYPE_WORDS: Record<string, string> = {
  connection: 'Connection', cli: 'CLI', mcp: 'MCP server', api: 'API', website: 'Website', email: 'Mailbox',
};
/** "MCP server" for type mcp; a type a newer core sends is shown as it is. */
export const linkTypeWords = (type: string): string => (Object.hasOwn(TYPE_WORDS, type) ? TYPE_WORDS[type]! : type);

const CHOICE_STATES: readonly string[] = ['suggested', 'choose', 'checkByName'];
/** Whether the entry has something to choose. A state this window does not know has nothing. */
export const hasChoice = (link: ImportLink): boolean => CHOICE_STATES.includes(link.state) && link.candidates.length > 0;

/** What an entry starts on: the suggested one only in the state "suggested"; anything else starts on Later. */
export function defaultPick(link: ImportLink): LinkPick {
  const id = link.suggestedId;
  return link.state === 'suggested' && id !== null && link.candidates.some((c) => c.id === id) ? { targetId: id, withRules: false } : LATER;
}

/** "Billing EU (ann@example.com)": a candidate as the lists of what will be linked name it. */
export const candidateName = (c: LinkCandidate): string => (c.account ? `${c.name} (${c.account})` : c.name);

/** The words after "Import" (and the other buttons that start it): " and link 3", or '' with nothing to link. */
export const linkSuffix = (count: number): string => (count > 0 ? ` and link ${count}` : '');

const entrySeen = (l: ImportLink) => JSON.stringify([l.type, l.name, l.service, l.account, l.connection, l.rules]);
const candidateSeen = (c: LinkCandidate) => JSON.stringify([c.name, c.service, c.account]);

/**
 * The choices for the entries `links` gives now. A choice stays while the core answers again for the same entry and the
 * same candidate. An entry that is another one now (same key, other text) starts afresh; a chosen candidate that is gone,
 * or is another service or account now, leaves the entry on Later: it never moves to something the person did not choose.
 * links null: no answer to go by (a read that failed); the choices wait for the next one.
 */
export function useLinkChoices(links: () => readonly ImportLink[] | null) {
  const made = ref(new Map<string, LinkPick & { entry: string; candidate: string | null }>());

  watch(links, (now) => {
    if (!now) return;
    const byKey = new Map(now.map((l) => [l.key, l]));
    for (const [key, was] of made.value) {
      const link = byKey.get(key);
      if (!link || entrySeen(link) !== was.entry) { made.value.delete(key); continue; }
      if (was.targetId === null) continue;
      const target = link.candidates.find((c) => c.id === was.targetId);
      if (!hasChoice(link) || !target || candidateSeen(target) !== was.candidate) made.value.set(key, { ...LATER, entry: was.entry, candidate: null });
    }
  }, { flush: 'sync' });

  function pickOf(link: ImportLink): LinkPick {
    if (!hasChoice(link)) return LATER;
    const was = made.value.get(link.key);
    return was ? { targetId: was.targetId, withRules: was.withRules } : defaultPick(link);
  }
  function setPick(link: ImportLink, pick: LinkPick) {
    const target = link.candidates.find((c) => c.id === pick.targetId);
    made.value.set(link.key, {
      targetId: target?.id ?? null, withRules: !!target && link.rules.length > 0 && pick.withRules,
      entry: entrySeen(link), candidate: target ? candidateSeen(target) : null,
    });
  }
  function chosenOf(link: ImportLink): ChosenLink | null {
    const pick = pickOf(link);
    const target = link.candidates.find((c) => c.id === pick.targetId);
    return target ? { link, target, withRules: pick.withRules } : null;
  }
  const chosen: ComputedRef<ChosenLink[]> = computed(() => (links() ?? []).map(chosenOf).filter((c) => c !== null));
  return { pickOf, setPick, chosenOf, chosen, clear: () => made.value.clear() };
}

/** The choices as teams.importStart takes them. */
export const toChoices = (chosen: readonly ChosenLink[]): LinkChoice[] =>
  chosen.map((c) => ({ key: c.link.key, targetId: c.target.id, withRules: c.withRules }));
