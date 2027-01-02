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
import type { Connection, ImportLink, LinkCandidate, LinkChoice, LinkField } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';

export type SetupConnectionKind = 'secret' | 'oauth' | 'website' | 'email';
/** The Connection an integration of the file uses, as the file describes it. Text from the file, never trusted. */
export interface LinkUses {
  name: string; connectionKind: SetupConnectionKind; account: string | null; fields: LinkField[]; note: string; hidden: string[];
  imap: string | null; smtp: string | null;
}
/** What the guided setup fills its forms from. Text from the file, never trusted. */
export interface LinkSetup {
  connectionKind: SetupConnectionKind | null;   // type connection only
  address: string | null; command: string | null; args: string[]; imap: string | null; smtp: string | null; provider: string | null;
  docsUrl: string | null; authType: string | null; authName: string | null;
  uses: LinkUses | null;
  /** Why nothing may be filled in (hidden characters in the name, address, command, arguments...), else null. */
  blocked: string | null;
}
/** An entry with what the core says to fill the forms from (absent from an older core: no "Set up" button). */
export type SetupLink = ImportLink & { setup?: LinkSetup };
export const setupOf = (link: ImportLink): LinkSetup | undefined => (link as SetupLink).setup;

/** A choice as teams.importStart and teams.readyLink take it for something set up that is not one of the candidates. */
export type ConfirmedLinkChoice = LinkChoice & { confirmedService?: string };

// ---- which entries the dialog can walk through

export type SetupStepKind = 'key';

export function setupStepOf(link: ImportLink): SetupStepKind | null {
  return link.type === 'connection' && setupOf(link)?.connectionKind === 'secret' ? 'key' : null;
}

/** States with something the person could still set up: nothing here, or candidates they may not want. */
const OPEN_STATES: readonly string[] = ['missing', 'suggested', 'choose', 'checkByName'];
export const isOpen = (link: ImportLink): boolean => OPEN_STATES.includes(link.state);

/** Whether the row offers "Set up" (a read-only viewer is kept out by the row itself). */
export const canSetUp = (link: ImportLink): boolean => isOpen(link) && !setupOf(link)?.blocked && setupStepOf(link) !== null;

// ---- step 2: the service the person checks

export interface ServiceField { key: 'address' | 'imap' | 'smtp' | 'command' | 'args'; label: string; value: string }

/** What step 2 shows in full and lets the person edit. A key or token alone has no address of its own. */
export function serviceFields(link: ImportLink): ServiceField[] {
  const s = setupOf(link);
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
export interface SetupDone { type: string; id: number; tested: 'works' | 'noTest' | 'unproven' }

export interface SetupStepProps {
  api: YawbleApi;
  link: ImportLink;
  /** The service as the person confirmed it, by ServiceField key. */
  service: Record<string, string>;
  made: SetupMade | null;
}

/** integrations.linkTarget: the same texts a candidate has. */
export interface LinkTarget { id: number; name: string; service: string; account: string | null; works: boolean }

export function linkTarget(api: YawbleApi, type: string, id: number): Promise<LinkTarget> {
  const call = api.call.bind(api) as unknown as (method: 'integrations.linkTarget', params: { type: string; id: number }) => Promise<LinkTarget>;
  return call('integrations.linkTarget', { type, id });
}

/** What was set up, as a row lists it among its choices. */
export const asCandidate = (t: LinkTarget): LinkCandidate => ({ id: t.id, name: t.name, service: t.service, account: t.account, match: 'same', works: t.works });
