// A request to run a program on this computer, shell side: the words of its card (TaskAskCard) and of the list of
// programs agents may run (TasksPanel). The core says who asks (ask.asker: concierge, manager, member, script or
// companion) and what would run (ask.detail); an ask from a core that does not say who asks is read from its requester key.
import { requesterName } from './requester';
import type { IntegrationAsk, TaskAskSecret } from '../../shared/api';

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
