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
import type { Connection, ImportLink, LinkCandidate, LinkTarget, LinkType, LinkUses, SetupConnectionKind } from '../../shared/coreTypes';
import type { YawbleApi } from '../../shared/ipc';
import { readOnly } from './remoteAccess';

// ---- which entries the dialog can walk through

export type SetupStepKind = 'connection' | 'cli' | 'mcp' | 'api';

/** The kind of Connection the entry is set up with here: its own, or an email account for a mailbox. */
export const connectionKindOf = (link: ImportLink): SetupConnectionKind | null =>
  (link.type === 'email' ? (link.setup ? 'email' : null) : link.type === 'connection' ? link.setup?.connectionKind ?? null : null);

export function setupStepOf(link: ImportLink): SetupStepKind | null {
  if (link.setup && (link.type === 'cli' || link.type === 'mcp')) return link.type;
  if (link.setup && (link.type === 'api' || link.type === 'website')) return 'api';
  return connectionKindOf(link) ? 'connection' : null;
}

/** Whether an MCP entry is a server at an address: only such a one has a sign-in in the file, and no program. */
export function isRemoteServer(link: ImportLink): boolean {
  const s = link.setup;
  return !!s && (s.address !== null || s.authType !== null || s.hidden.includes('address'));
}

/** States with something the person could still set up: nothing here, or candidates they may not want. */
const OPEN_STATES: readonly string[] = ['missing', 'suggested', 'choose', 'checkByName'];
export const isOpen = (link: ImportLink): boolean => OPEN_STATES.includes(link.state);

/** Whether the entry can be set up with the dialog, whoever is looking. */
export const canSetUp = (link: ImportLink): boolean => isOpen(link) && !link.setup?.blocked && setupStepOf(link) !== null;
/** Whether its row shows the "Set up" button (a read-only viewer can make nothing), and so whether a text may point to it. */
export const offersSetUp = (link: ImportLink): boolean => !readOnly.value && canSetUp(link);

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

export interface ServiceField {
  key: 'address' | 'docsUrl' | 'provider' | 'imap' | 'smtp' | 'command' | 'args'; label: string; value: string;
  /** May stay empty. */
  optional?: boolean;
  /** Arguments, one per line: a program may take none. */
  list?: boolean;
  /** The file had some and left them out: empty is confirmed only once the person says there are none (`none`). */
  lost?: boolean; none?: boolean;
}

/** "host:port" as its two parts; null when it is not a host with a port from 1 to 65535. */
export function serverParts(value: string): { host: string; port: string } | null {
  const m = /^(\S+):(\d{1,5})$/.exec(value.trim());
  return m && Number(m[2]) >= 1 && Number(m[2]) <= 65535 ? { host: m[1]!, port: m[2]! } : null;
}
const PORTS = { imap: '993', smtp: '465' } as const;
/** A server typed or given without a port gets the usual TLS one, shown before it is confirmed. */
export function withPort(key: ServiceField['key'], value: string): string {
  const v = value.trim();
  return (key === 'imap' || key === 'smtp') && v && !/:\d*$/.test(v) ? `${v}:${PORTS[key]}` : v;
}
/** The arguments as they are sent: each line trimmed, empty ones dropped (what McpAddDialog saves). */
export const argLines = (value: string): string[] => value.split('\n').map((a) => a.trim()).filter((a) => a.length > 0);
/** The value as it is confirmed, shown and then used. */
export const asConfirmed = (key: ServiceField['key'], value: string): string => (key === 'args' ? argLines(value).join('\n') : withPort(key, value));

/** Whether the values of step 2 can be confirmed: none empty but an optional one and a program's arguments, each server with a usable port. */
export const confirmable = (fields: readonly ServiceField[]): boolean =>
  fields.every((f) => (f.value.trim() ? f.key !== 'imap' && f.key !== 'smtp' || serverParts(withPort(f.key, f.value)) !== null
    : f.optional || (!!f.list && (!f.lost || !!f.none))));

/**
 * What step 2 shows in full and lets the person edit: what the sign-in goes to. A key or token alone has no address of its
 * own. A file has no address for a website or OAuth Connection: the person types it here.
 */
export function serviceFields(link: ImportLink): ServiceField[] {
  const s = link.setup;
  if (!s) return [];
  if (link.type === 'cli') return [{ key: 'command', label: 'Program', value: s.command ?? '' }];
  if (link.type === 'api' || link.type === 'website') {
    const address: ServiceField = { key: 'address', label: link.type === 'website' ? 'Site address' : 'Service address', value: s.address ?? '' };
    return link.type === 'website' ? [address]
      : [address, { key: 'docsUrl', label: 'Documentation address (may be empty)', value: s.docsUrl ?? '', optional: true }];
  }
  if (link.type === 'mcp') {
    return isRemoteServer(link) ? [{ key: 'address', label: 'Address', value: s.address ?? '' }] : [
      { key: 'command', label: 'Program', value: s.command ?? '' },
      { key: 'args', label: 'Arguments, one per line', value: s.args.join('\n'), list: true, lost: s.hidden.includes('args') },
    ];
  }
  switch (connectionKindOf(link)) {
    case 'email': return [
      { key: 'imap', label: 'IMAP server', value: withPort('imap', s.imap ?? s.uses?.imap ?? '') },
      { key: 'smtp', label: 'SMTP server', value: withPort('smtp', s.smtp ?? s.uses?.smtp ?? '') },
    ];
    case 'website': return [{ key: 'address', label: 'Site', value: s.address ?? '' }];
    case 'oauth': return [{ key: 'provider', label: 'Provider address', value: s.provider ?? s.address ?? '' }];
    default: return s.address ? [{ key: 'address', label: 'Address', value: s.address }] : [];
  }
}

/** The place for later "where to get the key" guides, drawn in step 1. There are none yet. */
export function keyGuide(_link: ImportLink): string | null {
  return null;
}

// ---- what a step gets and gives

/**
 * What the step saved, which the frame keeps: a retry edits it instead of making a second one. connection: a Connection made
 * here (never one that was already there and only picked). id: the integration made here, of the entry's type.
 */
export interface SetupMade {
  connection?: Connection; id?: number;
  /** An MCP server's name as it was saved here: a retry saves under it again. */
  name?: string;
}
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
    if (key === 'address' || key === 'provider' || key === 'docsUrl') {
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

/** What McpAddDialog's form is filled with when the guided setup embeds it. The program or address is not editable there. */
export interface McpSetup {
  name: string;
  /** Saved here before under this name: a retry saves the same server. */
  savedName: string | null;
  remote: boolean;
  command: string; args: string[]; url: string;
  signIn: 'oauth' | 'token' | 'none';
  /** The token's header when it is not Authorization: Bearer, else ''. */
  header: string;
  /** The file says a header carries the token and does not name it: the name is typed, or the usual sign-in picked. */
  headerMissing: boolean;
  /** The variables the file names, without values. */
  env: { name: string; secret: boolean }[];
  /** The Connection the file says it uses. */
  uses: LinkUses | null;
  /** A Connection made here before, picked again. */
  connection: Connection | null;
  /** The file the person is shown and approves; null: none would run, so nothing can be approved. Unused for a remote server. */
  expectPath: string | null;
}

/** What the API panel's form is filled with when the guided setup embeds it. The addresses are not editable there. */
export interface ApiSetup {
  name: string;
  /** Saved here before under this name: a retry edits the same entry. */
  savedName: string | null;
  website: boolean;
  /** The service or site address and the documentation address ('' for none), as confirmed. */
  address: string; docsUrl: string;
  /** How the file says it signs in. */
  authType: string | null; authName: string | null;
  /** The Connection the file says it uses. */
  uses: LinkUses | null;
  /** A Connection made here before. */
  connection: Connection | null;
}

/**
 * Whether the allowed actions of the file can go to what was just set up: 'offer' when it is the file's service, 'notSame'
 * when it is not, null when the file has none.
 */
export type RulesOffer = 'offer' | 'notSame' | null;
export const RULES_NOT_SAME = 'The allowed actions of the file were not taken over, because the service is not the one in the file.';

/** What was set up, as a row lists it among its choices. */
export const asCandidate = (t: LinkTarget): LinkCandidate => ({ ...t, match: 'same' });
