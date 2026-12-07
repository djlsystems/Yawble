// The agent CLI presets the app can run (core: Policy/AgentClis.cs), in the order the UI lists them.
export const agentClis = [
  { id: 'claude', label: 'Claude Code' },
  { id: 'grok', label: 'Grok (xAI)' },
  { id: 'grok-unified', label: 'Grok (unified)' },
  { id: 'codex', label: 'Codex (OpenAI)' },
  { id: 'copilot', label: 'GitHub Copilot' },
  { id: 'antigravity', label: 'Antigravity (Google)' },
  { id: 'yawble-agent', label: 'Yawble Agent' },
] as const;

export type AgentCliId = (typeof agentClis)[number]['id'];

/** The CLIs whose maker documents an install command the app can run for the person (core: Agents/AgentModels.cs InstallCommands). */
export const installable: readonly string[] = ['claude', 'grok', 'codex', 'copilot'];

export const cliLabel = (id: string): string => agentClis.find((c) => c.id === id)?.label ?? id;

/**
 * Which build of a CLI is installed, as agents.detect's variant names it (core: Agents/GrokDetector.cs): the 'grok' command
 * is either the 1.0.x CLI ("Grok" agent) or the unified 2.x CLI ("Grok (unified)" agent). Null for no or an unknown variant.
 */
export function cliVariantLabel(variant: string | null | undefined): string | null {
  if (variant === 'unified') return 'the unified Grok CLI (2.x)';
  if (variant === 'legacy') return 'the Grok CLI 1.0.x';
  return null;
}

/**
 * The status chip of an agent whose CLI is installed in the other build (agents.detect's wrongAgent is set: Grok 1.0.x for
 * "Grok (unified)", 2.x for "Grok"). Its runs stop before they start, so the tile says what it needs instead of "Found".
 */
export function wrongBuildLabel(cliId: string): string {
  if (cliId === 'grok-unified') return 'Needs Grok 2.x';
  if (cliId === 'grok') return 'Needs Grok 1.0.x';
  return 'Cannot run this build';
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

/** One way to install a CLI on one operating system: what it is for, the command to paste, and what it does. */
export interface InstallStep { os: string; command: string; note: string }

/**
 * How the person installs and updates a CLI the app neither installs nor updates (Yawble Agent: its runs start with
 * --no-update-check and YAWBLE_AGENT_NO_UPDATE=1). From yawble-agent's own install scripts (scripts/install.ps1,
 * scripts/install.sh) and its `update` command.
 */
export interface CliGuide { install: Record<'win32' | 'linux' | 'darwin', InstallStep>; signIn: string; update: string }

export const cliGuides: Readonly<Record<string, CliGuide>> = {
  'yawble-agent': {
    install: {
      win32: { os: 'Windows', command: 'irm https://cloud.yawble.ai/agent/install.ps1 | iex',
        note: 'Run it in PowerShell. For 64-bit Intel or AMD Windows. It installs to %LOCALAPPDATA%\\Programs\\yawble-agent and adds that folder to your PATH.' },
      linux: { os: 'Linux', command: 'curl -fsSL https://cloud.yawble.ai/agent/install.sh | sh',
        note: 'Run it in a terminal. For 64-bit Intel or AMD Linux. It installs to ~/.local/bin; add that folder to your PATH if the script says it is missing.' },
      darwin: { os: 'macOS', command: 'curl -fsSL https://cloud.yawble.ai/agent/install.sh | sh',
        note: 'Run it in Terminal. For Macs with Apple silicon. It installs to ~/.local/bin; add that folder to your PATH if the script says it is missing.' },
    },
    signIn: 'yawble-agent login',
    update: "Yawble does not update Yawble Agent. To update it, run 'yawble-agent update' in your own terminal, or run its install command again.",
  },
};

/** The install steps to show: this computer's operating system only, or all three when it is not known (a cloud viewer). */
export function installSteps(cliId: string, platform: string | null | undefined): InstallStep[] {
  const g = cliGuides[cliId];
  if (!g) return [];
  if (platform === 'win32' || platform === 'linux' || platform === 'darwin') return [g.install[platform]];
  return [g.install.win32, g.install.linux, g.install.darwin];
}

/** The CLI's name without its maker ("Codex", "Claude Code"), as the core's DisplayName says it in "Your Codex settings". */
export const cliName = (id: string): string => cliLabel(id).replace(/\s*\([^)]*\)\s*$/, '');
