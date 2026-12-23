// A request to run a program on this computer, shell side: the words of its card (TaskAskCard) and of the list of
// programs agents may run (TasksPanel). The core says who asks (ask.asker: concierge, manager, member, script or
// companion) and what would run (ask.detail); an ask from a core that does not say who asks is read from its requester key.
import { requesterName } from './requester';
import type { IntegrationAsk, TaskAskSecret, TaskParam } from '../../shared/coreTypes';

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

/**
 * Whether `problem` only says again what the row of a secret with no Connection chosen says: the core's words for one are
 * "<variable>: <openReason>", or "<variable>: which Connection?" when the file gave no name.
 */
export function repeatsOpenReason(problem: string, open: readonly { name: string; openReason?: string | null }[]): boolean {
  const said = problem.trim();
  return open.some((b) => said === `${b.name}: which Connection?` || (!!b.openReason && said === `${b.name}: ${b.openReason}`.trim()));
}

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

/** "a", "a or b", "a, b or c". */
export function orList(items: string[]): string {
  if (items.length <= 1) return items[0] ?? '';
  return `${items.slice(0, -1).join(', ')} or ${items[items.length - 1]}`;
}

/** A parameter's list from the core: only well-formed entries (a name and a known kind); none for an older core. */
export function paramsOf(list: TaskParam[] | null | undefined): TaskParam[] {
  if (!Array.isArray(list)) return [];
  return list.filter((p) => !!p && typeof p.name === 'string' && p.name.length > 0 && ['commit', 'int', 'choice', 'names'].includes(p.kind));
}

/** The most test names a "names" parameter takes when it states none, and the most it may state. */
export const NAMES_DEFAULT_MAX = 50;
export const NAMES_LIMIT_MAX = 200;
export const NAMES_TEXT_MAX = 4000;

/** How many names a "names" parameter takes: its max when it is a whole number from 1 to 200, else 50. */
export function namesMax(p: Pick<TaskParam, 'max'>): number {
  const m = p.max;
  return typeof m === 'number' && Number.isInteger(m) && m >= 1 && m <= NAMES_LIMIT_MAX ? m : NAMES_DEFAULT_MAX;
}

/** What a parameter takes, in words: "a commit of the repository", "a whole number from 1 to 8", "debug or release". */
export function paramKindWords(p: TaskParam): string {
  if (p.kind === 'commit') return 'a commit of the repository';
  if (p.kind === 'int') return p.min != null && p.max != null ? `a whole number from ${p.min} to ${p.max}` : 'a whole number';
  if (p.kind === 'names') return `one or more test names joined by |: letters, digits, _ and ., each starting with a letter; at most ${namesMax(p)} names and ${NAMES_TEXT_MAX} characters`;
  return p.choices?.length ? `one of ${orList(p.choices)}` : 'one of a fixed list';
}

/** A value as the person reads it: a full commit sha is cut to 7 characters and "…"; anything else as it is. */
export function paramValueShort(p: Pick<TaskParam, 'kind'> | null, value: string): string {
  return p?.kind === 'commit' && /^[0-9a-f]{12,}$/i.test(value) ? `${value.slice(0, 7)}…` : value;
}

/**
 * The plain line shown before the answers of a request to run a program with parameters: what Always allow lets the
 * team do with it. Null for a program without parameters.
 * "Always allow lets the team run this on any commit it makes, as you."
 * "Always allow lets the team run this with any jobs in 1 to 8, as you."
 */
export function alwaysAllowParamsLine(params: TaskParam[]): string | null {
  if (!params.length) return null;
  const parts: string[] = [];
  if (params.some((p) => p.kind === 'commit')) parts.push('on any commit it makes');
  for (const p of params) {
    if (p.kind === 'int') parts.push(p.min != null && p.max != null ? `with any ${p.name} in ${p.min} to ${p.max}` : `with any whole number as ${p.name}`);
    else if (p.kind === 'names') parts.push(`with any list of up to ${namesMax(p)} test names as ${p.name}`);
    else if (p.kind === 'choice') parts.push(`with any ${p.name} in ${p.choices?.length ? orList(p.choices) : 'its list'}`);
  }
  return `Always allow lets the team run this ${parts.join(' and ')}, as you.`;
}

/** One argument of a request as shown: its text, and the parameter whose value it is (null: a fixed argument). */
export interface MarkedArg { text: string; param: TaskParam | null }

/**
 * The request's arguments with each parameter's argument marked. paramArgs gives, for each parameter, the index of its
 * filled-in argument: a list in the order of params, or by name. An index outside args marks nothing.
 */
export function markedArgs(args: string[], params: TaskParam[], paramArgs: number[] | Record<string, number> | null | undefined): MarkedArg[] {
  const out: MarkedArg[] = args.map((text) => ({ text, param: null }));
  if (!paramArgs || typeof paramArgs !== 'object' || !params.length) return out;
  const mark = (p: TaskParam | undefined, i: unknown) => {
    if (p && typeof i === 'number' && Number.isInteger(i) && i >= 0 && i < out.length) out[i].param = p;
  };
  if (Array.isArray(paramArgs)) paramArgs.forEach((i, n) => mark(params[n], i));
  else for (const p of params) mark(p, Object.prototype.hasOwnProperty.call(paramArgs, p.name) ? paramArgs[p.name] : undefined);
  return out;
}

/** A run's values in words, in the order of params (then any other): "commit <first 7 of its sha>…, jobs 4"; '' without values. */
export function runValuesText(values: Record<string, string> | null | undefined, params: TaskParam[]): string {
  if (!values || typeof values !== 'object') return '';
  const names = [...params.map((p) => p.name).filter((n) => n in values), ...Object.keys(values).filter((n) => !params.some((p) => p.name === n))];
  // A value the entry does not describe (its parameter is gone, or the entry is not listed) is cut like a commit when it
  // looks like a sha, so a row never shows 40 characters.
  return names.map((n) => {
    const p = params.find((x) => x.name === n) ?? null;
    return `${n} ${paramValueShort(p ?? { kind: 'commit' }, String(values[n]))}`;
  }).join(', ');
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
