// The Scripts page in the remote view, in headless Chrome against the FAKE core of
// phone-remote.spec.ts (no cloud, no real core, no agent, no Node.js run). The script, its files, runs and chat are
// answers this spec adds to the fake core for its tests and takes away after them.
//  - 1280 px: the sidebar's Scripts item opens the page; the list names the teams that use each script and how the last run went; a script opens
//    in the designer with its files, the editor, the newest run's output and the code concierge;
//  - an earlier run that is gone when it is picked (an old run is deleted) is said, and leaves the run list;
//  - a file changed under what is typed: the banner offers Reload the file and Overwrite it, and until one is chosen
//    the code concierge sends nothing and says to choose first;
//  - 375 px: the designer shows one pane at a time, with the switcher.
//
//   npx playwright test scripts-page      (E2E_SKIP_BUILD=1 reuses out/e2e/renderer)
import { expect, test, type Browser } from './phone/fixtures';
import { answers } from './phone/fake-core';
import { buildRenderer, fakeRemote } from './phone/server';

test.use({ channel: 'chrome', headless: true, actionTimeout: 8_000 });
test.setTimeout(60_000);

test.beforeAll(async () => { test.setTimeout(600_000); await buildRenderer(); });

const saved = { ...answers };
test.afterEach(() => { for (const k of Object.keys(answers)) if (!(k in saved)) delete answers[k]; Object.assign(answers, saved); });

const refusal = (code: string, message: string) => Object.assign(new Error(message), { code });

/** The fake core's scripts: one saved script, enabled on the payments team, with two ended runs there. */
function scripts() {
  const files: Record<string, string> = { 'main.js': "import { log } from 'yawble';\nlog('refunds');\n", 'script.json': '{ "name": "Refund report", "main": "main.js" }' };
  const run = (id: number, status: string) => ({ id, scriptId: 9, startedBy: 'trigger:4', status, exitCode: status === 'succeeded' ? 0 : 1, reason: status === 'succeeded' ? null : 'exit code 1',
    commit: 'abc1234', test: false, working: false, restarts: 0, startedAt: '2026-11-28T10:00:00Z', endedAt: '2026-11-28T10:00:02Z' });
  const runs = [run(12, 'succeeded'), run(11, 'failed')];
  const use = { useId: 31, teamId: 1, team: 'payments', memberId: 21, member: 'Refund report', timeoutMin: null, maxTells: 20, running: false };
  const script = { id: 9, key: 'refund-report', name: 'Refund report', description: 'Lists the refunds of the day.',
    saved: true, savedCommit: 'abc1234', updatedAt: '2026-11-28T09:00:00Z' };
  const state = { changedUnder: false, goneRun: null as number | null };
  Object.assign(answers, {
    'scripts.list': () => [{ ...script, teams: [{ ...use, lastRun: runs[0] }], running: false, lastRun: runs[0] }],
    'scripts.proposals': () => [],
    'scripts.breakpoints': () => [],
    'scripts.debugState': () => ({ runId: null, paused: null }),
    'scripts.get': () => ({ ...script, teams: [{ ...use, lastRun: runs[0] }], running: false, lastRun: runs[0], unsaved: false, use: { ...use, lastRun: runs[0], ranLive: true, settings: {} }, manifest: { name: 'Refund report', description: '', main: 'main.js', settings: [] },
      files: Object.keys(files).sort().map((p) => ({ path: p, size: files[p]!.length, folder: false })) }),
    'scripts.read': (p: any) => ({ path: p.path, text: files[p.path], hash: `h:${files[p.path]}` }),
    'scripts.write': (p: any) => {
      if (state.changedUnder && p.baseHash !== undefined) throw refusal('changed', `${p.path} changed since it was read: reload it, or overwrite it with what you have`);
      files[p.path] = p.text;
      return { ok: true, hash: `h:${p.text}` };
    },
    'scripts.runs': () => runs.filter((r) => r.id !== state.goneRun),
    'scripts.runGet': (p: any) => {
      const found = runs.find((r) => r.id === p.runId && r.id !== state.goneRun);
      if (!found) throw refusal('not_found', `there is no script run ${p.runId} any more`);
      return { ...found, log: `output of run ${found.id}\n` };
    },
    'scripts.codeChat': () => ({ scriptId: 9, agent: 'claude', messages: [], turn: null }),
    'scripts.codeSend': () => ({ started: true }),
  });
  return { files, state };
}

async function open(browser: Browser, w: number, h: number) {
  const mobile = w < 760;
  const ctx = await browser.newContext({ viewport: { width: w, height: h }, isMobile: mobile, hasTouch: mobile, reducedMotion: 'reduce' });
  const s = fakeRemote();
  s.core.setAsks(false);
  s.core.setNeedsYou(false);
  await s.attach(ctx);
  const page = await ctx.newPage();
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  await page.goto(s.url);
  await expect(page.locator('[data-test=sidebar]')).toBeAttached({ timeout: 30_000 });
  if (mobile) await page.locator('[data-test=drawer-toggle]').click();
  await page.locator('[data-test=sidebar] [data-test=nav-scripts]').first().click();
  await expect(page.locator('[data-test=scripts-view]')).toBeVisible();
  return { page, errors, core: s.core };
}

test('1280: Scripts in the sidebar opens the page; a script opens in the designer with its files, its newest run and the code concierge', async ({ browser }) => {
  scripts();
  const { page, errors, core } = await open(browser, 1280, 800);

  await expect(page.locator('[data-test=scripts-list] li')).toHaveCount(1);
  await expect(page.locator('[data-test=script-teams-refund-report]')).toHaveText('payments');
  const row = page.locator('[data-test=script-refund-report]');
  await expect(row).toContainText('Refund report');
  await expect(row).toContainText('Lists the refunds of the day.');
  await expect(row).toContainText('Succeeded');

  await row.click();
  await expect(page.locator('.title')).toHaveText('Refund report');
  await expect(page.locator('[data-test=script-teams]')).toHaveText('payments');
  await expect(page.locator('[data-test="script-file-main.js"]')).toBeVisible();
  await expect(page.locator('[data-test="script-file-script.json"]')).toBeVisible();
  await expect(page.locator('[data-test=script-editor]')).toContainText("log('refunds');");
  await expect(page.locator('[data-test=script-run-status]')).toContainText('12 · Succeeded');
  await expect(page.locator('[data-test=script-log]')).toHaveText('output of run 12');
  await expect(page.locator('[data-test=script-runs] option')).toHaveCount(2);
  // Nothing runs and nothing waits for a choice: Stop is off, Run and Save are on, the code concierge takes a message.
  await expect(page.locator('[data-test=script-stop]')).toBeDisabled();
  await expect(page.locator('[data-test=script-run]')).toBeEnabled();
  await expect(page.locator('[data-test=script-save]')).toBeEnabled();
  await expect(page.locator('[data-test=script-code]')).toBeVisible();
  await expect(page.locator('[data-test=script-code-blocked]')).toHaveCount(0);
  // The three panes are side by side and nothing scrolls sideways.
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);

  await page.locator('[data-test=script-back]').click();
  await expect(page.locator('[data-test=script-refund-report]')).toBeVisible();
  expect(errors).toEqual([]);
  expect([...core.unknown].filter((m) => m.startsWith('scripts.'))).toEqual([]);
});

test('1280: an earlier run that is gone when it is picked is said, and leaves the run list', async ({ browser }) => {
  const { state } = scripts();
  const { page, errors } = await open(browser, 1280, 800);
  await page.locator('[data-test=script-refund-report]').click();
  await expect(page.locator('[data-test=script-runs] option')).toHaveCount(2);

  state.goneRun = 11; // the daily prune took it while the page listed it
  await page.locator('[data-test=script-runs]').selectOption('11');

  await expect(page.locator('[data-test=script-note]')).toContainText('Run 11 is no longer kept');
  await expect(page.locator('[data-test=script-runs] option')).toHaveCount(1);
  await expect(page.locator('[data-test=script-run-status]')).toContainText('12 · Succeeded');
  await expect(page.locator('[data-test=script-log]')).toHaveText('output of run 12');
  await expect(page.locator('[data-test=scripts-error]')).toHaveCount(0);
  expect(errors).toEqual([]);
});

test('1280: a file changed under what is typed: the code concierge sends nothing until Reload the file or Overwrite it is chosen', async ({ browser }) => {
  const { files, state } = scripts();
  const { page, errors, core } = await open(browser, 1280, 800);
  await page.locator('[data-test=script-refund-report]').click();
  await expect(page.locator('[data-test=script-editor]')).toContainText("log('refunds');");

  // Someone else writes main.js; then the person types, and the editor's write is refused as changed.
  state.changedUnder = true;
  files['main.js'] = '// theirs\n';
  await page.locator('[data-test=script-editor] .cm-content').click();
  await page.keyboard.type('// mine ');
  await expect(page.locator('[data-test=script-conflict]')).toContainText('main.js was changed outside this editor');

  await expect(page.locator('[data-test=script-code-blocked]')).toHaveText('Choose Reload the file or Overwrite it first: main.js changed under what you typed.');
  await page.locator('[data-test=script-code-text]').fill('skip the test refunds');
  await expect(page.locator('[data-test=script-code-send]')).toBeDisabled();
  await page.locator('[data-test=script-code-text]').press('Enter');
  await expect(page.locator('[data-test=script-code-text]')).toHaveValue('skip the test refunds');
  expect(core.calls).not.toContain('scripts.codeSend');
  expect(files['main.js']).toBe('// theirs\n');

  // Overwrite it writes what the editor shows; the message then goes.
  await page.locator('[data-test=script-conflict-overwrite]').click();
  await expect(page.locator('[data-test=script-conflict]')).toHaveCount(0);
  await expect(page.locator('[data-test=script-code-blocked]')).toHaveCount(0);
  expect(files['main.js']).toContain('// mine ');
  await page.locator('[data-test=script-code-send]').click();
  await expect.poll(() => core.calls.includes('scripts.codeSend')).toBe(true);
  expect(errors).toEqual([]);
});

test('375: the designer shows one pane at a time, with the switcher', async ({ browser }) => {
  scripts();
  const { page, errors } = await open(browser, 375, 740);
  await page.locator('[data-test=script-refund-report]').click();
  await expect(page.locator('[data-test=script-panes]')).toBeVisible();
  await expect(page.locator('[data-test=script-edit]')).toBeVisible();
  await expect(page.locator('[data-test=script-files]')).toBeHidden();
  await expect(page.locator('[data-test=script-output]')).toBeHidden();

  await page.locator('[data-test=script-pane-output]').click();
  await expect(page.locator('[data-test=script-output]')).toBeVisible();
  await expect(page.locator('[data-test=script-log]')).toHaveText('output of run 12');
  await page.locator('[data-test=script-pane-code]').click();
  await expect(page.locator('[data-test=script-code]')).toBeVisible();
  await page.locator('[data-test=script-pane-files]').click();
  await expect(page.locator('[data-test="script-file-main.js"]')).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  expect(errors).toEqual([]);
});
