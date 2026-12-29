// Edge cases for the release watcher's counting of tries (scripts/release-watcher/main.js), beyond
// release-watcher.test.mjs: the saved values here go through JSON the way the app stores them (a null or NaN set
// deletes the value), a restart sequence seen on a real build machine, a marker left for an older tag, saved values of
// the wrong type, and that no marker is left after any normal end. Fakes only: a stand-in 'yawble' module, a fake host
// task and a fake GitHub fetch.
// Run: node --test scripts/tests/release-watcher-verify.test.mjs
// Optional: RW_OLD_MAIN=<path to an older main.js> also compares a Test run of that version with this one.
import assert from 'node:assert/strict';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { after, beforeEach, test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const dir = mkdtempSync(path.join(os.tmpdir(), 'release-watcher-verify-'));
after(() => rmSync(dir, { recursive: true, force: true }));

writeFileSync(path.join(dir, 'package.json'), '{"type":"module"}');
copyFileSync(path.join(here, '..', 'release-watcher', 'main.js'), path.join(dir, 'main.js'));
const oldMain = process.env.RW_OLD_MAIN;
if (oldMain && existsSync(oldMain)) copyFileSync(oldMain, path.join(dir, 'old.js'));
mkdirSync(path.join(dir, 'node_modules', 'yawble'), { recursive: true });
writeFileSync(path.join(dir, 'node_modules', 'yawble', 'package.json'), '{"name":"yawble","type":"module","main":"index.js"}');
// Like the app: values reach the store as JSON (NaN becomes null), a null deletes, and a run reads what the store holds.
writeFileSync(path.join(dir, 'node_modules', 'yawble', 'index.js'), `
const run = () => globalThis.__yawble;
export let settings = {};
export let test = false;
let local;
export function __begin() {
  settings = Object.freeze({ ...run().settings }); test = run().test === true;
  local = new Map([...run().saved].map(([k, v]) => [k, JSON.parse(v)]));
}
export const saved = {
  get(name, fallback) { return local.has(name) ? structuredClone(local.get(name)) : fallback; },
  async set(name, value) {
    const stored = value === undefined ? null : value;
    const text = JSON.stringify({ v: stored });
    const back = JSON.parse(text).v;
    if (back === null) run().saved.delete(name); else run().saved.set(name, JSON.stringify(back));
    if (stored === null) local.delete(name); else local.set(name, structuredClone(stored));
  },
};
export function log(...parts) { run().logs.push(parts.join(' ')); }
export async function output(value) { run().outputs.push(value); }
export async function report(text) { run().reports.push(String(text)); }
export function hostTask(name) { return { run: (options) => run().hostTask(name, options) }; }
`);

const Tag = 'v2026.12.05.1';
const OldTag = 'v2026.12.01.1';
const Settings = { platform: 'linux', task: 'Release Linux', maxAttempts: 3 };
const LinuxFiles = ['yawble-2026.12.05.1-linux-x64.tar.gz', 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'];
let store; // name -> JSON text, as the app's table holds it
let runNo = 0;
let newest;

const release = (tag, assets = ['Yawble-' + tag.slice(1) + '-win-x64.exe']) =>
  ({ tag_name: tag, draft: false, prerelease: false, published_at: '2026-12-05T10:00:00Z', assets: assets.map((name) => ({ name })) });

beforeEach(() => { store = new Map(); newest = release(Tag); });
globalThis.fetch = async () => ({ ok: true, status: 200, json: async () => [newest] });

const put = (name, value) => store.set(name, JSON.stringify(value));
const get = (name) => (store.has(name) ? JSON.parse(store.get(name)) : undefined);
const attempts = (tag = Tag) => get(`attempts:${tag}`) ?? 0;
const noMarkers = () => assert.deepEqual([...store.keys()].filter((k) => k.startsWith('running:')), [], 'no running marker is left');

const outcome = (o = {}) => ({ ok: true, exitCode: 0, timedOut: false, stoppedBy: null, seconds: 60, output: 'RESULT: uploaded 3 files', log: 'run.log', ...o });
const failed = (o = {}) => outcome({ ok: false, exitCode: 1, output: 'RESULT: build failed', ...o });
const staleLock = () => failed({ output: 'error: stale lock /var/lib/dnf/rpm.lock\nRESULT: build failed' });
const appExit = () => failed({ exitCode: -1, stoppedBy: 'app-exit' });
const cutOff = () => { throw new Error('the host task Release Linux (run 41) was cut off when the app closed'); };

async function begin(run) {
  globalThis.__yawble = run;
  (await import(pathToFileURL(path.join(dir, 'node_modules', 'yawble', 'index.js')).href)).__begin();
}

async function watch(hostTask, { testRun = false, file = 'main.js' } = {}) {
  const run = { settings: Settings, test: testRun, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
  run.hostTask = async (name, options) => { run.hostTaskCalls++; return hostTask(name, options); };
  await begin(run);
  try {
    await import(`${pathToFileURL(path.join(dir, file)).href}?run=${++runNo}`);
  } catch (e) {
    run.error = e;
  }
  return run;
}

/** A run the app's restart kills while the host task builds: it never comes back. */
async function killedRun() {
  let called;
  const started = new Promise((resolve) => { called = resolve; });
  const run = { settings: Settings, test: false, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
  run.hostTask = () => { run.hostTaskCalls++; called(); return new Promise(() => {}); };
  await begin(run);
  import(`${pathToFileURL(path.join(dir, 'main.js')).href}?run=${++runNo}`);
  await started;
  assert.ok(store.has(`running:${Tag}`), 'the marker is set while the host task runs');
  return run;
}

const tryLine = (r) => r.logs.find((l) => /\(try \d+ of \d+\)/.test(l)) ?? '';
const tryNo = (r) => Number(/\(try (\d+) of/.exec(tryLine(r))?.[1] ?? NaN);

test('the build-machine sequence: restart, stale-lock failure, restart, restart, failure, failure ends at the right try', async () => {
  const k1 = await killedRun();
  assert.equal(tryNo(k1), 1);
  const f1 = await watch(staleLock);
  assert.equal(tryNo(f1), 1, 'the try after a restart is try 1 again');
  assert.match(String(f1.error?.message), /failed for .* \(exit 1\): RESULT: build failed/);
  assert.equal(attempts(), 1);
  assert.equal(get(`cutShort:${Tag}`), undefined);
  const k2 = await killedRun();
  assert.equal(tryNo(k2), 2);
  const k3 = await killedRun();
  assert.equal(tryNo(k3), 2, 'the first restart after a real outcome is free');
  const f2 = await watch(() => failed());
  assert.equal(tryNo(f2), 2, 'the second restart in a row is free too');
  assert.equal(attempts(), 2);
  const f3 = await watch(() => failed());
  assert.equal(tryNo(f3), 3);
  assert.equal(attempts(), 3);
  const g = await watch(() => assert.fail('no host task after gave-up'));
  assert.equal(g.outputs.at(-1).state, 'gave-up');
  assert.equal(g.outputs.at(-1).attempts, 3);
  noMarkers();
});

test('the build-machine sequence with three restarts in a row: the third counts', async () => {
  await killedRun();
  await watch(staleLock); // try 1
  await killedRun(); // try 2, free
  await killedRun(); // try 2 again, free
  const k = await killedRun(); // try 2 again; this one will count
  assert.equal(tryNo(k), 2);
  const f = await watch(() => failed());
  assert.ok(f.logs.some((l) => l.includes('3 tries in a row were cut short, so this one counts')), f.logs.join('\n'));
  assert.equal(tryNo(f), 3);
  assert.equal(attempts(), 3);
  assert.equal((await watch(() => assert.fail('no host task'))).outputs.at(-1).state, 'gave-up');
});

test('a marker, cut-short count and attempts for an older tag do not touch a new tag', async () => {
  put(`running:${OldTag}`, { try: 2, at: '2026-12-01T10:00:00Z' });
  put(`cutShort:${OldTag}`, 2);
  put(`attempts:${OldTag}`, 2);
  const r = await watch(() => failed());
  assert.equal(tryNo(r), 1);
  assert.equal(attempts(), 1);
  assert.equal(r.logs.some((l) => l.includes('cut short')), false, r.logs.join('\n'));
  assert.equal(get(`cutShort:${Tag}`), undefined);
  // The older tag's values are left as they were.
  assert.deepEqual(get(`running:${OldTag}`), { try: 2, at: '2026-12-01T10:00:00Z' });
  assert.equal(get(`cutShort:${OldTag}`), 2);
  assert.equal(attempts(OldTag), 2);
  // And a cut-short run of the new tag starts its own in-a-row count at 1.
  const c = await watch(appExit);
  assert.deepEqual(c.outputs.at(-1), { state: 'cut-short', tag: Tag, attempts: 1, cutShortInARow: 1 });
});

test('a new tag after the old one was cut short: the old marker is not given back on the new tag', async () => {
  newest = release(OldTag);
  await killedRun().catch(() => {}); // killedRun asserts on Tag's marker; check the old one instead
  assert.ok(store.has(`running:${OldTag}`));
  newest = release(Tag);
  const r = await watch(() => outcome());
  assert.equal(r.error, undefined);
  assert.equal(tryNo(r), 1);
  assert.equal(r.logs.some((l) => l.includes('cut short')), false, r.logs.join('\n'));
  assert.equal(attempts(OldTag), 1, 'the old tag keeps its own count');
});

// Each wrong-type value, then the app keeps restarting the host task (app-exit) or keeps failing: the watcher must not
// crash and must reach gave-up within a bounded number of runs.
const Wrong = ['garbage', '', '2x', null, true, false, {}, [], [1], { try: 'x' }, 0, -1, 1.5, '-1', 'NaN', 1e308];

async function untilGaveUp(hostTask, limit = 15) {
  for (let i = 1; i <= limit; i++) {
    const r = await watch(hostTask);
    if (r.error && !/failed for/.test(r.error.message)) throw new Error(`run ${i} crashed: ${r.error.stack}`);
    if (r.outputs.at(-1)?.state === 'gave-up') return i;
  }
  return Infinity;
}

for (const key of ['cutShort', 'running', 'attempts']) {
  for (const v of Wrong) {
    test(`a saved ${key} of ${JSON.stringify(v)}: no crash, a restart loop still ends in gave-up`, async () => {
      put(`${key}:${Tag}`, v);
      const n = await untilGaveUp(appExit);
      assert.ok(n <= 10, `gave up after ${n} runs`);
      noMarkers();
    });
    test(`a saved ${key} of ${JSON.stringify(v)}: no crash, real failures still end in gave-up`, async () => {
      put(`${key}:${Tag}`, v);
      const n = await untilGaveUp(() => failed());
      assert.ok(n <= 6, `gave up after ${n} runs`);
      noMarkers();
    });
  }
}

for (const key of ['connection', 'person', 'lastReason', 'partial']) {
  test(`a saved ${key} of a wrong type: no crash, an outage that never ends still ends in gave-up`, async () => {
    for (const v of Wrong) {
      store = new Map();
      put(`${key}:${Tag}`, v);
      const n = await untilGaveUp(() => failed({ exitCode: 6, output: 'RESULT: no connection' }));
      // Clean start: 6 free + 3 counted, gave-up on run 10.
      assert.ok(n <= 10, `${JSON.stringify(v)}: gave up after ${n} runs`);
      noMarkers();
    }
  });
}

test('a saved noAnswer of a wrong type: no crash, and the person is told once', async () => {
  const answers = globalThis.fetch;
  try {
    globalThis.fetch = async () => ({ ok: false, status: 502, json: async () => ({}) });
    for (const v of ['garbage', {}, [], -1, 1.5]) {
      store = new Map();
      put('noAnswer', v);
      const reports = [];
      for (let i = 0; i < 15; i++) {
        const r = await watch(() => assert.fail('no host task'));
        assert.equal(r.error, undefined);
        reports.push(...r.reports);
      }
      assert.equal(reports.length, 1, JSON.stringify(v));
    }
  } finally { globalThis.fetch = answers; }
});

test('a saved cutShort of a wrong type gives at most one extra free try in a restart loop', async () => {
  for (const v of ['garbage', {}, [], 'NaN']) {
    store = new Map();
    put(`cutShort:${Tag}`, v);
    const n = await untilGaveUp(appExit);
    // Clean start: 2 free + 3 counted, gave-up on run 6. A garbage count is read as not-a-number once, then deleted.
    assert.ok(n <= 7, `${JSON.stringify(v)}: gave up after ${n} runs`);
  }
});

test('no marker after any normal end, also with a marker left from a cut-short run', async () => {
  const ends = {
    success: () => outcome(),
    failure: () => failed(),
    timeout: () => failed({ timedOut: true, exitCode: -1 }),
    person: () => failed({ exitCode: -1, stoppedBy: 'person' }),
    appExit,
    cutOff,
    declined: () => { throw new Error('the person declined the host task Release Linux'); },
    waiting: () => { throw new Error('the host task Release Linux is already waiting for a yes'); },
  };
  for (const [name, h] of Object.entries(ends)) {
    for (const leftover of [false, true]) {
      store = new Map();
      if (leftover) { put(`running:${Tag}`, { try: 1, at: 'x' }); put(`attempts:${Tag}`, 1); }
      const r = await watch(h);
      assert.equal(r.hostTaskCalls, 1, name);
      assert.equal(store.has(`running:${Tag}`), false, `${name} (leftover ${leftover}) left a marker`);
    }
  }
  // Ends that never reach the host task: done, gave-up, a person already asked, and a Test run.
  for (const [name, prep] of Object.entries({
    done: () => { newest = release(Tag, LinuxFiles); },
    // The marker's try is given back, so gave-up needs one try more than the three allowed.
    gaveUp: () => { put(`attempts:${Tag}`, 4); put(`running:${Tag}`, { try: 4, at: 'x' }); },
    needsPerson: () => put(`person:${Tag}`, '[]'),
  })) {
    store = new Map(); newest = release(Tag);
    put(`running:${Tag}`, { try: 3, at: 'x' });
    prep();
    const r = await watch(() => outcome());
    assert.equal(r.error, undefined, `${name}: ${r.error?.stack}`);
    assert.equal(r.hostTaskCalls, 0, `${name} runs nothing`);
    assert.equal(store.has(`running:${Tag}`), false, `${name} left a marker`);
  }
  // A partial release reaches the host task, and leaves no marker either.
  for (const h of [() => outcome(), () => failed(), () => failed({ exitCode: 3 }), () => failed({ exitCode: 6 }), appExit, cutOff]) {
    store = new Map(); newest = release(Tag, LinuxFiles.slice(0, 1));
    put(`running:${Tag}`, { try: 1, at: 'x' }); put(`attempts:${Tag}`, 1);
    const r = await watch(h);
    assert.equal(r.hostTaskCalls, 1, 'a partial release runs the host task');
    noMarkers();
  }
  store = new Map(); newest = release(Tag);
  const t = await watch(() => outcome(), { testRun: true });
  assert.equal(t.outputs.at(-1).state, 'test');
  noMarkers();
});

test('Test mode: the same output and saved values as before the change', { skip: !existsSync(path.join(dir, 'old.js')) && 'RW_OLD_MAIN not set' }, async () => {
  for (const h of [() => outcome(), () => failed(), appExit]) {
    const runs = {};
    for (const file of ['old.js', 'main.js']) {
      store = new Map();
      const r = await watch(h, { testRun: true, file });
      runs[file] = { outputs: r.outputs, error: r.error?.message, calls: r.hostTaskCalls, saved: Object.fromEntries(store), logs: r.logs, reports: r.reports };
    }
    assert.deepEqual(runs['main.js'], runs['old.js']);
  }
});

test('success path unchanged against the version before the change', { skip: !existsSync(path.join(dir, 'old.js')) && 'RW_OLD_MAIN not set' }, async () => {
  for (const h of [() => outcome(), () => failed(), () => failed({ timedOut: true }), () => failed({ stoppedBy: 'person' })]) {
    const runs = {};
    for (const file of ['old.js', 'main.js']) {
      store = new Map();
      const r = await watch(h, { file });
      runs[file] = { outputs: r.outputs, error: r.error?.message, calls: r.hostTaskCalls, saved: Object.fromEntries(store), logs: r.logs, reports: r.reports };
    }
    assert.deepEqual(runs['main.js'], runs['old.js']);
  }
});
