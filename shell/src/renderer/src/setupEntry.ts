// The guided setup ("Set up") of a Connection or integration that a team file uses and this computer does not have: the
// shapes it reads, which entries it can walk through and what a type's step tells the frame (SetupEntryDialog.vue).
// Everything here that came from the file is text, never trusted.
//
// HOW A TYPE'S STEP PLUGS IN
//  1. Add its kind to SetupStepKind and make setupStepOf answer it for the entries it handles. Until then those entries
//     have no "Set up" button.
//  2. Give serviceFields the values the person checks and may edit in step 2 (address, servers, program, arguments).
//     With none, the frame says that the file does not know the service.
//  3. Write the step component and add it to STEPS in SetupEntryDialog.vue. It is mounted only after the person has
//     confirmed the service, and unmounted when they change it. Its props are SetupStepProps, its events:
//       busy(boolean)      a call is running: the frame ignores Cancel, Escape, the X and the backdrop meanwhile;
//       made(SetupMade)    something was saved. The frame keeps it and hands it back, so a retry edits it;
//       done(SetupDone)    it is set up: the frame reads it (integrations.linkTarget) and links it;
//       close()            the person pressed the step's own Cancel.
//     The step draws the buttons of its own part; the frame draws them only before the confirmation and at the end.
import type { Connection, ImportLink, LinkCandidate, LinkTarget, LinkType } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

// ---- which entries the dialog can walk through

export type SetupStepKind = 'key';

export function setupStepOf(link: ImportLink): SetupStepKind | null {
  return link.type === 'connection' && link.setup?.connectionKind === 'secret' ? 'key' : null;
}

/** States with something the person could still set up: nothing here, or candidates they may not want. */
const OPEN_STATES: readonly string[] = ['missing', 'suggested', 'choose', 'checkByName'];
export const isOpen = (link: ImportLink): boolean => OPEN_STATES.includes(link.state);

/** Whether the row offers "Set up" (a read-only viewer is kept out by the row itself). */
export const canSetUp = (link: ImportLink): boolean => isOpen(link) && !link.setup?.blocked && setupStepOf(link) !== null;

const PART_WORDS: Record<string, string> = {
  address: 'the address', args: 'the arguments', label: 'a name or label', docsUrl: 'the documentation address', authName: 'the sign-in name',
  account: 'the account', note: 'the note',
};
/** The parts the file had that are not here, or not whole, in words: the entry's own and those of the Connection it uses. */
export function missingParts(link: ImportLink): string[] {
  const parts = [...(link.setup?.hidden ?? []), ...(link.setup?.uses?.hidden ?? [])];
  return [...new Set(parts.map((p) => (Object.hasOwn(PART_WORDS, p) ? PART_WORDS[p]! : p)))];
}

// ---- step 2: the service the person checks

export interface ServiceField { key: 'address' | 'imap' | 'smtp' | 'command' | 'args'; label: string; value: string }

/** What step 2 shows in full and lets the person edit. A key or token alone has no address of its own. */
export function serviceFields(link: ImportLink): ServiceField[] {
  const s = link.setup;
  if (!s) return [];
  const out: ServiceField[] = [];
  if (s.address) out.push({ key: 'address', label: 'Address', value: s.address });
  if (s.imap) out.push({ key: 'imap', label: 'IMAP server', value: s.imap });
  if (s.smtp) out.push({ key: 'smtp', label: 'SMTP server', value: s.smtp });
  return out;
}

/** The place for later "where to get the key" guides, drawn in step 1. There are none yet. */
export function keyGuide(_link: ImportLink): string | null {
  return null;
}

// ---- what a step gets and gives

/** Something the step saved that the frame keeps: a retry edits it instead of making a second one. */
export interface SetupMade { connection: Connection }
/** The thing on this computer the entry is now set up as. */
export interface SetupDone {
  type: LinkType; id: number; tested: 'works' | 'noTest' | 'unproven';
  /** The service as it is saved, by ServiceField key. The frame links nothing that differs from what the person confirmed. */
  saved?: Record<string, string>;
}

/**
 * Whether a saved value is the confirmed one: the core rewrites what it saves (a site gets its last slash and loses its
 * query, a server's name may differ in case), so addresses are compared by scheme, host, port and path.
 */
export function sameService(key: string, confirmed: string, saved: string): boolean {
  const plain = (v: string) => {
    const t = v.trim();
    if (key === 'address' || key === 'provider') {
      try { const u = new URL(t); return u.origin + u.pathname.replace(/\/+$/, ''); } catch { /* not a web address: as it is */ }
    }
    return key === 'command' || key === 'args' ? t : t.toLowerCase();
  };
  return plain(confirmed) === plain(saved);
}

/** The next entry "Set up" can walk through that has nothing here yet; `skip` says which are already dealt with. */
export const nextToSetUp = (links: readonly ImportLink[], current: string, skip: (link: ImportLink) => boolean): ImportLink | null =>
  links.find((l) => l.key !== current && l.state === 'missing' && canSetUp(l) && !skip(l)) ?? null;

export interface SetupStepProps {
  api: YawbleApi;
  link: ImportLink;
  /** The service as the person confirmed it, by ServiceField key. */
  service: Record<string, string>;
  made: SetupMade | null;
}

/** What was set up, as a row lists it among its choices. */
export const asCandidate = (t: LinkTarget): LinkCandidate => ({ ...t, match: 'same' });
