import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// Made-up answers for Grok (unified)'s sign-in (agents.detect, agents.signIn), shared by its card's and its Terminal
// banner's tests. Nothing is installed, run or signed in to.
type SignIn = NonNullable<DetectedCli['signIn']>;

export const COMMAND = "& 'C:\\Users\\alice\\.grok\\bin\\grok.exe' login";
export const NOTE = 'Grok is signed in with a Cursor account on this computer; signing in here may replace it.';
export const CURSOR_ONLY = 'You are signed in to Grok with a Cursor account. Yawble needs your Grok (xAI) account: press Sign in and choose Grok.';

/** Every reason the core gives, with a detail for it. Only the Cursor one is the core's exact sentence. */
export const REASONS: [NonNullable<SignIn['reason']>, string][] = [
  ['none', 'You are not signed in to Grok: press Sign in and choose Grok.'],
  ['cursor-only', CURSOR_ONLY],
  ['expired', 'Your Grok sign-in has expired: press Sign in and choose Grok.'],
  ['unreadable', 'Your Grok sign-in could not be read: press Sign in and choose Grok.'],
  ['refused', "The app's last Grok request was refused: press Sign in and choose Grok."],
];

const installed: DetectedCli = {
  cliId: 'grok-unified', found: true, launcherPath: '/usr/bin/grok', executablePath: '/opt/grok/grok', version: '2.0.9',
  installKind: 'native', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'install it', variant: 'unified', wrongAgent: null,
};

export const notSignedIn = (signIn: Partial<SignIn> = {}, cli: Partial<DetectedCli> = {}): DetectedCli => ({
  ...installed,
  signIn: { status: 'not-signed-in', detail: REASONS[0][1], reason: 'none', signInCommand: COMMAND, signInNote: null, ...signIn },
  ...cli,
});
export const signedIn = (): DetectedCli => notSignedIn({ status: 'signed-in', detail: 'Signed in on this computer.', reason: null, signInCommand: null });

/** An older core: the detail only, with none of the three fields. */
export const olderCore = (detail: string): DetectedCli => ({ ...installed, signIn: { status: 'not-signed-in', detail } });

/** Legacy Grok, even if a core sent it the unified agent's fields. */
export const legacy = (detail: string): DetectedCli => notSignedIn({ detail }, { cliId: 'grok', variant: 'legacy' });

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
