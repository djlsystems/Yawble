// The UI text: labels and wording the screens (and the desktop app) show, word for word.
import { CONCIERGE_WRITER, PERSON_WRITER, type Ident, type WatchFireOn } from './coreTypes';

export const TEAM_LOCALHOST_LABEL = 'Allow localhost (macOS)';
/** The warning shown with the toggle, word for word. */
export const TEAM_LOCALHOST_WARNING = "Agents on this team can open local ports and connect to any service listening on this Mac's localhost (your dev servers, local databases). Needed for classic `dotnet test` (VSTest) and some other test runners. While it is on, a server an agent starts on `0.0.0.0` can be reached from other machines on your network unless the macOS firewall blocks it. Keep the macOS firewall on. Outbound traffic still goes only through the gateway.";
/** Shown instead of the warning when the setting is on for a team that runs on Windows or Linux. */
export const TEAM_LOCALHOST_MAC_ONLY = 'This matters only when the team runs on a Mac.';
export const TEAM_READ_WEB_LABEL = 'Read the web';
// The core's checks of one allowed-recipients rule (core: Email/MailSend.cs, Rule, AddressProblem, DomainProblem, Shown), with its
// words, so the screen refuses what the core would before asking. The core checks again and its refusal is shown as it comes.
const LOCAL_EXTRA = ".!#$%&'*+/=?^_`{|}~-";
const asciiLetterOrDigit = (c: string) => /^[A-Za-z0-9]$/.test(c);
const shownText = (s: string, max = 100) => {
  const cut = s.length > max ? s.slice(0, max) : s;
  const control = (n: number) => n <= 0x1f || (n >= 0x7f && n <= 0x9f); // .NET char.IsControl
  const out = [...cut].map((c) => c === '\r' ? '\\r' : c === '\n' ? '\\n' : control(c.charCodeAt(0)) ? `\\u${c.charCodeAt(0).toString(16).padStart(4, '0')}` : c).join('');
  return s.length > max ? out + '…' : out;
};
function mailDomainProblem(domain: string): string | null {
  if (domain.length === 0 || domain.length > 253) return 'the domain is empty or too long';
  const labels = domain.split('.');
  if (labels.length < 2) return `the domain '${shownText(domain)}' has no dot`;
  for (const l of labels)
    if (l.length === 0 || l.length > 63 || [...l].some((c) => !asciiLetterOrDigit(c) && c !== '-') || l.startsWith('-') || l.endsWith('-'))
      return `the domain '${shownText(domain)}' is not a domain name`;
  return null;
}
function mailAddressProblem(address: string): string | null {
  if (address.length === 0) return 'it is empty';
  if (address.length > 254) return 'it is longer than 254 characters';
  const chars = [...address];
  if (chars.some((c) => c === '\r' || c === '\n')) return 'it holds a line break';
  if (chars.some((c) => c === ',' || c === ';')) return 'it is a list; give each address as its own item';
  if (chars.some((c) => c === '<' || c === '>' || c === '"' || /\s/.test(c))) return 'give the bare address, without a name';
  if (chars.some((c) => c.charCodeAt(0) < 0x21 || c.charCodeAt(0) > 0x7e)) return 'it has a character outside plain ASCII';
  const at = address.indexOf('@');
  if (at < 0) return 'it has no @';
  if (at !== address.lastIndexOf('@')) return 'it has more than one @';
  const local = address.slice(0, at);
  if (local.length === 0 || local.length > 64 || [...local].some((c) => !asciiLetterOrDigit(c) && !LOCAL_EXTRA.includes(c))
    || local.startsWith('.') || local.endsWith('.') || local.includes('..'))
    return 'the part before @ is not a mailbox name';
  return mailDomainProblem(address.slice(at + 1));
}
/** One allowed-recipients rule as the core stores it (an exact address or "@domain", trimmed, lower case), or the core's words for why it
 * is not one. */
export function emailRule(text: string): { rule: string } | { problem: string } {
  const t = text.trim();
  const refuse = (why: string) => ({ problem: `'${shownText(t)}' is not an address (name@example.com) or a domain (@example.com): ${why}` });
  if (t.startsWith('@')) {
    const domain = t.slice(1);
    const bad = [...domain].some((c) => c.charCodeAt(0) < 0x21 || c.charCodeAt(0) > 0x7e || '@,;<>"'.includes(c));
    const problem = mailDomainProblem(domain);
    if (bad || problem !== null) return refuse(problem ?? 'it is not a domain name');
    return { rule: t.toLowerCase() };
  }
  const problem = mailAddressProblem(t);
  return problem !== null ? refuse(problem) : { rule: t.toLowerCase() };
}
/** What holds the run slots, in words: "No agents running", "2 agents running", "2 agents, 1 script running", "1 script running". */
export function runningWords(running: number, scripts = 0): string {
  const s = Math.max(0, Math.min(scripts, running));
  const a = Math.max(0, running - s);
  const agents = `${a} agent${a === 1 ? '' : 's'}`;
  const script = `${s} script${s === 1 ? '' : 's'}`;
  if (a === 0 && s === 0) return 'No agents running';
  return `${a === 0 ? script : s === 0 ? agents : `${agents}, ${script}`} running`;
}
/** Who wrote a version, as a person reads it: "you (Settings > Skills)", "the retro of deliverable 12", "the Concierge's retrospective" or the writer's name. */
export function writerText(v: { writer: string | null; deliverable: Ident | null; restoredFrom?: number | null }): string {
  if (v.writer === PERSON_WRITER) return v.restoredFrom ? `you (restored version ${v.restoredFrom})` : 'you (Settings > Skills)';
  if (v.deliverable !== null) return `the retro of deliverable ${v.deliverable}`;
  if (v.writer === CONCIERGE_WRITER) return "the Concierge's retrospective";
  return v.writer ?? 'unknown';
}
export const WATCH_FIRE_ON_LABELS: Record<WatchFireOn, string> = { added: 'Added files', 'added-or-changed': 'Added or changed', any: 'Any change' };
