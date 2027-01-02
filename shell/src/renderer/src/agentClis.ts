import type { DetectedCli } from '../../shared/coreTypes';
import { dateTime } from './time';

// Every agent CLI preset the app knows (core: Policy/AgentClis.cs), in the order the UI lists them, with the one name each
// has everywhere. Which of them can be picked is the core's to say (agentProfiles.list; see agentOptions.ts). Antigravity
// is not offered; it stays here so a saved setting, an old run or a chat that names it still shows its name.
export const agentClis = [
  { id: 'claude', label: 'Claude Code' },
  { id: 'grok', label: 'Grok Build (xAI)' },
  { id: 'grok-unified', label: 'Grok (unified)' },
  { id: 'codex', label: 'Codex (OpenAI)' },
  { id: 'copilot', label: 'GitHub Copilot' },
  { id: 'antigravity', label: 'Antigravity (Google)' },
  { id: 'yawble-agent', label: 'Yawble Agent' },
] as const;

export type AgentCliId = (typeof agentClis)[number]['id'];

/**
 * The CLIs the tile offers Install for: those whose maker documents an install command the app runs in a terminal (core:
 * Agents/AgentModels.cs InstallCommands), and Yawble Agent, which the core installs itself.
 */
export const installable: readonly string[] = ['claude', 'grok', 'codex', 'copilot', 'yawble-agent'];

export const cliLabel = (id: string): string => agentClis.find((c) => c.id === id)?.label ?? id;

/**
 * Which build of a CLI is installed, as agents.detect's variant names it (core: Agents/GrokDetector.cs): the 'grok' command
 * is either the 1.0.x CLI ("Grok Build (xAI)" agent) or the unified 2.x CLI ("Grok (unified)" agent). Null for no or an unknown variant.
 */
export function cliVariantLabel(variant: string | null | undefined): string | null {
  if (variant === 'unified') return 'the unified Grok CLI (2.x)';
  if (variant === 'legacy') return 'the Grok CLI 1.0.x';
  return null;
}

/**
 * The status chip of an agent whose CLI is installed in the other build (agents.detect's wrongAgent is set: Grok 1.0.x for
 * "Grok (unified)", 2.x for "Grok Build (xAI)"). Its runs stop before they start, so the tile says what it needs instead of "Found".
 */
export function wrongBuildLabel(cliId: string): string {
  if (cliId === 'grok-unified') return 'Needs Grok 2.x';
  if (cliId === 'grok') return 'Needs Grok 1.0.x';
  return 'Cannot run this build';
}

/** Whether an agent can be picked for a chat on this computer, and in a few words why not. */
export function agentAvailability(cli: DetectedCli): { ready: boolean; unavailableReason: string | null } {
  const unavailableReason = !cli.found ? 'Not installed'
    : cli.wrongAgent ? 'Wrong CLI version'
    : cli.signIn?.status === 'signed-in' ? null
    : cli.signIn?.status === 'pending' ? 'Cannot be used on this system yet'
    : needsSignInPermission(cli) ? 'Needs your permission'
    : cli.signIn?.storeProblem ? 'Sign-in could not be read'
    : cli.signIn?.reason === 'expired' ? 'Sign-in expired' : 'Not signed in';
  return { ready: unavailableReason === null, unavailableReason };
}

/**
 * Where an agent's model sign-in is during its runs, as agents.commandLine's signInMode says it: "held" (the run's gateway
 * holds it; the run has a run token only) or "copied" (the sign-in itself is inside the run: only an older core sends it).
 * Any other value (an older core sends none) shows nothing.
 */
export function signInModeLabel(mode: string | null | undefined): string | null {
  if (mode === 'held') return 'sign-in held by Yawble';
  return mode === 'copied' ? 'sign-in copied into the run' : null;
}

/**
 * The CLIs the core itself installs and updates, with no terminal (agents.install / agents.update): Yawble Agent, from
 * Yawble Cloud's release, its checksum checked. Its runs never update it themselves (YAWBLE_AGENT_NO_UPDATE=1).
 */
export const installedByApp: readonly string[] = ['yawble-agent'];

/** What a not-installed tile of a CLI the app installs says, instead of the maker's install help. */
export const appInstallHelp = 'Not installed. Install downloads it from Yawble Cloud, checks it and puts it in place on this computer.';

/** The agents whose whole label is their name: without the last word one Grok agent could be taken for the other. */
const wholeNames: readonly string[] = ['grok', 'grok-unified'];

/**
 * The CLI's name without its maker ("Codex", "Claude Code"), as the core's DisplayName says it in "Your Codex settings".
 * "Grok Build (xAI)" and "Grok (unified)" stay whole, as they do there.
 */
export const cliName = (id: string): string => (wholeNames.includes(id) ? cliLabel(id) : cliLabel(id).replace(/\s*\([^)]*\)\s*$/, ''));

/** A sign-in the app can start: the command it runs (what a remote view shows), and what to know before starting. */
export interface SignInOffer { command: string; note: string | null }

/**
 * Whether the app can start this CLI's sign-in (agents.signIn): Grok (unified), installed in the build it needs, not
 * signed in, from a core that names the command. Null otherwise: the core's detail stands alone, with no button, note or
 * command. The core names no command while the app's sign-in cannot help (core: Agents/GrokSignIn.cs decides that, and
 * its detail says what to do instead); an older core names none either.
 */
export function signInOffer(cli: DetectedCli | null | undefined): SignInOffer | null {
  if (cli?.cliId !== 'grok-unified' || !cli.found || cli.wrongAgent || cli.notOnThisSystem) return null;
  const s = cli.signIn;
  if (s?.status !== 'not-signed-in' || !s.signInCommand) return null;
  return { command: s.signInCommand, note: s.signInNote || null };
}

/**
 * GitHub Copilot on a Mac whose sign-in the person has not yet let Yawble read (agents.detect's signIn.needsPermission).
 * An older core does not send the field: false, so no button. A custom agent is never asked here (its tile passes custom).
 */
export function needsSignInPermission(cli: DetectedCli | null | undefined): boolean {
  return cli?.cliId === 'copilot' && !!cli.found && cli.signIn?.status === 'not-signed-in' && cli.signIn.needsPermission === true;
}

/** What the person is told before pressing Allow access, and after each answer of agents.allowSignInRead. */
export const allowAccessText = {
  before: "macOS will ask whether Yawble may read GitHub Copilot's sign-in. Choose Always Allow, or it asks again after a restart.",
  waiting: 'Waiting for your answer: answer the macOS prompt.',
  remote: 'Allowing access is done in the Yawble window on the Mac itself. Open Settings, then Agents there, and press Allow access.',
  allowed: "Access allowed. GitHub Copilot's sign-in is checked again.",
  notNeeded: "Yawble did not need to ask. GitHub Copilot's sign-in is checked again.",
  denied: "macOS did not allow it, so Yawble cannot read GitHub Copilot's sign-in. Press Allow access to try again.",
  noAnswer: 'No answer arrived in time. If the macOS prompt is still open, answer it, then press Detect again. Otherwise press Allow access again.',
  notFound: "GitHub Copilot has no sign-in on this Mac yet. Sign in to Copilot first, then press Allow access.",
  busy: 'macOS is still asking. Answer its prompt; this list updates when you are back in this window.',
  unknown: 'macOS gave an answer this version of Yawble does not know. Press Detect again.',
} as const;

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
