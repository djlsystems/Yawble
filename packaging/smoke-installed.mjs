#!/usr/bin/env node
// Starts an INSTALLED Yawble (the executable an installer put on disk) and checks that its window shows
// the bundled core's version, the sandbox contract and getAvailableBackends(), as the window test does for
// the development build. Prints the startup probe's host checks. Exits non-zero if the window never shows them.
// Also checks the guardrail check: resources/bin/yawble-guardcheck is installed and runs from there, and the
// Guardrails panel says the check is available.
//
//   node packaging/smoke-installed.mjs [--host-ready] <path to the installed executable> [screenshot.png]
//
// --host-ready: also fail if the window shows any failed host check (Linux: the AppArmor profile, bwrap, slirp4netns).
//
// Before it starts anything it reads the installed files: the Electron fuses are set and, on Windows and macOS, the
// integrity record is app.asar's header hash (fuses.mjs; needs packaging/node_modules, cd packaging && npm ci).
//
// The installed app opens no Node debugger (its --inspect fuse is off), so the window is reached through Chromium's
// own --remote-debugging-port, which this script passes, with Playwright from shell/node_modules (cd shell && npm ci).
// YAWBLE_E2E_NO_SANDBOX=1 adds --no-sandbox, for hosts where Chromium's sandbox cannot start (containers); the app
// itself never disables it.
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import { spawn, spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const require = createRequire(path.join(here, '..', 'shell', 'package.json'));
const { chromium } = require('playwright');
const { verifyPackagedApp } = await import('./fuses.mjs');
const { waitForDevToolsPort } = await import('./devtools-port.mjs');

const argv = process.argv.slice(2);
const hostReady = argv[0] === '--host-ready';
const [executablePath, shot] = hostReady ? argv.slice(1) : argv;
if (!executablePath) throw new Error('usage: smoke-installed.mjs <installed executable> [screenshot.png]');
// The core's launcher needs <app root>/data (every run's deny list covers the app root), so the data dir is named data.
const appRoot = mkdtempSync(path.join(os.tmpdir(), 'yawble-smoke-'));
const dataDir = path.join(appRoot, 'data');
// The window's profile (Electron's userData: cookies, storage, the single-instance lock, DevToolsActivePort) is a folder
// of this run too, given with --user-data-dir: the person's own profile is never opened, and never with a debugging port.
const userData = path.join(appRoot, 'userdata');
// The companion's home (control.json) is this run's too: the started core never takes over the person's companion.
const env = { ...process.env, YAWBLE_DATA_DIR: dataDir, YAWBLE_HOME: path.join(appRoot, 'companion') };
// The installed app must use the core it bundles, not a development core from this environment.
delete env.YAWBLE_CORE_PATH;
// The installed files, read before anything starts. macOS: the bundle holding <app>/Contents/MacOS/<executable>.
const platform = { win32: 'win', darwin: 'osx', linux: 'linux' }[process.platform];
const installed = platform === 'osx' ? path.resolve(executablePath, '..', '..', '..') : path.resolve(executablePath);
const resourcesPath = platform === 'osx' ? path.join(installed, 'Contents', 'Resources') : path.join(path.dirname(installed), 'resources');
const { fuses } = await verifyPackagedApp(installed, platform);
console.log(`installed fuses: ${Object.entries(fuses).map(([n, v]) => `${n}=${v}`).join(', ')}`);

const child = spawn(executablePath, [`--user-data-dir=${userData}`, '--remote-debugging-port=0', ...(process.env.YAWBLE_E2E_NO_SANDBOX === '1' ? ['--no-sandbox'] : [])], { env, stdio: ['ignore', 'ignore', 'pipe'] });
// The shell forwards the core's stderr as "[core] ...". The core's launcher logs that it is off, and why, when the
// install layout cannot run agents. Chromium says where its debugging port listens on the same stream.
let coreLog = '';
const devtools = new Promise((resolve, reject) => {
  const timer = setTimeout(() => reject(new Error('the installed app did not say where its debugging port listens within 60 s')), 60_000);
  child.stderr.on('data', (d) => {
    coreLog += d.toString();
    // Only a finished line: a chunk can end in the middle of the address.
    const said = /DevTools listening on (ws:\/\/\S+)\s/.exec(coreLog);
    if (said) { clearTimeout(timer); resolve(said[1]); }
  });
  child.once('error', (e) => { clearTimeout(timer); reject(e); });
  child.once('exit', (code) => { clearTimeout(timer); reject(new Error(`the installed app ended (exit ${code}) before its window opened`)); });
});
let browser = null;
let ok = false;
try {
  const endpoint = await devtools;
  // Chromium writes DevToolsActivePort into the profile it opened, a moment after it says the address: it must be this
  // run's folder, and the port in it the one just said.
  await waitForDevToolsPort({ child, userData, endpoint });
  browser = await chromium.connectOverCDP(endpoint, { timeout: 60_000 });
  const pages = browser.contexts()[0];
  const window = pages.pages()[0] ?? await pages.waitForEvent('page', { timeout: 60_000 });
  // The startup probe's warning is on the main window; the core's identity is on the System panel.
  await window.locator('[data-test=host-checks-probe][data-state=read]').waitFor({ state: 'attached', timeout: 60_000 });
  const hostChecks = (await window.locator('[data-test=host-checks] li').allTextContents()).map((t) => t.trim());
  // The Guardrails panel is off with "Not available: ..." when the core cannot find <install>/bin/yawble-guardcheck
  // or its launcher is off. The global policy's Guardrails tab on the Settings page holds the panel; read whether it is available.
  await window.locator('[data-test=settings-gear]').click();
  await window.locator('[data-test=open-global-policy]').click();
  const guardrailAvailable = window.locator('[data-test=guardrail-none]');
  const guardrailOff = window.locator('[data-test=guardrail-unavailable]');
  await guardrailAvailable.or(guardrailOff).waitFor({ state: 'attached', timeout: 60_000 });
  const guardrail = (await guardrailOff.count()) > 0 ? (await guardrailOff.textContent())?.trim() : 'available';
  await window.locator('[data-test=open-system]').click();
  const version = window.locator('[data-test=core-version]');
  await version.waitFor({ timeout: 60_000 });
  const info = {
    title: await window.title(),
    coreVersion: await version.textContent(),
    sdk: await window.locator('[data-test=sandbox-sdk]').textContent(),
    contract: await window.locator('[data-test=sandbox-contract]').textContent(),
    sends: await window.locator('[data-test=sandbox-sends]').textContent(),
    hostChecks,
    guardrail,
    resourcesPath,
  };
  console.log(JSON.stringify(info, null, 2));
  // The title names the open page: "Yawble", or "<page> · Yawble".
  if (!/(^| · )Yawble$/.test(info.title)) throw new Error(`window title is ${info.title}`);
  if (!/^\d+\.\d+\.\d+/.test(info.coreVersion ?? '')) throw new Error(`no core version in the window: ${info.coreVersion}`);
  if (!info.contract?.includes('1.0.0 · optional telemetry off')) throw new Error(`unexpected sandbox contract line: ${info.contract}`);
  if (!info.sends?.includes('MXC.ExecutionStart, MXC.ExecutionEnd, MXC.Error, MXC.ProcessExited'))
    throw new Error(`the System panel does not say what the sandbox sends: ${info.sends}`);
  if (hostReady && info.hostChecks.length > 0) throw new Error(`the startup probe says this host is not ready: ${info.hostChecks.join(' | ')}`);
  const bridge = path.join(info.resourcesPath, 'bin', process.platform === 'win32' ? 'yawble-bridge.exe' : 'yawble-bridge');
  if (!existsSync(bridge)) throw new Error(`the installed app has no bridge at ${bridge}`);
  // The guardrail check's probe, beside the bridge: it must be there and run from the installed location. An empty plan
  // (no reads, writes or network attempts) makes it report only what it sees of its context, so this is safe on the host.
  const probe = path.join(info.resourcesPath, 'bin', process.platform === 'win32' ? 'yawble-guardcheck.exe' : 'yawble-guardcheck');
  if (!existsSync(probe)) throw new Error(`the installed app has no guardrail probe at ${probe}`);
  const plan = Buffer.from(JSON.stringify({ v: 1, nonce: 'installer-smoke' })).toString('base64url');
  const ran = spawnSync(probe, ['--plan', plan], { encoding: 'utf8', timeout: 60_000 });
  const context = (ran.stdout ?? '').split('\n').filter(Boolean).map((l) => JSON.parse(l)).find((r) => r.id === 'sandbox.context');
  if (ran.status !== 0 || !context) throw new Error(`the installed guardrail probe did not run (exit ${ran.status}, ${ran.error?.message ?? ran.stderr}): ${ran.stdout}`);
  console.log(`installed guardrail probe ran: ${context.evidence}`);
  if (info.guardrail !== 'available') throw new Error(`the installed app's guardrail check is off: ${info.guardrail}`);
  // Every run grants roles/, so it must exist. No toolchain/ ships: the app runs the person's own installed CLIs.
  if (!existsSync(path.join(info.resourcesPath, 'roles'))) throw new Error('the installed app has no roles folder, which every agent run grants');
  if (existsSync(path.join(info.resourcesPath, 'toolchain'))) throw new Error('the installed app still ships a toolchain folder; agent CLIs are the person\'s own');
  const off = /the sandbox launcher is off: [^\n]*/.exec(coreLog);
  if (off) throw new Error(`the installed core cannot launch agents: ${off[0]}`);
  // The installed core is a Release build: it has no test runners, so the test switches are ignored and said to be.
  console.log(`installed core ignores the test switches: ${await installedCoreIgnoresTestSwitches(info.resourcesPath)}`);
  if (shot) {
    await new Promise((r) => setTimeout(r, 1_000));
    await window.screenshot({ path: shot, timeout: 10_000 }).catch((e) => console.log(`screenshot skipped: ${e.message}`));
  }
  ok = true;
} finally {
  // The window's process is asked to close; whatever still runs after 10 s is ended.
  const ended = new Promise((resolve) => { if (child.exitCode !== null || child.signalCode !== null) resolve(); else child.once('exit', resolve); });
  if (browser) {
    await browser.newBrowserCDPSession().then((s) => s.send('Browser.close')).catch(() => {});
    await browser.close().catch(() => {});
  }
  await Promise.race([ended, new Promise((r) => setTimeout(r, 10_000))]);
  if (child.exitCode === null) child.kill();
  // The app's helper processes can still hold files for a moment after it ends (EPERM on Windows): retry, then leave
  // the folder rather than fail a run whose checks passed.
  try { rmSync(appRoot, { recursive: true, force: true, maxRetries: 10, retryDelay: 500 }); }
  catch (e) { console.log(`could not remove ${appRoot}: ${e.message}`); }
}
console.log(ok ? 'installed app: OK' : 'installed app: FAILED');
process.exit(ok ? 0 : 1);

/**
 * Starts the installed core by itself (resources/core, its install folder resources/ as the app gives it) on a data folder of this run, with YAWBLE_RUNNER=fake-complete and
 * YAWBLE_FAKE_RUN_TICKS=0, and checks it says it ignores both and that its launcher (the real runner) is on. Then it
 * closes the core's input, which stops it. Returns the line it said.
 */
async function installedCoreIgnoresTestSwitches(resources) {
  const core = path.join(resources, 'core', process.platform === 'win32' ? 'yawble-core.exe' : 'yawble-core');
  if (!existsSync(core)) throw new Error(`the installed app has no core at ${core}`);
  const data = path.join(appRoot, 'switches', 'data');
  const id = randomBytes(4).toString('hex');
  const address = process.platform === 'win32' ? `\\\\.\\pipe\\yawble-smoke-${id}` : path.join(appRoot, `yawble-smoke-${id}.sock`);
  const coreEnv = { ...env, YAWBLE_DATA_DIR: data, YAWBLE_IPC_TOKEN: randomBytes(24).toString('hex'), YAWBLE_RUNNER: 'fake-complete', YAWBLE_FAKE_RUN_TICKS: '0', YAWBLE_CREDENTIAL_STORE: 'file' };
  const expected = ['YAWBLE_RUNNER=fake-complete is ignored: this build has no test runners', 'YAWBLE_FAKE_RUN_TICKS=0 is ignored: this build has no test runners'];
  const started = spawn(core, ['--ipc', address, '--data-dir', data, '--install-dir', resources], { env: coreEnv, stdio: ['pipe', 'pipe', 'pipe'] });
  let said = '';
  let out = '';
  try {
    // The core prints YAWBLE-READY on its output once every service is made: by then it has said what it ignores and
    // whether its launcher is on.
    await new Promise((resolve, reject) => {
      const timer = setTimeout(() => reject(new Error(`the installed core was not ready within 60 s:\n${said}`)), 60_000);
      started.stderr.on('data', (d) => { said += d.toString(); });
      started.stdout.on('data', (d) => {
        out += d.toString();
        if (out.includes('YAWBLE-READY')) { clearTimeout(timer); resolve(); }
      });
      started.once('error', (e) => { clearTimeout(timer); reject(e); });
      started.once('exit', (code) => { clearTimeout(timer); reject(new Error(`the installed core ended (exit ${code}) before it was ready:\n${said}`)); });
    });
    await new Promise((r) => setTimeout(r, 500)); // the last error-stream lines before READY
    const missing = expected.filter((line) => !said.split(/\r?\n/).includes(line));
    if (missing.length > 0) throw new Error(`the installed core did not say: ${missing.join(' / ')}\n${said}`);
    const launcherOff = /the sandbox launcher is off: [^\n]*/.exec(said);
    if (launcherOff) throw new Error(`the installed core given YAWBLE_RUNNER=fake-complete has no real runner: ${launcherOff[0]}`);
    return expected.join(' / ');
  } finally {
    const ended = new Promise((resolve) => { if (started.exitCode !== null) resolve(); else started.once('exit', resolve); });
    started.stdin.end();
    await Promise.race([ended, new Promise((r) => setTimeout(r, 15_000))]);
    if (started.exitCode === null) started.kill();
  }
}
