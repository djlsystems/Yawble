// @vitest-environment happy-dom
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import TerminalPane from '../../src/renderer/src/components/TerminalPane.vue';
import type { DetectedCli } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { showChannelTerminal, terminalPane } from '../../src/renderer/src/terminalPane';
import { dateTime } from '../../src/renderer/src/time';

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

// Grok (unified): the core's detail (SignInCatalog.GrokUnified) starts with its own heading, which the banner shows; a
// refused gateway request (GrokRefused) still starts with the legacy heading. Either is dropped from the detail line.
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

  it('shows the unified heading, with `grok login` as code, and the reason under it', async () => {
    const { w, calls } = await open('agent-test:grok-unified',
      [unified('not-signed-in', `${UNIFIED_HEADING}. ${USES} /home/alice/.grok/auth.json is missing; then reopen this dialog.`)]);
    expect(calls).toContain('agents.detect');
    const line = w.get('[data-test=terminal-pane-signin]');
    expect(line.get('b').text()).toBe(UNIFIED_FIX);
    expect(line.get('code').text()).toBe('grok login');
    expect(line.text()).not.toContain(LEGACY_FIX);
    expect(detailOf(w)).toBe(`${USES} /home/alice/.grok/auth.json is missing.`);
    expect(line.text().split(UNIFIED_FIX).length - 1).toBe(1);
  });

  it('drops the unified heading from the detail in any letter case, with or without backticks and the full stop', async () => {
    const reason = '/home/alice/.grok/auth.json is empty or not a sign-in grok can read';
    const plain = UNIFIED_HEADING.replace(/`/g, '');
    const headings = [UNIFIED_HEADING, plain, UNIFIED_HEADING.toUpperCase(), plain.toLowerCase(), `  ${UNIFIED_HEADING}`];
    for (const h of headings) {
      for (const sep of ['. ', '.', ' ']) {
        const { w } = await open('agent-test:grok-unified', [unified('not-signed-in', `${h}${sep}${reason}; then reopen this dialog.`)]);
        expect(detailOf(w), `${h}${sep}`).toBe(`${reason}.`);
        w.unmount();
      }
    }
  });

  it('shows no detail line when the detail is just the unified heading', async () => {
    for (const d of [UNIFIED_HEADING, `${UNIFIED_HEADING}.`, `${UNIFIED_HEADING.toLowerCase()}.`, UNIFIED_HEADING.replace(/`/g, '')]) {
      const { w } = await open('agent-test:grok-unified', [unified('not-signed-in', d)]);
      expect(w.get('[data-test=terminal-pane-signin] b').text()).toBe(UNIFIED_FIX);
      expect(detailOf(w), d).toBeNull();
      w.unmount();
    }
  });

  it('a refused request on grok-unified (legacy wording) keeps the unified heading and shows only the reason', async () => {
    const refused = "The app's last Grok request was refused: the Grok sign-in on this computer was refused by xAI.";
    const { w } = await open('agent-test:grok-unified', [unified('not-signed-in', `Not signed in: run \`grok\` in your own terminal and sign in. ${refused}`)]);
    expect(w.get('[data-test=terminal-pane-signin] b').text()).toBe(UNIFIED_FIX);
    expect(detailOf(w)).toBe(refused);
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

  it('legacy grok keeps the legacy heading, and drops the unified wording from its detail too', async () => {
    const { w } = await open('agent-test:grok', [grok('not-signed-in', `${UNIFIED_HEADING}. auth.json is missing`)]);
    expect(w.get('[data-test=terminal-pane-signin] b').text()).toBe(LEGACY_FIX);
    expect(w.get('[data-test=terminal-pane-signin] code').text()).toBe('grok');
    expect(detailOf(w)).toBe('auth.json is missing.');
  });

  it('reads the grok-unified entry, not legacy grok\'s', async () => {
    const both = [grok('not-signed-in', 'legacy'), unified('signed-in', 'Signed in on this computer.')];
    const { w } = await open('agent-test:grok-unified', both);
    expect(w.find('[data-test=terminal-pane-signin]').exists()).toBe(false);
    w.unmount();
    const flipped = [grok('signed-in', 'ok'), unified('not-signed-in', `${UNIFIED_HEADING}. x`)];
    const again = await open('agent-test:grok-unified', flipped);
    expect(again.w.get('[data-test=terminal-pane-signin] b').text()).toBe(UNIFIED_FIX);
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
