// What the person chose for each Connection and integration of a team file: used by the import's "Connect this team" step
// and by the "Ready on this computer" box. The file's text is never trusted: it is only compared and shown as plain text.
import { computed, ref, watch, type ComputedRef } from 'vue';
import type { ImportLink, LinkCandidate } from '../../shared/coreTypes';
import type { ConfirmedLinkChoice } from './setupEntry';

/** The choice for one entry. targetId null: Later. */
export interface LinkPick { targetId: number | null; withRules: boolean }
/** An entry that will be linked, and to what. confirmedService: set up just now and not among the core's candidates. */
export interface ChosenLink { link: ImportLink; target: LinkCandidate; withRules: boolean; confirmedService?: string }
/** What the guided setup made for an entry: it stays a choice of that entry, whatever the core's candidates are. */
interface SetUp { target: LinkCandidate; confirmedService: string }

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

/** What makes an entry the same one: a choice made for it goes when this changes. */
export const entrySeen = (l: ImportLink) => JSON.stringify([l.type, l.name, l.service, l.account, l.connection, l.rules]);
const candidateSeen = (c: LinkCandidate) => JSON.stringify([c.name, c.service, c.account]);

/**
 * The choices for the entries `links` gives now. A choice stays while the core answers again for the same entry and the
 * same candidate. An entry that is another one now (same key, other text) starts afresh; a chosen candidate that is gone,
 * or is another service or account now, leaves the entry on Later: it never moves to something the person did not choose.
 * links null: no answer to go by (a read that failed); the choices wait for the next one.
 */
export function useLinkChoices(links: () => readonly ImportLink[] | null) {
  const made = ref(new Map<string, LinkPick & { entry: string; candidate: string | null; setUp?: SetUp }>());

  watch(links, (now) => {
    if (!now) return;
    const byKey = new Map(now.map((l) => [l.key, l]));
    for (const [key, was] of made.value) {
      const link = byKey.get(key);
      if (!link || entrySeen(link) !== was.entry) { made.value.delete(key); continue; }
      // what was set up here need not be a candidate; with nothing left to link, it is forgotten
      if (was.setUp && (link.state === 'ready' || link.state === 'viaIntegration')) { made.value.delete(key); continue; }
      if (was.targetId === null || was.targetId === was.setUp?.target.id) continue;
      const target = link.candidates.find((c) => c.id === was.targetId);
      if (!hasChoice(link) || !target || candidateSeen(target) !== was.candidate) made.value.set(key, { ...LATER, entry: was.entry, candidate: null, setUp: was.setUp });
    }
  }, { flush: 'sync' });

  /** What was set up for the entry, while the core's candidates do not list it. */
  function extraOf(link: ImportLink): SetUp | null {
    const own = made.value.get(link.key)?.setUp;
    return own && !link.candidates.some((c) => c.id === own.target.id) ? own : null;
  }
  /** The entry as its row shows it: with what was set up for it among the choices. */
  function viewOf(link: ImportLink): ImportLink {
    const own = extraOf(link);
    return own ? { ...link, state: hasChoice(link) ? link.state : 'choose', candidates: [...link.candidates, own.target] } : link;
  }
  function pickOf(link: ImportLink): LinkPick {
    if (!hasChoice(viewOf(link))) return LATER;
    const was = made.value.get(link.key);
    return was ? { targetId: was.targetId, withRules: was.withRules } : defaultPick(link);
  }
  function setPick(link: ImportLink, pick: LinkPick) {
    const target = viewOf(link).candidates.find((c) => c.id === pick.targetId);
    // the rules never go to something that is not a candidate: they were written for the file's service
    const rules = !!target && link.rules.length > 0 && link.candidates.some((c) => c.id === target.id);
    made.value.set(link.key, {
      targetId: target?.id ?? null, withRules: rules && pick.withRules,
      entry: entrySeen(link), candidate: target ? candidateSeen(target) : null, setUp: made.value.get(link.key)?.setUp,
    });
  }
  /** The guided setup made `target` for the entry: it is the choice now. */
  function setUp(link: ImportLink, target: LinkCandidate, confirmedService: string) {
    made.value.set(link.key, { targetId: target.id, withRules: false, entry: entrySeen(link), candidate: candidateSeen(target), setUp: { target, confirmedService } });
  }
  function chosenOf(link: ImportLink): ChosenLink | null {
    const pick = pickOf(link);
    const target = viewOf(link).candidates.find((c) => c.id === pick.targetId);
    if (!target) return null;
    const own = extraOf(link);
    return { link, target, withRules: pick.withRules, ...(own?.target.id === target.id ? { confirmedService: own.confirmedService } : {}) };
  }
  const chosen: ComputedRef<ChosenLink[]> = computed(() => (links() ?? []).map(chosenOf).filter((c) => c !== null));
  return { pickOf, setPick, setUp, viewOf, chosenOf, chosen, clear: () => made.value.clear() };
}

/** The choices as teams.importStart takes them. */
export const toChoices = (chosen: readonly ChosenLink[]): ConfirmedLinkChoice[] =>
  chosen.map((c) => ({ key: c.link.key, targetId: c.target.id, withRules: c.withRules, ...(c.confirmedService !== undefined ? { confirmedService: c.confirmedService } : {}) }));
