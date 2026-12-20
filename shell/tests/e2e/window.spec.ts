import { _electron as electron, expect, test } from '@playwright/test';
import { closeApp } from './close-app';
import { companionHome, removeCompanionHomes } from './companion-home';
import { existsSync, mkdtempSync, rmSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';

// The real app opens a window that shows the core's version and sandbox facts,
// fetched from the real .NET core over the local socket / named pipe.
// Needs: `npm run build` here and `dotnet build` of the core (or YAWBLE_CORE_PATH). On Linux without a
// display, run under xvfb-run.
// The app gets a data folder of its own (YAWBLE_DATA_DIR, a new temp folder) and a companion home of its own, and with
// YAWBLE_DATA_DIR set it takes no part in the one-app-per-person lock: it runs beside an app that is open on this computer.
//
// Every step has its own limit and names itself when it runs out, so a host run that hangs says where (the app did not
// open a window, the core did not answer, the quit did not finish) instead of ending on the test's bare 90 s timeout.
// What the app printed on stdout/stderr (the core's start-up failure shows there) is added to the failure.
test('window shows core version and sandbox facts over IPC', async () => {
  // The first Electron cold start can take 60 s on a busy host; the step limits add up to more than Playwright's
  // default 90 s, so the test gets room for a slow launch plus the steps that follow it.
  test.setTimeout(180_000);
  const dataDir = mkdtempSync(path.join(os.tmpdir(), 'yawble-e2e-'));
  const shellDir = path.resolve(__dirname, '..', '..');
  // Test-harness switch only: Chromium's own sandbox needs user namespaces that containers and
  // Ubuntu 24.04's AppArmor default refuse. The app itself never disables it.
  const extra = process.env.YAWBLE_E2E_NO_SANDBOX === '1' ? ['--no-sandbox'] : [];
  let currentStep = 'launching the app';
  let output = '';
  const note = (chunk: unknown) => { output = (output + String(chunk)).slice(-4000); };
  const step = async <T>(name: string, ms: number, run: () => Promise<T>): Promise<T> => {
    currentStep = name;
    const launching = name === 'launch the Electron app';
    let timer: ReturnType<typeof setTimeout> | undefined;
    const late = new Promise<never>((_, reject) => {
      timer = setTimeout(() => reject(new Error(`step "${name}" did not finish within ${ms / 1000} s`)), ms);
    });
    try {
      return await Promise.race([run(), late]);
    } catch (e) {
      const why = e instanceof Error ? e.message : String(e);
      // The listeners attach once launch returns, so a launch failure cannot say what the app printed.
      const none = launching ? '\n(output is captured only after launch)' : '\n(the app printed nothing)';
      throw new Error(`${why}${output ? `\n--- the app's last output ---\n${output}` : none}`, { cause: e });
    } finally {
      clearTimeout(timer);
    }
  };
  let app: Awaited<ReturnType<typeof electron.launch>> | undefined;
  try {
    app = await step('launch the Electron app', 65_000, () => electron.launch({
      args: [...extra, `--user-data-dir=${path.join(path.dirname(dataDir), 'userdata')}`, shellDir],
      env: { ...process.env, ...companionHome(), YAWBLE_DATA_DIR: dataDir } as Record<string, string>,
      timeout: 60_000,
    }));
    const proc = app.process();
    proc.stdout?.on('data', note);
    proc.stderr?.on('data', note);
    const live = app;
    const window = await step('first window (app.firstWindow)', 30_000, () => live.firstWindow());
    // The title is "Yawble", or "<place> · Yawble" once the first screen has named its place.
    await step('window title', 15_000, () => expect(window).toHaveTitle(/^(.+ · )?Yawble$/, { timeout: 12_000 }));
    // The core's identity and sandbox facts are on the System panel.
    await step('click the settings gear', 15_000, () => window.locator('[data-test=settings-gear]').click({ timeout: 12_000 }));
    await step('open the System panel', 15_000, () => window.locator('[data-test=open-system]').click({ timeout: 12_000 }));
    const version = window.locator('[data-test=core-version]');
    await step('the core answers with its version', 45_000, () => expect(version).toHaveText(/^\d+\.\d+\.\d+/, { timeout: 40_000 }));
    await step('sandbox facts', 15_000, async () => {
      await expect(window.locator('[data-test=sandbox-contract]')).toContainText('1.0.0 · optional telemetry off', { timeout: 10_000 });
      await expect(window.locator('[data-test=sandbox-sends]')).toContainText('MXC.ExecutionStart, MXC.ExecutionEnd, MXC.Error, MXC.ProcessExited', { timeout: 10_000 });
      await expect(window.locator('[data-test=sandbox-sdk]')).toContainText('1.1.0', { timeout: 10_000 });
    });
    // The core that answered holds the test's own data folder (its lock file is there), not the person's.
    expect(existsSync(path.join(dataDir, 'core.lock')), 'the core locked the temp data folder').toBe(true);

    console.log(`core version shown: ${await version.textContent()}`);
    const shot = process.env.YAWBLE_E2E_SCREENSHOT ?? path.join(shellDir, 'test-results', 'window.png');
    // The window is created hidden and shown on 'ready-to-show'; under Xvfb (no window manager) the DOM can be
    // asserted before the window is mapped and painted, and Page.captureScreenshot then fails with "Unable to
    // capture screenshot" (seen intermittently on the ubuntu-24.04 runner at one SHA). Wait for it to be visible,
    // then allow a few paint intervals. Still required: it fails if no capture succeeds.
    await step('window becomes visible', 20_000, () => expect
      .poll(() => live.evaluate(({ BrowserWindow }) => BrowserWindow.getAllWindows().some((w) => w.isVisible())), { timeout: 15_000 })
      .toBe(true));
    await step('screenshot', 25_000, () => expect(async () => {
      await window.screenshot({ path: shot, timeout: 5_000 });
    }).toPass({ intervals: [250, 500, 1_000], timeout: 15_000 }));
    console.log(`screenshot: ${shot}`);
  } catch (e) {
    throw new Error(`window.spec failed at "${currentStep}": ${e instanceof Error ? e.message : String(e)}`, { cause: e });
  } finally {
    // closeApp answers the app's quit question and kills a main process that does not close within its grace.
    if (app) await closeApp(app, 10_000).catch(() => undefined);
    removeCompanionHomes();
    rmSync(dataDir, { recursive: true, force: true });
  }
});
