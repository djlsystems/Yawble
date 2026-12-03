// A request to run a program on this computer, shell side: the words of its card (TaskAskCard) and of the list of
// programs agents may run (TasksPanel). The core says who asks (ask.asker: concierge, manager, member, script or
// companion) and what would run (ask.detail); an ask from a core that does not say who asks is read from its requester key.
import { requesterName } from './requester';
import type { IntegrationAsk, TaskAskSecret } from '../../shared/coreTypes';

/** Who asks, by kind: the core's word, else read from the requester key ("_concierge/...", "_companion/...", "Team/Member"). */
export function askerKind(a: Pick<IntegrationAsk, 'member' | 'asker'>): string {
  if (a.asker) return a.asker;
  if (a.member.startsWith('_concierge')) return 'concierge';
  if (a.member.startsWith('_companion')) return 'companion';
  return 'member';
}

/**
 * The card's first line: "Site's Manager asks to run a program on this computer", "The Concierge asks to run a program
 * on this computer for Site", "DeveloperAda of Site asks ...", or "Claude Code (a paired program) asks ...".
 */
export function programAskTitle(a: Pick<IntegrationAsk, 'member' | 'asker' | 'team'>, team?: string | null): string {
  const of = team ?? a.team ?? (a.member.includes('/') && !a.member.startsWith('_') ? a.member.split('/')[0] : null);
  const does = 'asks to run a program on this computer';
  switch (askerKind(a)) {
    case 'concierge': return `The Concierge ${does}${of ? ` for ${of}` : ''}`;
    case 'companion': return `${requesterName(a.member)} (a paired program) ${does}${of ? ` for ${of}` : ''}`;
    case 'manager': return of ? `${of}'s Manager ${does}` : `The Manager ${does}`;
    default: {
      const who = requesterName(a.member, { memberOnly: true });
      return of ? `${who} of ${of} ${does}` : `${who} ${does}`;
    }
  }
}

/** "the token from your Azure connection (as AZURE_TOKEN)": a secret by its Connection's name, never its value. */
export const secretWords = (s: TaskAskSecret): string => `the ${s.field} from your ${s.connection} connection (as ${s.env})`;

/** A time limit in words: "90 seconds", "1 minute", "10 minutes", "2 hours", "1 hour 30 minutes". */
export function timeLimitWords(seconds: number): string {
  const n = (v: number, unit: string) => `${v} ${unit}${v === 1 ? '' : 's'}`;
  if (seconds < 120 && seconds % 60 !== 0) return n(seconds, 'second');
  const minutes = Math.floor(seconds / 60);
  const rest = seconds % 60;
  if (minutes < 60) return rest ? `${n(minutes, 'minute')} ${n(rest, 'second')}` : n(minutes, 'minute');
  const hours = Math.floor(minutes / 60);
  const left = minutes % 60;
  return left ? `${n(hours, 'hour')} ${n(left, 'minute')}` : n(hours, 'hour');
}

/**
 * A name for an entry the person adds without typing one, made as the core makes a request's: the program's file name
 * and its first plain argument, in a-z, 0-9, '.', '_' and '-' ("pwsh" + "scripts/deploy.ps1" is "pwsh-deploy").
 */
export function programNameFor(program: string, args: string[]): string {
  const word = (text: string) => (text.replace(/\\/g, '/').split('/').pop() ?? '').replace(/\.[^.]*$/, '').toLowerCase()
    .replace(/[^a-z0-9._-]/g, '-').replace(/^[-._]+|[-._]+$/g, '');
  const first = args.find((a) => a.length > 0 && !a.startsWith('-') && !a.startsWith('/'));
  const name = [word(program), first ? word(first) : ''].filter((w) => w.length > 0).join('-') || 'program';
  return name.slice(0, 32).replace(/[-._]+$/g, '');
}

/** Who asked for an entry of the list, in words: "the Concierge", a paired program's name, or the member's name. */
export function entryAskerWords(key: string | null | undefined): string {
  if (!key) return 'an agent';
  if (key.startsWith('_concierge')) return 'the Concierge';
  return requesterName(key, { memberOnly: true });
}

/** How long ago, in words: "just now", "5 min ago", "3 h ago", "2 d ago"; empty for no time or one in the future. */
export function agoWords(at: string | null | undefined, now = Date.now()): string {
  if (!at) return '';
  const ms = now - Date.parse(at);
  if (!Number.isFinite(ms) || ms < 0) return '';
  const min = Math.floor(ms / 60_000);
  if (min < 1) return 'just now';
  if (min < 60) return `${min} min ago`;
  const h = Math.floor(min / 60);
  return h < 24 ? `${h} h ago` : `${Math.floor(h / 24)} d ago`;
}
