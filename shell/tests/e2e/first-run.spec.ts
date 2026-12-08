import { _electron as electron, expect, test, type ElectronApplication, type Page } from '@playwright/test';
import { closeApp } from './close-app';
import { companionHome, removeCompanionHomes } from './companion-home';
import { chmodSync, copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import os from 'node:os';
import path from 'node:path';

// The first-run journey: with no config files, a person opens Settings > Agents and sees the agent CLIs found on this
// computer, with their versions and sign-in state; signs in to Grok in their own terminal and sees the app pick it
// up; runs Claude Code's Test; creates two teams (one mixing Claude Code and Grok); changes one agent's policy and
// sees its effective policy; sets the global run limit; gives the Manager work and watches a member's terminal live,
// leaves it and comes back to the replay from the start of the run; stops the member and types into an interactive
// session in its terminal window.
//
// Nothing real is read or used. The CLIs the app detects (first on PATH) are STUB claude and grok scripts in a temp
// folder: each answers --version, and the stub `grok login` writes a made-up session. HOME is a scratch folder in the
// test's install folder, holding a made-up Claude Code sign-in file, so the sign-in checks never see the person's own.
// Runs use the core's fake-pty runner (YAWBLE_RUNNER=fake-pty), and the credential service keeps anything it stores
// in its owner-only file in the test's own data folder (YAWBLE_CREDENTIAL_STORE=file). Every credential is a made-up
// string.
const shellDir = path.resolve(__dirname, '..', '..');
const shots = process.env.YAWBLE_E2E_SHOTS ?? path.join(shellDir, 'test-results', 'first-run');

// Windows are created hidden and shown on 'ready-to-show'. Under Xvfb (no window manager) the DOM can be asserted
// before the window is painted, and Page.captureScreenshot then fails with "Unable to capture screenshot" (as in
// window.spec.ts). Retry for a few paint intervals; still fails if none succeeds.
async function shot(page: Page, name: string) {
  await expect(async () => {
    await page.screenshot({ path: path.join(shots, `${name}.png`), timeout: 5_000 });
  }).toPass({ intervals: [250, 500, 1_000], timeout: 15_000 });
}

/** Waits for a save's confirmation; if the dialog shows its error line instead, fails with that text. */
async function expectSaved(page: Page, okSel: string, errSel: string, text?: string) {
  const ok = page.locator(okSel);
  const err = page.locator(errSel);
  await expect(ok.or(err)).toBeVisible({ timeout: 15_000 });
  if (await err.isVisible()) throw new Error(`save refused: ${await err.textContent()}`);
  if (text) await expect(ok).toContainText(text);
}

/**
 * A folder of stub claude and grok "installed on the host" (put first on PATH, where the detector looks first). They are
 * Node.js scripts, which the detector follows to Node.js and asks for their version as it does a CLI installed with npm.
 */
function stubClis(root: string): string {
  const stubs: Record<string, string> = {
    claude: [
      '#!/usr/bin/env node',
      "if (process.argv.includes('--version')) { console.log('2.1.30 (Claude Code)'); process.exit(0); }",
      "console.error('stub claude (e2e): answers --version only'); process.exit(2);",
    ].join('\n'),
    grok: [
      '#!/usr/bin/env node',
      "const fs = require('node:fs'); const path = require('node:path');",
      "if (process.argv.includes('--version')) { console.log('grok 0.1.200 (stub e2e)'); process.exit(0); }",
      "if (process.argv[2] === 'login') {",
      "  const dir = process.env.GROK_HOME || path.join(process.env.HOME, '.grok');",
      "  fs.mkdirSync(dir, { recursive: true });",
      "  const expires = Math.floor(Date.now() / 1000) + 21600;",
      "  fs.writeFileSync(path.join(dir, 'auth.json'), JSON.stringify({ 'https://auth.x.ai::00000000-0000-0000-0000-000000000000': { access_token: 'fake-grok-session-e2e-0001', refresh_token: 'fake-refresh-e2e', auth_mode: 'oauth', expires_at: expires } }));",
      "  console.log('Signed in to Grok.'); process.exit(0);",
      "}",
      "console.error('stub grok (e2e): answers --version and login only'); process.exit(2);",
    ].join('\n'),
  };
  const dir = path.join(root, 'host-clis');
  for (const [cli, body] of Object.entries(stubs)) {
    const file = path.join(dir, cli);
    mkdirSync(path.dirname(file), { recursive: true });
    writeFileSync(file, body + '\n');
    chmodSync(file, 0o755);
  }
  return dir;
}

/**
 * Opt-in (YAWBLE_E2E_GUARDCHECK_DIR = the yawble-guardcheck build output, e.g. bridge/src/Yawble.GuardCheck/bin/Debug/
 * net10.0): installs the probe into the e2e's install folder as a dotnet wrapper, so the window's guardrail check
 * runs for real in the sandbox. Only where the sandbox's proxy mode works (Linux with bwrap, slirp4netns and /dev/net/tun).
 */
function installProbe(root: string): boolean {
  const from = process.env.YAWBLE_E2E_GUARDCHECK_DIR;
  if (!from || process.platform === 'win32') return false;
  const bin = path.join(root, 'bin');
  const dir = path.join(bin, 'yawble-guardcheck.d');
  mkdirSync(dir, { recursive: true });
  for (const f of readdirSync(from)) copyFileSync(path.join(from, f), path.join(dir, f));
  const dotnet = existsSync('/usr/bin/dotnet') ? '/usr/bin/dotnet' : 'dotnet';
  writeFileSync(path.join(bin, 'yawble-guardcheck'), `#!/bin/sh\nexec ${dotnet} "$(dirname "$0")/yawble-guardcheck.d/yawble-guardcheck.dll" "$@"\n`);
  chmodSync(path.join(bin, 'yawble-guardcheck'), 0o755);
  mkdirSync(path.join(root, 'roles'), { recursive: true });
  mkdirSync(path.join(root, 'home'), { recursive: true });
  return true;
}

/** A member's action from its pane's ☰ menu. */
async function memberAction(main: Page, agent: string, action: string) {
  await main.locator(`[data-test=agent-${agent}] [data-test=member-more]`).click();
  await main.locator(`[data-test=agent-${agent}] [data-test=member-more-menu] [data-test=${action}]`).click();
}

/** The agent's terminal in its pane on the team page: its Terminal tab (read only, never interactive). */
async function terminalFor(_app: ElectronApplication, main: Page, agent: string) {
  await main.locator(`[data-test=agent-${agent}] [data-test=member-view-terminal]`).click();
  const term = main.locator(`[data-test=agent-${agent}]`);
  await term.locator('[data-test=member-terminal]').waitFor();
  return term;
}

test('first run: Settings > Agents, two teams, one agent\'s policy, a live terminal and its replay', async () => {
  test.skip(process.platform === 'win32', 'the stub claude and grok are scripts started by their #! line');
  test.setTimeout(180_000);
  mkdirSync(shots, { recursive: true });
  const root = mkdtempSync(path.join(os.tmpdir(), 'yawble-e2e5-'));
  const dataDir = path.join(root, 'data');
  // The install folder (bin/, roles/) is outside the app data root, as a real install is: the policy screens dry-run
  // the request the launcher would compile, and the compiler refuses grants inside the app data root.
  const install = mkdtempSync(path.join(os.tmpdir(), 'yawble-e2e5-install-'));
  const clis = stubClis(install);
  const realCheck = installProbe(install);
  // The scratch HOME: Claude Code's sign-in file holds a made-up session; Grok has none until its stub login writes one.
  const home = path.join(install, 'home');
  mkdirSync(path.join(home, '.claude'), { recursive: true });
  writeFileSync(path.join(home, '.claude', '.credentials.json'), JSON.stringify({ claudeAiOauth: { accessToken: 'fake-claude-session-e2e-0001' } }));
  const extra = process.env.YAWBLE_E2E_NO_SANDBOX === '1' ? ['--no-sandbox'] : [];
  // Variables that would point a CLI's sign-in or the app's config outside the scratch HOME are left out.
  const inherited = Object.fromEntries(Object.entries(process.env).filter(([k]) =>
    !['CLAUDE_CONFIG_DIR', 'GROK_HOME', 'CODEX_HOME', 'XDG_CONFIG_HOME', 'XDG_DATA_HOME'].includes(k)));
  const app = await electron.launch({
    args: [...extra, `--user-data-dir=${path.join(path.dirname(dataDir), 'userdata')}`, shellDir],
    env: { ...inherited, ...companionHome(), YAWBLE_DATA_DIR: dataDir, YAWBLE_INSTALL_DIR: install, PATH: `${clis}${path.delimiter}${process.env.PATH}`, YAWBLE_RUNNER: 'fake-pty', YAWBLE_CREDENTIAL_STORE: 'file', YAWBLE_FAKE_RUN_TICKS: '0',
      HOME: home } as Record<string, string>,
  });
  try {
    const main = await app.firstWindow();
    main.on('dialog', (d) => void d.accept());
    await main.setViewportSize({ width: 1200, height: 800 });
    await expect(main.locator('[data-test=slots]')).toHaveText('Run slots: 0 / 4 in use · 0 queued', { timeout: 60_000 });
    await main.locator('[data-test=nav-teams]').click();
    await expect(main.locator('[data-test=no-teams]')).toBeVisible();
    await shot(main, '01-first-start');

    // ---- Settings > Agents: both stubs are found with the version they print. Claude Code is signed in (its sign-in
    // file is in the scratch HOME); Grok is not, and its tile and its terminal say how to sign in.
    await main.locator('[data-test=settings-gear]').click();
    await main.locator('[data-test=open-agents]').click();
    const claudeTile = main.locator('[data-test=agent-cli-claude]');
    const grokTile = main.locator('[data-test=agent-cli-grok]');
    await expect(claudeTile.locator('[data-test=cli-found]')).toHaveText('Found', { timeout: 30_000 });
    await expect(claudeTile.locator('[data-test=cli-path]')).toHaveText(path.join(clis, 'claude'));
    await expect(claudeTile.locator('[data-test=cli-version]')).toHaveText('2.1.30');
    await expect(claudeTile.locator('[data-test=cli-signin]')).toHaveAttribute('data-status', 'signed-in');
    await expect(claudeTile.locator('[data-test=cli-signin]')).toContainText(path.join(home, '.claude', '.credentials.json'));
    await expect(claudeTile.locator('[data-test=cli-problems]')).toHaveCount(0);
    await expect(grokTile.locator('[data-test=cli-found]')).toHaveText('Found');
    await expect(grokTile.locator('[data-test=cli-path]')).toHaveText(path.join(clis, 'grok'));
    await expect(grokTile.locator('[data-test=cli-version]')).toHaveText('0.1.200');
    await expect(grokTile.locator('[data-test=cli-signin]')).toHaveAttribute('data-status', 'not-signed-in');
    await expect(grokTile.locator('[data-test=cli-signin]')).toContainText(`${path.join(home, '.grok', 'auth.json')} is missing`);
    await expect(grokTile.locator('[data-test=cli-problems]')).toHaveCount(0);
    await shot(main, '02-agents-detected');

    // Grok's Terminal opens in the terminal pane, which says Grok is not signed in.
    await grokTile.locator('[data-test=terminal-grok]').click();
    const pane = main.locator('[data-test=terminal-pane]');
    await expect(pane.locator('[data-test=terminal-pane-title]')).toHaveText('Terminal · Grok Build (xAI) · global policy');
    await expect(pane.locator('[data-test=terminal-pane-signin]')).toContainText('Not signed in: run grok in your own terminal and sign in');
    await shot(main, '03-grok-terminal-not-signed-in');

    // The person signs in to Grok in their own terminal (the stub grok writes a made-up session into the scratch HOME):
    // the pane's notice goes away by itself, and Detect again shows the tile signed in.
    execFileSync(path.join(clis, 'grok'), ['login'], { env: { PATH: process.env.PATH ?? '', HOME: home } });
    await expect(pane.locator('[data-test=terminal-pane-signin]')).toHaveCount(0, { timeout: 15_000 });
    await main.locator('[data-test=terminal-pane-close]').click();
    await main.locator('[data-test=agents-redetect]').click();
    await expect(grokTile.locator('[data-test=cli-signin]')).toHaveAttribute('data-status', 'signed-in', { timeout: 30_000 });
    await expect(grokTile.locator('[data-test=cli-signin]')).toContainText(path.join(home, '.grok', 'auth.json'));

    // Claude Code's Test: the pane shows the exact command line and the run starting in the sandbox with the detected
    // version. By default the install folder holds none of the launcher's folders (bin/, roles/), so the sandbox
    // refuses to start it and says which are missing. With the opt-in probe installed (see installProbe) they exist,
    // and the session starts in the sandbox and ends (the stub answers nothing but --version).
    await claudeTile.locator('[data-test=test-claude]').click();
    await expect(pane.locator('[data-test=terminal-pane-title]')).toHaveText('Test · Claude Code · global policy');
    await expect(pane).toContainText(`${path.join(clis, 'claude')} --strict-mcp-config`);
    await expect(pane).toContainText(`claude test: starting ${path.join(clis, 'claude')} 2.1.30 in the sandbox (global policy)`);
    if (!realCheck) {
      await expect(pane).toContainText('the session did not start', { timeout: 30_000 });
      await expect(pane).toContainText(`granted path(s) missing on the host`);
      await expect(pane).toContainText(path.join(install, 'bin'));
    } else {
      await expect(pane).toContainText('interactive session in the sandbox', { timeout: 60_000 });
      await expect(pane).toContainText('sandbox ended', { timeout: 60_000 });
    }
    await shot(main, '04-claude-test');
    await main.locator('[data-test=terminal-pane-close]').click();
    await expect(main.locator('[data-test=terminal-pane-title]')).toHaveCount(0);
    // No made-up sign-in value is ever shown.
    await expect(main.locator('body')).not.toContainText('fake-claude-session-e2e-0001');
    await expect(main.locator('body')).not.toContainText('fake-grok-session-e2e-0001');
    await main.locator('[data-test=nav-teams]').click();

    // ---- Two teams: one all Claude Code, one mixed. A member's name is its job and a first name; the app keeps it as
    // one word ("Developer Ben" is DeveloperBen).
    await main.locator('[data-test=new-team]').first().click();
    await main.locator('[data-test=team-name]').fill('docs-site');
    // The Repositories list checks each folder first: an empty one is made the team's repository.
    mkdirSync(path.join(root, 'repos', 'docs-site'), { recursive: true });
    await main.locator('[data-test=team-repo]').fill(path.join(root, 'repos', 'docs-site'));
    await main.locator('[data-test=add-member-row]').click();
    await main.locator('[data-test=member-name-0]').fill('Writer Cleo');
    await main.locator('[data-test=create-team]').click();
    await expect(main.locator('[data-test=team-title]')).toHaveText(/^Team docs-site.* · 2 agents · /);

    await main.locator('[data-test=new-team]').first().click();
    await main.locator('[data-test=team-name]').fill('payments');
    // The Repositories list checks each folder first: an empty one is made the team's repository.
    mkdirSync(path.join(root, 'repos', 'payments'), { recursive: true });
    await main.locator('[data-test=team-repo]').fill(path.join(root, 'repos', 'payments'));
    await main.locator('[data-test=add-member-row]').click();
    await main.locator('[data-test=member-name-0]').fill('Developer Ada');
    await main.locator('[data-test=add-member-row]').click();
    await main.locator('[data-test=member-name-1]').fill('Developer Ben');
    await main.locator('[data-test=member-cli-1]').selectOption('grok');
    await shot(main, '05-new-mixed-team');
    await main.locator('[data-test=create-team]').click();
    await expect(main.locator('[data-test=team-title]')).toHaveText(/^Team payments.* · 3 agents · /);
    await expect(main.locator('[data-test=agent-DeveloperBen] [data-test=agent-cli]')).toHaveText('grok/default');
    await expect(main.locator('[data-test=agent-DeveloperAda] [data-test=agent-cli]')).toHaveText('claude/default');
    await expect(main.locator('[data-test=team-item]')).toHaveCount(2);

    // Add and remove an agent. The New member tile, last in the member grid, opens the add form; Remove asks first.
    await main.locator('[data-test=member-card-new]').click();
    await main.locator('[data-test=add-agent-name]').fill('Tester Kit');
    await main.locator('[data-test=add-agent]').click();
    await expect(main.locator('[data-test=agent-TesterKit]')).toBeVisible();
    await memberAction(main, 'TesterKit', 'remove-agent');
    await expect(main.locator('[data-test=confirm-message]')).toHaveText('Remove TesterKit from payments? Its queued instructions are dropped.');
    await main.locator('[data-test=confirm-ok]').click();
    await expect(main.locator('[data-test=agent-TesterKit]')).toHaveCount(0);

    // ---- Change one agent's policy: Ben (Grok) gets a 15-minute timeout, and a confirmed loosening.
    await memberAction(main, 'DeveloperBen', 'open-settings');
    await main.locator('[data-test=tab-policy]').click();
    // The tighten-only override table is under Advanced (collapsed while the member has no override).
    await main.locator('[data-test=policy-advanced-toggle]').click();
    await main.locator('[data-test=inherit-compute-wallTimeoutSec]').uncheck();
    await main.locator('[data-test=override-compute-wallTimeoutSec]').fill('900');
    await main.locator('[data-test=save-override]').click();
    await expectSaved(main, '[data-test=settings-saved]', '[data-test=settings-error]', 'Wall-clock timeout now: 900 (was 7200)');
    await expect(main.locator('[data-test=effective-compute-wallTimeoutSec]')).toHaveText('900');
    // Widening through the override is refused.
    await main.locator('[data-test=inherit-network-allowHosts]').uncheck();
    await main.locator('[data-test=override-network-allowHosts]').fill('registry.npmjs.org');
    await main.locator('[data-test=save-override]').click();
    await expect(main.locator('[data-test=settings-error]')).toContainText('only the loosen block can add a host');
    await main.locator('[data-test=inherit-network-allowHosts]').check();
    // The loosen block, with its preview and confirmation.
    await main.locator('[data-test=loosen-network-allowHosts]').fill('registry.npmjs.org');
    await main.locator('[data-test=preview-loosen]').click();
    await expect(main.locator('[data-test=loosen-preview-item]')).toHaveText(['network.allowHosts + registry.npmjs.org']);
    await main.locator('[data-test=confirm-loosen]').scrollIntoViewIfNeeded();
    await shot(main, '06-agent-policy-loosen-preview');
    await main.locator('[data-test=confirm-loosen]').click();
    await expect(main.locator('[data-test=loosen-current]')).toContainText('registry.npmjs.org');
    await expect(main.locator('[data-test=effective-network-allowHosts]')).toHaveText('registry.npmjs.org');
    await main.locator('[data-test=policy-table]').scrollIntoViewIfNeeded();
    await shot(main, '07-agent-policy-saved');
    await main.locator('[data-test=modal-close]').click();
    // The change is Ben's alone: Ada's Policy tab still shows the inherited timeout and no added host.
    await memberAction(main, 'DeveloperAda', 'open-settings');
    await main.locator('[data-test=tab-policy]').click();
    await expect(main.locator('[data-test=effective-compute-wallTimeoutSec]')).toHaveText('7200');
    await expect(main.locator('[data-test=effective-network-allowHosts]')).not.toContainText('registry.npmjs.org');
    await main.locator('[data-test=modal-close]').click();

    // ---- Ben's effective policy, on his settings' Guardrails tab, through Electron main's method allow-list to the
    // core. By default this e2e installs no yawble-guardcheck probe (and runs no real sandbox), so the core answers
    // why the check is off and Run is disabled. With YAWBLE_E2E_GUARDCHECK_DIR (see installProbe) the window
    // runs the real check in the sandbox and it must pass. The check itself is covered by RealSandboxGuardrailTests.
    await memberAction(main, 'DeveloperBen', 'open-settings');
    await main.locator('[data-test=tab-guardrails]').click();
    await expect(main.locator('[data-test=tab-guardrails]')).toHaveClass(/on/);
    await expect(main.locator('[data-test=guardrail-panel]')).toContainText("DeveloperBen's effective policy");
    if (!realCheck) {
      await expect(main.locator('[data-test=guardrail-unavailable]')).toContainText(/the sandbox launcher is off|the probe is not installed/);
      await expect(main.locator('[data-test=guardrail-run]')).toBeDisabled();
      await shot(main, '08-agent-guardrail-check-unavailable');
    } else {
      await expect(main.locator('[data-test=guardrail-none]')).toBeVisible();
      await main.locator('[data-test=guardrail-run]').click();
      await expect(main.locator('[data-test=guardrail-verdict]')).toHaveText(/PASSED|FAILED|STOPPED/, { timeout: 120_000 });
      const verdict = await main.locator('[data-test=guardrail-verdict]').textContent();
      if (verdict !== 'PASSED') throw new Error(`the guardrail check ${verdict}:\n${await main.locator('[data-test=guardrail-panel]').innerText()}`);
      await expect(main.locator('[data-test=guardrail-summary]')).toContainText('0 unexpected');
      await expect(main.locator('[data-test=guardrail-result-gateway\\.connect-allowed-host]')).toContainText('ALLOWED');
      await shot(main, '08-agent-guardrail-check-real-sandbox');
    }
    await main.locator('[data-test=modal-close]').click();

    // ---- The global run limit
    await main.locator('[data-test=settings-gear]').click();
    await main.locator('[data-test=open-global-policy]').click();
    await main.locator('[data-test=global-maxConcurrentAgents]').fill('3');
    await main.locator('[data-test=save-global]').click();
    await expectSaved(main, '[data-test=global-saved]', '[data-test=global-error]');
    await shot(main, '09-global-policy');
    await main.locator('[data-test=nav-teams]').click();
    await expect(main.locator('[data-test=slots]')).toContainText('/ 3 in use');
    await main.locator('[data-test=team-item]', { hasText: 'payments' }).click();
    await expect(main.locator('[data-test=team-title]')).toHaveText(/^Team payments/);

    // ---- A run: tell the Manager; it splits the work to Ada and Ben, who run until stopped.
    await main.locator('[data-test=tell-text]').fill('Add a refunds endpoint and its test');
    await main.locator('[data-test=tell-send]').click();
    await expect(main.locator('[data-test=agent-DeveloperBen] [data-test=agent-face-state]')).toHaveText('Running', { timeout: 30_000 });
    await expect(main.locator('[data-test=agent-DeveloperAda] [data-test=agent-face-state]')).toHaveText('Running');
    await expect(main.locator('[data-test=slots]')).toHaveText('Run slots: 2 / 3 in use · 0 queued');
    await shot(main, '10-team-running');

    // ---- Ben's terminal during the run, in his pane: the live output of his run.
    let term = await terminalFor(app, main, 'DeveloperBen');
    await expect(term.locator('[data-test=agent-name]')).toHaveText('Developer Ben');
    const mirror = term.locator('[data-test=terminal-mirror]');
    await expect(mirror).toContainText('$ grok -p (batch of 1');
    await expect(mirror).toContainText('● step 2');
    await expect(mirror).toContainText('● step 4'); // still growing: live
    await shot(main, '11-terminal-live');
    const before = (await mirror.textContent()) ?? '';
    await term.locator('[data-test=member-view-activity]').click();

    // ---- Back to the terminal: the replay comes back (everything shown before, from the start of the run), then live
    // again. On the Activity tab the pane's terminal is closed, so going back attaches again from the start of the run.
    await expect(term.locator('[data-test=member-terminal]')).toHaveCount(0);
    term = await terminalFor(app, main, 'DeveloperBen');
    const mirror2 = term.locator('[data-test=terminal-mirror]');
    await expect(mirror2).toContainText('$ grok -p (batch of 1');
    await expect.poll(async () => ((await mirror2.textContent()) ?? '').startsWith(before)).toBe(true);
    const stepsBefore = (before.match(/● step \d+/g) ?? []).length;
    await expect.poll(async () => (((await mirror2.textContent()) ?? '').match(/● step \d+/g) ?? []).length).toBeGreaterThan(stepsBefore + 1);
    await shot(main, '12-terminal-reopened-replay');

    // ---- Stop, then an interactive session (the fake-pty runner's) in Ben's terminal window: the pane never takes input.
    await memberAction(main, 'DeveloperBen', 'stop');
    await expect(mirror2).toContainText('stopped by the person');
    await expect(term.locator('[data-test=agent-state]')).toContainText('stopped: by the person');
    const opened = app.waitForEvent('window');
    await memberAction(main, 'DeveloperBen', 'open-interactive-cli');
    const win = await opened;
    await win.locator('[data-test=open-interactive]').click();
    await expect(win.locator('[data-test=terminal-state]')).toContainText('input on');
    await win.locator('[data-test=xterm]').click();
    await win.keyboard.type('hello');
    await win.keyboard.press('Enter');
    await expect(win.locator('[data-test=terminal-mirror]')).toContainText('you said "hello"');
    // The pane mirrors the session, read only.
    await expect(mirror2).toContainText('you said "hello"');
    await shot(win, '13-terminal-interactive');
    await win.locator('[data-test=terminal-stop]').click();
    await win.close();
    await term.locator('[data-test=member-view-report]').click();

    await expect(main.locator('[data-test=agent-DeveloperBen] [data-test=agent-state]')).toContainText('stopped: by the person');
    await shot(main, '14-team-after-stop');
  } finally {
    // Ada still runs (members run until stopped): the app asks before quitting, and closeApp answers Quit.
    await closeApp(app);
    removeCompanionHomes();
    rmSync(root, { recursive: true, force: true });
    rmSync(install, { recursive: true, force: true });
  }
});
