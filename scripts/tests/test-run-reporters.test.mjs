// The vitest and Playwright reporters: hooks are called directly with small fake objects, no real runner.
// Run: node --test scripts/tests/test-run-reporters.test.mjs
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { startRun, readEvents } from '../test-run/runfolder.mjs';
import VitestReporter from '../test-run/vitest-reporter.mjs';
import PlaywrightReporter from '../test-run/playwright-reporter.mjs';

const tmp = mkdtempSync(path.join(tmpdir(), 'yawble-test-run-reporters-'));
after(() => rmSync(tmp, { recursive: true, force: true }));

const newRun = () => startRun({ root: tmp, repo: 'desktop', commit: 'a'.repeat(40), suites: ['shell'] });

// Sets the environment for the body, then restores it.
function withEnv(vars, body) {
  const saved = {};
  for (const k of ['YAWBLE_TEST_RUN_DIR', 'YAWBLE_TEST_RUN_SUITE']) {
    saved[k] = process.env[k];
    delete process.env[k];
  }
  Object.assign(process.env, vars);
  try {
    return body();
  } finally {
    for (const [k, v] of Object.entries(saved)) {
      if (v === undefined) delete process.env[k];
      else process.env[k] = v;
    }
  }
}

const vModule = (id) => ({ moduleId: `/pkg/${id}`, relativeModuleId: id, diagnostic: () => ({ duration: 0 }) });
const vCase = (module, fullName, state, ms, errors) => ({
  module,
  fullName,
  result: () => ({ state, errors }),
  diagnostic: () => ({ duration: ms }),
});

test('vitest reporter writes class and test events', () => {
  const dir = newRun();
  withEnv({ YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_SUITE: 'shell' }, () => {
    const r = new VitestReporter();
    const mod = vModule('tests\\unit\\script-flow.test.ts');
    mod.diagnostic = () => ({ duration: 250 });
    r.onTestRunStart([{}, {}]);
    r.onTestModuleStart(mod);
    r.onTestCaseResult(vCase(mod, 'flow > runs', 'passed', 12));
    r.onTestCaseResult(vCase(mod, 'flow > todo', 'skipped', 0));
    r.onTestCaseResult(vCase(mod, 'flow > fails', 'failed', 5, [
      { message: 'boom', stack: `Error: boom\n${Array.from({ length: 40 }, (_, i) => `  at f${i}`).join('\n')}` },
    ]));
    r.onTestCaseResult(vCase(mod, 'flow > running', 'pending', 0));
    r.onTestModuleEnd(mod);
    r.onTestRunEnd([mod], [], 'passed');
  });
  const events = readEvents(dir);
  assert.deepEqual(events.map((e) => e.type), ['class-start', 'test-end', 'test-end', 'test-end', 'test-end', 'class-end']);
  const cls = 'tests/unit/script-flow.test.ts';
  assert.ok(events.every((e) => e.suite === 'shell' && e.class === cls));
  assert.equal(events[1].name, 'flow > runs');
  assert.equal(events[1].ms, 12);
  assert.equal(events[1].outcome, 'passed');
  assert.equal(events[2].outcome, 'skipped');
  assert.equal(events[3].outcome, 'failed');
  assert.equal(events[3].message.split('\n').length, 20);
  assert.ok(events[3].message.startsWith('Error: boom'));
  assert.equal(events[4].outcome, 'skipped');
  assert.deepEqual(
    { ms: events[5].ms, passed: events[5].passed, failed: events[5].failed, skipped: events[5].skipped },
    { ms: 250, passed: 1, failed: 1, skipped: 2 },
  );
});

test('vitest reporter uses first start to last end when the module has no duration', () => {
  const dir = newRun();
  withEnv({ YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_SUITE: 'shell' }, () => {
    const r = new VitestReporter();
    const mod = vModule('tests/a.test.ts');
    r.onTestModuleStart(mod);
    r.onTestCaseResult({ ...vCase(mod, 'a', 'passed', 30), diagnostic: () => ({ duration: 30, startTime: 1000 }) });
    r.onTestCaseResult({ ...vCase(mod, 'b', 'passed', 20), diagnostic: () => ({ duration: 20, startTime: 1100 }) });
    r.onTestModuleEnd(mod);
  });
  const end = readEvents(dir).find((e) => e.type === 'class-end');
  assert.equal(end.ms, 120);
});

test('playwright reporter writes an exact total', () => {
  const dir = newRun();
  withEnv({ YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_SUITE: 'e2e' }, () => {
    const root = path.join(tmp, 'pkg');
    const file = path.join(root, 'tests', 'e2e', 'app.spec.ts');
    const t1 = { location: { file }, titlePath: () => ['', 'chromium', 'tests/e2e/app.spec.ts', 'App', 'opens'], retries: 0, expectedStatus: 'passed' };
    const t2 = { ...t1, titlePath: () => ['', 'chromium', 'tests/e2e/app.spec.ts', 'App', 'breaks'] };
    const t3 = { ...t1, titlePath: () => ['', 'chromium', 'tests/e2e/app.spec.ts', 'App', 'later'] };
    const r = new PlaywrightReporter();
    r.onBegin({ rootDir: root }, { allTests: () => [t1, t2, t3] });
    r.onTestBegin(t1, { startTime: new Date(1000) });
    r.onTestEnd(t1, { status: 'passed', duration: 40, retry: 0, startTime: new Date(1000), errors: [] });
    r.onTestBegin(t2, { startTime: new Date(1050) });
    r.onTestEnd(t2, { status: 'failed', duration: 60, retry: 0, startTime: new Date(1050), errors: [{ message: 'nope' }] });
    r.onTestEnd(t3, { status: 'skipped', duration: 0, retry: 0, startTime: new Date(1200), errors: [] });
    r.onEnd({ status: 'failed' });
  });
  const events = readEvents(dir);
  assert.deepEqual(events[0], { ...events[0], type: 'suite-total', total: 3, totalIsEstimate: false });
  assert.ok(!events.some((e) => e.type === 'suite-start' || e.type === 'suite-end'));
  const tests = events.filter((e) => e.type === 'test-end');
  assert.deepEqual(tests.map((e) => [e.class, e.name, e.outcome, e.ms]), [
    ['tests/e2e/app.spec.ts', 'App > opens', 'passed', 40],
    ['tests/e2e/app.spec.ts', 'App > breaks', 'failed', 60],
    ['tests/e2e/app.spec.ts', 'App > later', 'skipped', 0],
  ]);
  assert.equal(tests[1].message, 'nope');
  const starts = events.filter((e) => e.type === 'class-start');
  assert.equal(starts.length, 1);
  const ends = events.filter((e) => e.type === 'class-end');
  assert.equal(ends.length, 1);
  assert.deepEqual(
    { passed: ends[0].passed, failed: ends[0].failed, skipped: ends[0].skipped, ms: ends[0].ms },
    { passed: 1, failed: 1, skipped: 1, ms: 200 },
  );
});

test('playwright reporter records only the final attempt of a retried test', () => {
  const dir = newRun();
  withEnv({ YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_SUITE: 'e2e' }, () => {
    const t = { location: { file: path.join(tmp, 'pkg', 'a.spec.ts') }, titlePath: () => ['', '', 'a.spec.ts', 'x'], retries: 1, expectedStatus: 'passed' };
    const r = new PlaywrightReporter();
    r.onBegin({ rootDir: path.join(tmp, 'pkg') }, { allTests: () => [t] });
    r.onTestEnd(t, { status: 'failed', duration: 5, retry: 0, startTime: new Date(0), errors: [{ message: 'flaky' }] });
    r.onTestEnd(t, { status: 'passed', duration: 6, retry: 1, startTime: new Date(10), errors: [] });
    r.onEnd({});
  });
  const tests = readEvents(dir).filter((e) => e.type === 'test-end');
  assert.deepEqual(tests.map((e) => e.outcome), ['passed']);
});

test('reporters do nothing without a run folder', () => {
  const dir = newRun();
  for (const vars of [{}, { YAWBLE_TEST_RUN_DIR: dir }, { YAWBLE_TEST_RUN_SUITE: 'shell' }]) {
    withEnv(vars, () => {
      const v = new VitestReporter();
      const mod = vModule('tests/a.test.ts');
      v.onTestRunStart([]);
      v.onTestModuleStart(mod);
      v.onTestCaseResult(vCase(mod, 'a', 'passed', 1));
      v.onTestModuleEnd(mod);
      const p = new PlaywrightReporter();
      p.onBegin({ rootDir: tmp }, { allTests: () => [] });
      p.onEnd({});
    });
  }
  assert.deepEqual(readEvents(dir), []);
});

test('a recording error prints one line and never reaches the runner', () => {
  const dir = path.join(tmp, 'does-not-exist', 'nested');
  const writes = [];
  const realWrite = process.stderr.write.bind(process.stderr);
  process.stderr.write = (s) => {
    writes.push(String(s));
    return true;
  };
  try {
    withEnv({ YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_SUITE: 'shell' }, () => {
      const r = new VitestReporter();
      const mod = vModule('tests/a.test.ts');
      r.onTestModuleStart(mod);
      r.onTestCaseResult(vCase(mod, 'a', 'passed', 1));
      r.onTestModuleEnd(mod);
    });
  } finally {
    process.stderr.write = realWrite;
  }
  assert.equal(writes.length, 1);
  assert.match(writes[0], /^test-run: recording stopped: .+\n$/);
});
