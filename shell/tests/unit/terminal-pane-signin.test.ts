// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TerminalPane from '../../src/renderer/src/components/TerminalPane.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { showChannelTerminal, terminalPane } from '../../src/renderer/src/terminalPane';
import { dateTime } from '../../src/renderer/src/time';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import { COMMAND, CURSOR_ONLY, legacy, NOTE, notSignedIn, offered, olderCore, REASONS, REFUSED, signedIn, signInApi } from './grok-signin-fixtures';

// Grok's Terminal pane says "Not signed in" (with the detail) while the Settings > Agents tile's sign-in
// status (agents.detect, DetectedCli.signIn) reads not signed in, and hides it when it reads signed in. A fake API only.
function fakeApi(detect: () => DetectedCli[] | Promise<DetectedCli[]>) {
  const calls: string[] = [];
  const api = {
    call: async (method: string) => {
      calls.push(method);
      if (method === 'agents.detect') return detect();
      throw new Error(`unexpected ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

const base: DetectedCli = {
  cliId: 'grok', found: true, launcherPath: '/usr/bin/grok', executablePath: '/opt/grok/grok', version: '1.0.0',
  installKind: 'native', readOnlyFolders: [], configFolders: [], problems: [], installHelp: 'install it',
};
const grok = (status: string, detail: string | null): DetectedCli => ({ ...base, signIn: { status, detail } });

const stubs = { global: { stubs: { TerminalScreen: true, TerminalApp: true, TerminalView: true } } };
enableAutoUnmount(afterEach);

beforeEach(() => { terminalPane.open = false; terminalPane.target = null; });
afterEach(() => { vi.useRealTimers(); });

describe('terminal pane: Grok not signed in', () => {
  it('shows the message and the detail when Grok is not signed in', async () => {
    const { api } = fakeApi(() => [grok('not-signed-in', 'No token in ~/.grok/auth.json.')]);
    showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    const line = w.get('[data-test=terminal-pane-signin]');
    expect(line.text()).toContain('Not signed in: run grok in your own terminal and sign in');
    expect(line.get('code').text()).toBe('grok');
    expect(w.get('[data-test=terminal-pane-signin-detail]').text()).toBe('No token in ~/.grok/auth.json.');
  });

  it('drops the heading and "then reopen this dialog" from the core\'s detail, keeping the full stop', async () => {
    const HEADING = 'Not signed in: run `grok` in your own terminal and sign in';
    const cases: [string, string][] = [
      [`${HEADING}. /home/alice/.grok/auth.json is missing; then reopen this dialog.`, '/home/alice/.grok/auth.json is missing.'],
      [`${HEADING}. auth.json holds no sign-in, then reopen this dialog.`, 'auth.json holds no sign-in.'],
      ["The app's last Grok request was refused.", "The app's last Grok request was refused."],
    ];
    for (const [detail, shown] of cases) {
      const { api } = fakeApi(() => [grok('not-signed-in', detail)]);
      showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
      const w = mount(TerminalPane, { props: { api }, ...stubs });
      await flushPromises();
      expect(w.get('[data-test=terminal-pane-signin-detail]').text()).toBe(shown);
      expect(w.get('[data-test=terminal-pane-signin]').text()).not.toMatch(/reopen this dialog/);
      w.unmount();
    }
  });

  it('shows no detail line when the detail is just the heading', async () => {
    for (const detail of ['Not signed in: run `grok` in your own terminal and sign in.', 'Not signed in: run `grok` in your own terminal and sign in']) {
      const { api } = fakeApi(() => [grok('not-signed-in', detail)]);
      showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
      const w = mount(TerminalPane, { props: { api }, ...stubs });
      await flushPromises();
      expect(w.get('[data-test=terminal-pane-signin]').text()).toContain('Not signed in: run grok in your own terminal and sign in');
      expect(w.find('[data-test=terminal-pane-signin-detail]').exists()).toBe(false);
      w.unmount();
    }
  });

  it('hides it when Grok is signed in', async () => {
    const { api } = fakeApi(() => [grok('signed-in', 'Signed in as you@example.com.')]);
    showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
  });

  it('goes away by itself once the status reads signed in', async () => {
    vi.useFakeTimers();
    let status = 'not-signed-in';
    const { api } = fakeApi(() => [grok(status, 'Not signed in.')]);
    showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(true);
    status = 'signed-in';
    await vi.advanceTimersByTimeAsync(5000);
    await flushPromises();
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
  });

  it('is never shown for another CLI, and asks nothing for it', async () => {
    const { api, calls } = fakeApi(() => [{ ...grok('not-signed-in', null), cliId: 'claude' }]);
    showChannelTerminal('agent-test:claude', 'Terminal · Claude Code · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
    expect(calls).not.toContain('agents.detect');
  });

  it('a failed detect shows nothing', async () => {
    const { api } = fakeApi(() => { throw new Error('unavailable'); });
    showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
  });
});

// Grok (unified): the banner is the core's own detail (SignInCatalog.GrokUnified), with no heading of the pane's.
describe('terminal pane: Grok (unified) not signed in', () => {
  const UNIFIED_HEADING = 'Not signed in: sign in with `grok login` in your own terminal and choose your xAI/Grok account';
  const UNIFIED_FIX = 'Not signed in: sign in with grok login in your own terminal and choose your xAI/Grok account';
  const LEGACY_FIX = 'Not signed in: run grok in your own terminal and sign in';
  const USES = 'Yawble uses the xAI/Grok session in auth.json (a Cursor sign-in alone is not used).';
  const unified = (status: string, detail: string | null): DetectedCli => ({ ...base, cliId: 'grok-unified', signIn: { status, detail } });
  const TITLE = 'Terminal · Grok (unified) · global policy';

  async function open(channel: string, clis: DetectedCli[]) {
    const { api, calls } = fakeApi(() => clis);
    showChannelTerminal(channel, TITLE);
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    return { w, calls };
  }
  const detailOf = (w: Awaited<ReturnType<typeof open>>['w']) =>
    w.find('[data-test=terminal-pane-signin-detail]').exists() ? w.get('[data-test=terminal-pane-signin-detail]').text() : null;

  it('an older core: its whole detail once, with `grok login` as code, and no button, on the computer or remote', async () => {
    for (const remote of [false, true]) {
      const { api } = signInApi({ 'agents.detect': () => [olderCore(`${UNIFIED_HEADING}. ${USES} /home/alice/.grok/auth.json is missing; then reopen this dialog.`)] }, remote);
      showChannelTerminal('agent-test:grok-unified', TITLE);
      const w = mount(TerminalPane, { props: { api }, ...stubs });
      await flushPromises();
      const line = w.get('[data-test=terminal-pane-signin]');
      expect(line.text()).toBe(`${UNIFIED_FIX}. ${USES} /home/alice/.grok/auth.json is missing.`);
      expect(line.find('b').exists()).toBe(false);
      expect(line.findAll('code').map((c) => c.text())).toEqual(['grok login']);
      expect(line.find('[data-test=cli-signin-action]').exists()).toBe(false);
      w.unmount();
    }
  });

  it('says it is not signed in when the core gives no detail', async () => {
    const { w } = await open('agent-test:grok-unified', [unified('not-signed-in', null)]);
    expect(w.get('[data-test=terminal-pane-signin]').text()).toBe('Not signed in.');
  });

  it('writes the refusal instant into the sentence, formatted by time.ts in the viewer\'s zone', async () => {
    const refusedAt = '2026-11-22T15:00:00Z';
    const detail = "Not signed in: run `grok` in your own terminal and sign in. The app's last Grok request was refused: xAI refused it.";
    const cli: DetectedCli = { ...base, signIn: { status: 'not-signed-in', detail, refusedAt } };
    const { w } = await open('agent-test:grok', [cli]);
    expect(detailOf(w)).toBe(`The app's last Grok request (${dateTime(refusedAt)}) was refused: xAI refused it.`);
    expect(dateTime(refusedAt)).not.toBe('');
  });

  it('leaves the sentence as the core sent it when there is no instant', async () => {
    const detail = "Not signed in: run `grok` in your own terminal and sign in. The app's last Grok request was refused: xAI refused it.";
    const { w } = await open('agent-test:grok', [{ ...base, signIn: { status: 'not-signed-in', detail, refusedAt: null } }]);
    expect(detailOf(w)).toBe("The app's last Grok request was refused: xAI refused it.");
  });

  it('legacy grok keeps its heading and has no Sign in, whatever the core sends with it', async () => {
    const { w } = await open('agent-test:grok', [legacy('Not signed in: run `grok` in your own terminal and sign in. auth.json is missing')]);
    expect(w.get('[data-test=terminal-pane-signin] b').text()).toBe(LEGACY_FIX);
    expect(w.get('[data-test=terminal-pane-signin] code').text()).toBe('grok');
    expect(detailOf(w)).toBe('auth.json is missing.');
    expect(w.find('[data-test=cli-signin-action]').exists()).toBe(false);
  });

  it('reads the grok-unified entry, not legacy grok\'s', async () => {
    const both = [grok('not-signed-in', 'legacy'), unified('signed-in', 'Signed in on this computer.')];
    const { w } = await open('agent-test:grok-unified', both);
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
    w.unmount();
    const flipped = [grok('signed-in', 'ok'), unified('not-signed-in', `${UNIFIED_HEADING}. x`)];
    const again = await open('agent-test:grok-unified', flipped);
    expect(detailOf(again.w)).toBe(`${UNIFIED_FIX}. x.`);
  });

  it('hides it when Grok (unified) is signed in, or not found', async () => {
    for (const cli of [unified('signed-in', 'Signed in on this computer.'), { ...unified('not-signed-in', 'x'), found: false }]) {
      const { w } = await open('agent-test:grok-unified', [cli]);
      expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
      w.unmount();
    }
  });

  it('is never shown for another CLI whose id only looks like it', async () => {
    for (const id of ['grok-unified-x', 'GROK-UNIFIED', 'codex']) {
      const { w, calls } = await open(`agent-test:${id}`, [{ ...unified('not-signed-in', 'x'), cliId: id }]);
      expect(w.find('[data-test=terminal-pane-signin]').exists(), id).toBe(false);
      expect(calls, id).not.toContain('agents.detect');
      w.unmount();
    }
  });
});

describe('terminal pane: Sign in to Grok (unified)', () => {
  const OPENED = 'A terminal opened to sign in. This message goes away by itself.';
  const opened = () => ({ opened: true, command: COMMAND });
  async function open(detect: () => DetectedCli[], signIn: () => unknown = opened, remote = false) {
    const f = signInApi({ 'agents.detect': detect, 'agents.signIn': signIn }, remote);
    showChannelTerminal('agent-test:grok-unified', 'Terminal · Grok (unified) · global policy');
    const w = mount(TerminalPane, { props: { api: f.api }, ...stubs });
    await flushPromises();
    const press = async () => { await w.get('[data-test=cli-signin-btn]').trigger('click'); await flushPromises(); };
    const detail = () => w.get('[data-test=terminal-pane-signin-detail]').text();
    const text = (id: string) => (w.find(`[data-test=${id}]`).exists() ? w.get(`[data-test=${id}]`).text() : null);
    return { ...f, w, press, detail, text };
  }

  // The app's sign-in cannot help (no command): a note the core may still send is not shown either.
  it.each(REASONS)('%s with no command: the core\'s whole detail and nothing beside it, in the window and in a remote view', async (reason, detail) => {
    for (const [remote, access] of [[false, 'full'], [true, 'full'], [true, 'read']] as const) {
      applyRemoteAccess(access);
      try {
        const { w, text } = await open(() => [notSignedIn({ reason, detail, signInNote: NOTE })], opened, remote);
        expect(text('terminal-pane-signin')).toBe(detail); // the whole banner
        expect(w.find('[data-test=cli-signin-action]').exists()).toBe(false);
        w.unmount();
      } finally { applyRemoteAccess('full'); }
    }
  });

  it('signed in with a Cursor sign-in beside the Grok one: no banner and no button', async () => {
    for (const signInCommand of [null, COMMAND]) {
      const { w, text } = await open(() => [signedIn({ signInNote: NOTE, signInCommand })]);
      expect(text('terminal-pane-signin')).toBeNull();
      expect(w.find('[data-test=cli-signin-action]').exists()).toBe(false);
      w.unmount();
    }
  });

  it.each(REASONS)('%s with a command: the core\'s sentence, no heading of its own, and Sign in', async (reason, detail) => {
    const { w, detail: shown, text } = await open(() => [offered({ reason, detail })]);
    expect(shown()).toBe(detail);
    expect(w.get('[data-test=terminal-pane-signin]').find('b').exists()).toBe(false);
    expect(text('cli-signin-btn')).toBe('Sign in');
    expect(text('cli-signin-note')).toBeNull();
    expect(text('cli-signin-remote')).toBeNull();
  });

  it('writes a refusal\'s instant into the core\'s sentence', async () => {
    const refusedAt = '2026-11-22T15:00:00Z';
    const { detail } = await open(() => [notSignedIn({ reason: 'refused', detail: REFUSED, refusedAt })]);
    expect(detail()).toBe(REFUSED.replace('request was', `request (${dateTime(refusedAt)}) was`));
  });

  it('shows the note before the button is pressed', async () => {
    const { text, count } = await open(() => [offered({ signInNote: NOTE })]);
    expect(text('cli-signin-note')).toBe(NOTE);
    expect(text('cli-signin-btn')).toBe('Sign in');
    expect(count('agents.signIn')).toBe(0);
  });

  it('opens one terminal, busy meanwhile, says so, and goes away once signed in', async () => {
    vi.useFakeTimers();
    let answer!: (v: unknown) => void;
    let now = offered();
    const { w, press, text, calls } = await open(() => [now], () => new Promise((r) => { answer = r; }));
    await press();
    expect(text('cli-signin-btn')).toBe('Opening…');
    expect(w.get('[data-test=cli-signin-btn]').attributes('disabled')).toBeDefined();
    expect(text('terminal-pane-signin-opened')).toBeNull();
    await press();
    answer(opened());
    await flushPromises();
    expect(calls.filter((c) => c.method === 'agents.signIn').map((c) => c.params)).toEqual([{ cli: 'grok-unified' }]);
    expect(text('cli-signin-btn')).toBe('Sign in');
    expect(text('terminal-pane-signin-opened')).toBe(OPENED);
    now = signedIn();
    await vi.advanceTimersByTimeAsync(5000);
    await flushPromises();
    expect(text('terminal-pane-signin')).toBeNull();
  });

  it('shows the Cursor sentence by itself when that is the account chosen', async () => {
    vi.useFakeTimers();
    let now = offered();
    const { press, detail, text } = await open(() => [now]);
    await press();
    await vi.advanceTimersByTimeAsync(5000);
    expect(text('terminal-pane-signin-opened')).toBe(OPENED); // still signing in
    now = offered({ reason: 'cursor-only', detail: CURSOR_ONLY });
    await vi.advanceTimersByTimeAsync(5000);
    await flushPromises();
    expect(detail()).toBe(CURSOR_ONLY);
    expect(text('terminal-pane-signin-opened')).toBeNull();
    expect(text('cli-signin-btn')).toBe('Sign in');
    // Pressed again from there: the note about the terminal stays while the account is still the Cursor one.
    await press();
    await vi.advanceTimersByTimeAsync(5000);
    await flushPromises();
    expect(text('terminal-pane-signin-opened')).toBe(OPENED);
  });

  it('shows a refusal as it is, and a new press clears it', async () => {
    const refusal = `No terminal could be opened. Run this yourself: ${COMMAND}`;
    let refuse = true;
    const { press, text } = await open(() => [offered()], () => { if (refuse) throw new Error(refusal); return opened(); });
    await press();
    expect(text('terminal-pane-signin-error')).toBe(refusal);
    expect(text('terminal-pane-signin-opened')).toBeNull();
    refuse = false;
    await press();
    expect(text('terminal-pane-signin-error')).toBeNull();
    expect(text('terminal-pane-signin-opened')).toBe(OPENED);
  });

  it.each(['full', 'read'] as const)('a remote view with %s access has the command to run on the computer, and no button', async (access) => {
    applyRemoteAccess(access);
    try {
      const { w, detail, text } = await open(() => [offered({ reason: 'cursor-only', detail: CURSOR_ONLY, signInNote: NOTE })], opened, true);
      expect(detail()).toBe(CURSOR_ONLY);
      expect(text('cli-signin-btn')).toBeNull();
      expect(text('cli-signin-remote')).toBe(`The Sign in button is only in the app on the computer. On the computer, run: ${COMMAND}`);
      expect(w.get('code[data-test=cli-signin-command]').text()).toBe(COMMAND);
      expect(text('cli-signin-note')).toBe(NOTE);
    } finally { applyRemoteAccess('full'); }
  });
});

// The detail strings the core sends (SignInCatalog.Grok / GrokRefused in core/src/Yawble.Core/Agents/CliSignIn.cs) begin
// with the heading's own words: the pane shows the fix text once and the rest of the detail as the reason.
describe('Grok banner with the core\'s own detail', () => {
  const FIX = 'Not signed in: run grok in your own terminal and sign in';
  const CORE_DETAILS = [
    'Not signed in: run `grok` in your own terminal and sign in. /home/alice/.grok/auth.json holds no sign-in (grok clears it when xAI refuses to renew it); then reopen this dialog.',
    'Not signed in: run `grok` in your own terminal and sign in. /home/alice/.grok/auth.json is missing; then reopen this dialog.',
    "Not signed in: run `grok` in your own terminal and sign in. The app's last Grok request was refused: the Grok sign-in on this computer was refused by xAI.",
    "Not signed in: run `grok` in your own terminal and sign in. The app's last Grok request was refused: the Grok sign-in on this computer was refused or has expired: run 'grok' in your own terminal to renew it.",
  ];
  const REASONS = [
    '/home/alice/.grok/auth.json holds no sign-in (grok clears it when xAI refuses to renew it).',
    '/home/alice/.grok/auth.json is missing.',
    "The app's last Grok request was refused: the Grok sign-in on this computer was refused by xAI.",
    "The app's last Grok request was refused: the Grok sign-in on this computer was refused or has expired: run 'grok' in your own terminal to renew it.",
  ];
  let lastDetail: string | null = null;
  async function banner(detail: string) {
    const { api } = fakeApi(() => [grok('not-signed-in', detail)]);
    showChannelTerminal('agent-test:grok', 'Terminal · Grok Build (xAI) · global policy');
    const w = mount(TerminalPane, { props: { api }, ...stubs });
    await flushPromises();
    lastDetail = w.find('[data-test=terminal-pane-signin-detail]').exists() ? w.get('[data-test=terminal-pane-signin-detail]').text() : null;
    return w.get('[data-test=terminal-pane-signin]').text().replace(/`/g, '');
  }

  it('shows the banner for each detail', async () => {
    for (const d of CORE_DETAILS) expect(await banner(d)).toContain(FIX);
  });

  it('shows the fix text once', async () => {
    for (const d of CORE_DETAILS) expect((await banner(d)).split(FIX).length - 1).toBe(1);
  });

  it('shows the reason as the detail line, without "reopen this dialog"', async () => {
    for (const [i, d] of CORE_DETAILS.entries()) {
      const text = await banner(d);
      expect(text).toContain(REASONS[i]);
      expect(text).not.toMatch(/reopen this dialog/i);
      expect(lastDetail).toBe(REASONS[i]);
    }
  });
});
