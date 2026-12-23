import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Made-up answers for Grok (unified)'s sign-in (agents.detect, agents.signIn), shared by its card's and its Terminal
// banner's tests. Nothing is installed, run or signed in to.
type SignIn = NonNullable<DetectedCli['signIn']>;

export const COMMAND = "& 'C:\\Users\\alice\\.grok\\bin\\grok.exe' login";
export const NOTE = 'Grok is signed in with a Cursor account on this computer; signing in here may replace it.';

/** The core's sentences about the two Grok builds (core: Policy/AgentClis.cs, Agents/GrokDetector.cs). */
export const NOT_OFFERED = 'Yawble does not offer Grok 2.x yet. Switch to Grok Build (xAI), which uses Grok 1.0.x.';
export const ONLY_1X = `grok 1.0.100 is installed, and Grok (unified) needs Grok 2.x. ${NOT_OFFERED}`; // macOS and Linux; Windows: NOT_OFFERED
export const only2x = (command: string) =>
  `Grok Build (xAI) needs Grok 1.0.x, but only Grok 2.x is installed on this computer (grok 2.0.9). To install Grok 1.0.x, run in a terminal: ${command}`;
export const INSTALL_WINDOWS = 'irm https://x.ai/cli/install.ps1 | iex';
export const INSTALL_POSIX = 'curl -fsSL https://x.ai/cli/install.sh | bash';

const CANNOT_HELP = 'Signing in to Grok 2.x can save a Cursor sign-in, which Yawble cannot use yet.';
export const CURSOR_ONLY = 'You are signed in to Grok. Yawble cannot use this kind of sign-in yet.';
export const REFUSED = `The app's last Grok request was refused: xAI refused it. ${CANNOT_HELP}`;

/** Every reason the core gives, with the core's words for it while the app's sign-in cannot help (core: Agents/GrokSignIn.cs). */
export const REASONS: [NonNullable<SignIn['reason']>, string][] = [
  ['none', `You are not signed in to Grok. ${CANNOT_HELP}`],
  ['cursor-only', CURSOR_ONLY],
  ['expired', `Your Grok (xAI) sign-in has expired and cannot be renewed. ${CANNOT_HELP}`],
  ['unreadable', `Grok's sign-in file is empty or is not a sign-in grok can read. ${CANNOT_HELP}`],
  ['refused', REFUSED],
];

const installed: DetectedCli = {
  cliId: 'grok-unified', found: true, launcherPath: '/usr/bin/grok', executablePath: '/opt/grok/grok', version: '2.0.9',
  installKind: 'native', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'install it', variant: 'unified', wrongAgent: null,
};

/** Not signed in, and the app's sign-in cannot help: the core names no command. */
export const notSignedIn = (signIn: Partial<SignIn> = {}, cli: Partial<DetectedCli> = {}): DetectedCli => ({
  ...installed,
  signIn: { status: 'not-signed-in', detail: REASONS[0][1], reason: 'none', signInCommand: null, signInNote: null, ...signIn },
  ...cli,
});

/** Not signed in, from a core that names the command of a sign-in the app can start. */
export const offered = (signIn: Partial<SignIn> = {}, cli: Partial<DetectedCli> = {}): DetectedCli => notSignedIn({ signInCommand: COMMAND, ...signIn }, cli);

export const signedIn = (signIn: Partial<SignIn> = {}): DetectedCli =>
  notSignedIn({ status: 'signed-in', detail: 'Signed in on this computer.', reason: null, ...signIn });

/** An older core: the detail only, with none of the three fields. */
export const olderCore = (detail: string): DetectedCli => ({ ...installed, signIn: { status: 'not-signed-in', detail } });

/** Legacy Grok, even if a core sent it the unified agent's fields. */
export const legacy = (detail: string): DetectedCli => offered({ detail }, { cliId: 'grok', variant: 'legacy' });

/** A scripted core: what each method answers. `remote`: a cloud viewer. */
export function signInApi(answers: Record<string, (params: any) => unknown>, remote = false) {
  const calls: { method: string; params: unknown }[] = [];
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params);
    },
    onEvent: () => () => {},
    ...(remote ? { remote: true } : {}),
  } as unknown as YawbleApi;
  const count = (method: string) => calls.filter((c) => c.method === method).length;
  return { api, calls, count };
}
