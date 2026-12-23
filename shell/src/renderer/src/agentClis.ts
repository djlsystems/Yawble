import type { AgentProfileRow, DetectedCli } from '../../shared/coreTypes';
import { dateTime } from './time';

// The agent CLI presets the app can run (core: Policy/AgentClis.cs), in the order the UI lists them.
export const agentClis = [
  { id: 'claude', label: 'Claude Code' },
  { id: 'grok', label: 'Grok' },
  { id: 'codex', label: 'Codex (OpenAI)' },
  { id: 'copilot', label: 'GitHub Copilot' },
  { id: 'antigravity', label: 'Antigravity (Google)' },
  { id: 'yawble-agent', label: 'Yawble Agent' },
] as const;

export type AgentCliId = (typeof agentClis)[number]['id'];

/**
 * The CLIs the tile offers Install for: those whose maker documents an install command the app runs in a terminal (core:
 * Agents/AgentModels.cs InstallCommands), and Yawble Agent, which the core installs itself. Not Grok: its install ends in
 * grok's default sign-in, which Yawble cannot use yet, so its tile has the core's install help and no button.
 */
export const installable: readonly string[] = ['claude', 'codex', 'copilot', 'yawble-agent'];

/**
 * An agent's id as the app uses it now. "grok-unified" (any letter case, spaces around it) is an older name of "grok":
 * stored settings, old history and an older core may still say it, and it is read as "grok" everywhere.
 */
export const canonicalCli = (id: string): string => (/^\s*grok-unified\s*$/i.test(id) ? 'grok' : id);

export const cliLabel = (id: string): string => agentClis.find((c) => c.id === canonicalCli(id))?.label ?? id;

/** agents.detect's rows with one Grok: an older core sends two, and the "grok-unified" one is the one that describes Grok 2.x. */
export function oneGrok(rows: DetectedCli[]): DetectedCli[] {
  const older = rows.find((r) => r.cliId !== 'grok' && canonicalCli(r.cliId) === 'grok');
  if (!older) return rows;
  const row = { ...older, cliId: 'grok' };
  return rows.some((r) => r.cliId === 'grok')
    ? rows.filter((r) => r !== older).map((r) => (r.cliId === 'grok' ? row : r))
    : rows.map((r) => (r === older ? row : r));
}

/** agentProfiles.list's rows with one built-in Grok (as oneGrok), and the person's own agents based on it by its id now. */
export function oneGrokProfiles(rows: AgentProfileRow[]): AgentProfileRow[] {
  const isOlder = (r: AgentProfileRow) => !r.custom && r.name !== 'grok' && canonicalCli(r.name) === 'grok';
  const older = rows.find(isOlder);
  const grok = rows.find((r) => !r.custom && r.name === 'grok');
  const merged = older && { ...older, name: 'grok', baseCli: 'grok', defaultModel: older.defaultModel || grok?.defaultModel || '' };
  return rows
    .filter((r) => !(grok && isOlder(r)))
    .map((r) => (merged && (r === grok || r === older) ? merged : { ...r, baseCli: canonicalCli(r.baseCli) }));
}

/** Which Grok is installed, as agents.detect's variant names it (core: Agents/GrokDetector.cs). Null for no or an unknown variant. */
export function cliVariantLabel(variant: string | null | undefined): string | null {
  if (variant === 'unified') return 'the Grok CLI 2.x';
  if (variant === 'legacy') return 'the Grok CLI 1.0.x';
  return null;
}

/**
 * The status chip of an agent that cannot run the version of its CLI installed here (agents.detect's wrongAgent is set:
 * Grok 1.0.x). Its runs stop before they start, so the tile says what it needs instead of "Found".
 */
export function wrongBuildLabel(cliId: string): string {
  return canonicalCli(cliId) === 'grok' ? 'Needs Grok 2.x' : 'Cannot run this build';
}

/**
 * Where an agent's model sign-in is during its runs, as agents.commandLine's signInMode says it: "held" (the run's gateway
 * holds it; the run has a run token only) or "copied" (the sign-in itself is inside the run). Antigravity's says why.
 * Any other value (an older core sends none) shows nothing.
 */
export function signInModeLabel(mode: string | null | undefined, cliId: string): string | null {
  if (mode === 'held') return 'sign-in held by Yawble';
  if (mode !== 'copied') return null;
  return cliId === 'antigravity'
    ? 'sign-in copied into the run (its Google account sign-in talks to Google over TLS, which the gateway cannot hold)'
    : 'sign-in copied into the run';
}

/**
 * The CLIs the core itself installs and updates, with no terminal (agents.install / agents.update): Yawble Agent, from
 * Yawble Cloud's release, its checksum checked. Its runs never update it themselves (YAWBLE_AGENT_NO_UPDATE=1).
 */
export const installedByApp: readonly string[] = ['yawble-agent'];

/** What a not-installed tile of a CLI the app installs says, instead of the maker's install help. */
export const appInstallHelp = 'Not installed. Install downloads it from Yawble Cloud, checks it and puts it in place on this computer.';

/** The CLI's name without its maker ("Codex", "Claude Code"), as the core's DisplayName says it in "Your Codex settings". */
export const cliName = (id: string): string => cliLabel(id).replace(/\s*\([^)]*\)\s*$/, '');

/** A sign-in the app can start: the command it runs (what a remote view shows), and what to know before starting. */
export interface SignInOffer { command: string; note: string | null }

/**
 * Whether the app can start this CLI's sign-in (agents.signIn): Grok, installed in the version it needs, not signed in,
 * from a core that names the command. Null otherwise: the core's detail stands alone, with no button, note or command.
 * The core names no command while the app's sign-in cannot help (core: Agents/GrokSignIn.cs decides that, and its detail
 * says what to do instead); an older core names none either.
 */
export function signInOffer(cli: DetectedCli | null | undefined): SignInOffer | null {
  if (!cli || canonicalCli(cli.cliId) !== 'grok' || !cli.found || cli.wrongAgent) return null;
  const s = cli.signIn;
  if (s?.status !== 'not-signed-in' || !s.signInCommand) return null;
  return { command: s.signInCommand, note: s.signInNote || null };
}

const GROK_REFUSED = "The app's last Grok request was refused";

/**
 * The core's sign-in detail with the refusal's instant (signIn.refusedAt, UTC) written into the sentence in the
 * viewer's local time, the way the rest of the app shows an instant: "The app's last Grok request (<time>) was refused".
 * A detail without that sentence, or without an instant, is returned as it is.
 */
export function signInDetailText(signIn: { detail: string | null; refusedAt?: string | null } | null | undefined): string | null {
  const detail = signIn?.detail ?? null;
  if (!detail || !signIn?.refusedAt) return detail;
  const when = dateTime(signIn.refusedAt);
  return when ? detail.replace(GROK_REFUSED, `The app's last Grok request (${when}) was refused`) : detail;
}
