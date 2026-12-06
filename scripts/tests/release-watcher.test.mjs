// The release watcher's counting of tries (scripts/release-watcher/main.js): a try the app's restart cut short does not
// count, up to 2 in a row. main.js runs against a stand-in 'yawble' module (saved values in memory, a fake host task)
// and a fake GitHub fetch: no app, no network, no real release.
// Run: node --test scripts/tests/release-watcher.test.mjs
import assert from 'node:assert/strict';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { after, beforeEach, test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';

const here = path.dirname(fileURLToPath(import.meta.url));
const dir = mkdtempSync(path.join(os.tmpdir(), 'release-watcher-test-'));
after(() => rmSync(dir, { recursive: true, force: true }));

// main.js beside a node_modules/yawble that reads the run from globalThis.__yawble.
writeFileSync(path.join(dir, 'package.json'), '{"type":"module"}');
copyFileSync(path.join(here, '..', 'release-watcher', 'main.js'), path.join(dir, 'main.js'));
mkdirSync(path.join(dir, 'node_modules', 'yawble'), { recursive: true });
writeFileSync(path.join(dir, 'node_modules', 'yawble', 'package.json'), '{"name":"yawble","type":"module","main":"index.js"}');
writeFileSync(path.join(dir, 'node_modules', 'yawble', 'index.js'), `
const run = () => globalThis.__yawble;
export let settings = {};
export let test = false;
export function __begin() { settings = Object.freeze({ ...run().settings }); test = run().test === true; }
export const saved = {
  get(name, fallback) { return run().saved.has(name) ? structuredClone(run().saved.get(name)) : fallback; },
  async set(name, value) { if (value === undefined || value === null) run().saved.delete(name); else run().saved.set(name, structuredClone(value)); },
};
export function log(...parts) { run().logs.push(parts.join(' ')); }
export async function output(value) { run().outputs.push(value); }
export async function report(text) { run().reports.push(String(text)); }
export function hostTask(name) { return { run: (options) => run().hostTask(name, options) }; }
`);

const Tag = 'v2026.12.05.1';
const Settings = { platform: 'linux', task: 'Release Linux', maxAttempts: 3 };
let store;
let runNo = 0;

beforeEach(() => { store = new Map(); });

globalThis.fetch = async () => ({
  ok: true,
  status: 200,
  json: async () => [{ tag_name: Tag, draft: false, prerelease: false, published_at: '2026-12-05T10:00:00Z', assets: [{ name: 'Yawble-2026.12.05.1-win-x64.exe' }] }],
});

const outcome = (o = {}) => ({ ok: true, exitCode: 0, timedOut: false, stoppedBy: null, seconds: 60, output: 'RESULT: uploaded 3 files', log: 'run.log', ...o });
const failed = (o = {}) => outcome({ ok: false, exitCode: 1, output: 'RESULT: build failed', ...o });
const cutOffRefusal = () => { throw new Error('the host task Release Linux (run 41) was cut off when the app closed'); };

/** One run of the watcher; hostTask is what the fake host task does. Resolves with what the run did. */
async function watch(hostTask, { testRun = false } = {}) {
  const run = { settings: Settings, test: testRun, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
  run.hostTask = async (name, options) => { run.hostTaskCalls++; return hostTask(name, options); };
  globalThis.__yawble = run;
  (await import(pathToFileURL(path.join(dir, 'node_modules', 'yawble', 'index.js')).href)).__begin();
  try {
    await import(`${pathToFileURL(path.join(dir, 'main.js')).href}?run=${++runNo}`);
  } catch (e) {
    run.error = e;
  }
  return run;
}

/** A run the app's restart kills while its host task is building: it never comes back. */
async function killedRun() {
  let called;
  const started = new Promise((resolve) => { called = resolve; });
  const run = { settings: Settings, test: false, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
  run.hostTask = () => { run.hostTaskCalls++; called(); return new Promise(() => {}); };
  globalThis.__yawble = run;
  (await import(pathToFileURL(path.join(dir, 'node_modules', 'yawble', 'index.js')).href)).__begin();
  import(`${pathToFileURL(path.join(dir, 'main.js')).href}?run=${++runNo}`);
  await started;
  assert.ok(store.has(`running:${Tag}`), 'the marker is set while the host task runs');
  return run;
}

const attempts = () => store.get(`attempts:${Tag}`) ?? 0;
const noMarker = () => assert.equal(store.has(`running:${Tag}`), false, 'no running marker is left');

test('a run the restart cut short (marker left set) does not use up a try', async () => {
  await killedRun();
  assert.equal(attempts(), 1);
  const r = await watch(() => outcome());
  assert.equal(r.error, undefined);
  assert.equal(r.outputs.at(-1).state, 'ran');
  assert.ok(r.logs.some((l) => l.includes('cut short') && l.includes('does not count')), r.logs.join('\n'));
  assert.ok(r.logs.some((l) => l.includes('(try 1 of 3)')), 'the try after the restart is try 1 again');
  noMarker();
});

test('two cut-short tries in a row are free, the third counts', async () => {
  await killedRun();
  await killedRun();
  await killedRun();
  // Each later run gave the previous try back while free: 1st and 2nd free, 3rd counts.
  const r = await watch(() => failed());
  assert.ok(r.logs.some((l) => l.includes('3 tries in a row were cut short, so this one counts')), r.logs.join('\n'));
  assert.ok(r.logs.some((l) => l.includes('(try 2 of 3)')), r.logs.join('\n'));
  assert.equal(attempts(), 2);
});

test('a restart then a real failure counts normally and starts the in-a-row count again', async () => {
  await killedRun();
  const r = await watch(() => failed());
  assert.match(String(r.error?.message), /failed for v2026\.12\.05\.1 \(exit 1\)/);
  assert.equal(attempts(), 1, 'the failed try counts, the cut-short one does not');
  assert.equal(store.has(`cutShort:${Tag}`), false, 'the in-a-row count is reset');
  noMarker();
  // Two more restarts are free again.
  await killedRun();
  await killedRun();
  await watch(() => failed());
  assert.equal(attempts(), 2);
});

test('the host task refused as cut off when the app closed: not a try, and the run does not fail', async () => {
  const r = await watch(cutOffRefusal);
  assert.equal(r.error, undefined);
  assert.deepEqual(r.outputs.at(-1), { state: 'cut-short', tag: Tag, attempts: 0, cutShortInARow: 1 });
  assert.equal(attempts(), 0);
  noMarker();
});

test("an outcome stoppedBy 'app-exit': not a try, and the run does not fail", async () => {
  const r = await watch(() => failed({ exitCode: -1, stoppedBy: 'app-exit' }));
  assert.equal(r.error, undefined);
  assert.equal(r.outputs.at(-1).state, 'cut-short');
  assert.equal(attempts(), 0);
  noMarker();
});

test('the cut-off refusal and app-exit share the 2-in-a-row limit; the third counts', async () => {
  await watch(cutOffRefusal);
  await watch(() => failed({ stoppedBy: 'app-exit' }));
  const r = await watch(cutOffRefusal);
  assert.deepEqual(r.outputs.at(-1), { state: 'cut-short', tag: Tag, attempts: 1, cutShortInARow: 3 });
  assert.equal(attempts(), 1);
});

test("a failure stoppedBy 'person' counts", async () => {
  const r = await watch(() => failed({ exitCode: -1, stoppedBy: 'person' }));
  assert.ok(r.error);
  assert.equal(attempts(), 1);
  noMarker();
});

test('a timeout counts', async () => {
  const r = await watch(() => failed({ timedOut: true, stoppedBy: 'timeout' }));
  assert.match(String(r.error?.message), /timed out/);
  assert.equal(attempts(), 1);
});

test('other refusals keep counting the try and fail the run', async () => {
  const r = await watch(() => { throw new Error('the person declined the host task Release Linux'); });
  assert.match(String(r.error?.message), /declined/);
  assert.equal(attempts(), 1);
  noMarker();
});

test('success reports the release and clears the marker', async () => {
  const r = await watch(() => outcome());
  assert.equal(r.error, undefined);
  assert.deepEqual(r.outputs.at(-1), { state: 'ran', tag: Tag, result: 'RESULT: uploaded 3 files', seconds: 60, log: 'run.log' });
  assert.deepEqual(r.reports, ['Released 2026.12.05.1 for Linux']);
  noMarker();
});

test('a Test run runs nothing and leaves no marker', async () => {
  const r = await watch(() => null, { testRun: true });
  assert.deepEqual(r.outputs.at(-1), { state: 'test', tag: Tag, wouldRun: 'Release Linux' });
  noMarker();
});

test('gave-up is still reached after maxAttempts real failures, also with free restarts between them', async () => {
  await killedRun();
  await watch(() => failed());
  await killedRun();
  await watch(() => failed());
  await watch(() => failed());
  assert.equal(attempts(), 3);
  const r = await watch(() => { throw new Error('must not run'); });
  assert.equal(r.hostTaskCalls, 0);
  assert.deepEqual(r.outputs.at(-1), { state: 'gave-up', tag: Tag, attempts: 3 });
  assert.deepEqual(r.reports, ['Gave up on 2026.12.05.1 for Linux after 3 tries; left for a person']);
  noMarker();
});

test('a restart loop still ends in gave-up', async () => {
  // Tries 1 and 2 are given back, from the third cut-short in a row they count: the fifth killed run is try 3.
  for (let i = 0; i < 5; i++) await killedRun();
  const r = await watch(() => { throw new Error('must not run'); });
  assert.equal(r.outputs.at(-1).state, 'gave-up');
  assert.equal(r.hostTaskCalls, 0);
  noMarker();
});

test('a marker from a run killed between setting it and counting the try gives back nothing extra', async () => {
  store.set(`attempts:${Tag}`, 1);
  store.set(`running:${Tag}`, { try: 2, at: '2026-12-05T10:00:00Z' }); // attempts not yet raised to 2
  const r = await watch(() => failed());
  assert.ok(r.logs.some((l) => l.includes('(try 2 of 3)')), r.logs.join('\n'));
  assert.equal(attempts(), 2);
});
