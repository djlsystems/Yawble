// The release watcher (scripts/release-watcher/main.js): how it counts tries (one the app's restart cut short does not
// count, up to 2 in a row; one the connection ended does not, up to 6 per release), a release with only some of the
// files, one a person must look at, and GitHub not answering. main.js runs against a stand-in 'yawble' module (saved values in memory, a fake host task)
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
const Windows = { name: 'Yawble-2026.12.05.1-win-x64.exe' };
let store;
let runNo = 0;
let assets; // the release's files, as GitHub lists them
let github; // GitHub's answer to the watcher's own look
let settings;

const answers = async () => ({
  ok: true,
  status: 200,
  json: async () => [{ tag_name: Tag, draft: false, prerelease: false, published_at: '2026-12-05T10:00:00Z', assets }],
});
const httpError = (status) => async () => ({ ok: false, status, json: async () => ({}) });
const fetchThrows = (cause) => async () => { throw new TypeError('fetch failed', { cause: new Error(cause) }); };

beforeEach(() => { store = new Map(); assets = [Windows]; github = answers; settings = Settings; });
globalThis.fetch = (...args) => github(...args);

const outcome = (o = {}) => ({ ok: true, exitCode: 0, timedOut: false, stoppedBy: null, seconds: 60, output: 'RESULT: uploaded 3 files', log: 'run.log', ...o });
const failed = (o = {}) => outcome({ ok: false, exitCode: 1, output: 'RESULT: build failed', ...o });
const cutOffRefusal = () => { throw new Error('the host task Release Linux (run 41) was cut off when the app closed'); };

/** One run of the watcher; hostTask is what the fake host task does. Resolves with what the run did. */
async function watch(hostTask, { testRun = false } = {}) {
  const run = { settings, test: testRun, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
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
  const run = { settings, test: false, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0 };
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

// ---- a release with only some of the files, and one a person must look at ----

const V = Tag.slice(1);
const PlatformFiles = {
  mac: [`Yawble-${V}-mac-arm64.dmg`, `Yawble-${V}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig'],
  linux: [`yawble-${V}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'],
};
const SystemName = { mac: 'macOS', linux: 'Linux' };
const uploaded = (name, size = 10) => ({ name, state: 'uploaded', size });
const mustLook = () => failed({ exitCode: 3, output: 'building\nRESULT: SHA256SUMS differs: a person must look' });
const noConnection = () => failed({ exitCode: 6, output: 'RESULT: the connection failed for 15 minutes' });
const mustNotRun = () => { throw new Error('must not run'); };

for (const [platform, files] of Object.entries(PlatformFiles)) {
  const use = () => { settings = { ...Settings, platform }; };

  test(`${platform}: a release that lacks any one of its files runs the host task; one with all of them is done`, async () => {
    use();
    for (const lacking of files) {
      store = new Map();
      assets = [Windows, ...files.filter((f) => f !== lacking).map((f) => uploaded(f))];
      const r = await watch(() => outcome());
      assert.equal(r.error, undefined);
      assert.equal(r.hostTaskCalls, 1, `without ${lacking}`);
      assert.equal(r.outputs.at(-1).state, 'ran');
      assert.ok(r.logs.some((l) => l.includes(`missing or not complete: ${lacking}`) && l.includes('(try 1 of 3)')), r.logs.join('\n'));
      assert.equal(attempts(), 1);
      noMarker();
    }
    store = new Map();
    assets = [Windows, ...files.map((f) => uploaded(f))];
    const done = await watch(mustNotRun);
    assert.equal(done.hostTaskCalls, 0);
    assert.deepEqual(done.outputs.at(-1), { state: 'done', tag: Tag });
  });

  test(`${platform}: a file whose upload did not complete is not there; a file without a state is`, async () => {
    use();
    for (const state of ['starter', 'open']) {
      store = new Map();
      assets = files.map((f, i) => (i === 0 ? { name: f, state, size: 0 } : uploaded(f)));
      const r = await watch(() => outcome());
      assert.equal(r.hostTaskCalls, 1, state);
      assert.ok(r.logs.some((l) => l.includes(`missing or not complete: ${files[0]}`)), r.logs.join('\n'));
    }
    store = new Map();
    assets = files.map((name) => ({ name }));
    assert.equal((await watch(mustNotRun)).outputs.at(-1).state, 'done');
  });

  test(`${platform}: a file of its kind under another name is not done, as in release-platform.mjs`, async () => {
    use();
    const extra = platform === 'mac' ? 'Yawble-other-mac-x64.zip' : 'yawble-other-linux-x64.tar.gz';
    assets = [...files, extra].map((f) => uploaded(f));
    assert.equal((await watch(() => outcome())).hostTaskCalls, 1);
  });

  test(`${platform}: exit 3 is reported once and the host task does not run again until the files change`, async () => {
    use();
    assets = [Windows, uploaded(files[0])];
    const first = await watch(mustLook);
    assert.equal(first.error, undefined, 'not a failed script run');
    assert.equal(first.hostTaskCalls, 1);
    assert.equal(first.outputs.at(-1).state, 'needs-person');
    assert.deepEqual(first.reports, [`${V} for ${SystemName[platform]} needs a person: SHA256SUMS differs: a person must look`]);
    assert.equal(attempts(), 1);
    noMarker();
    // The same files, also in another order and with another platform's file beside them: nothing runs, nothing is said.
    assets = [uploaded(files[0]), Windows, { name: 'SHA256SUMS', state: 'uploaded', size: 5 }];
    const second = await watch(mustNotRun);
    assert.equal(second.hostTaskCalls, 0);
    assert.deepEqual(second.reports, []);
    assert.equal(second.outputs.at(-1).state, 'needs-person');
    // Each kind of change: another size, another state, a file gone, a file more.
    const saved = store;
    for (const changed of [[uploaded(files[0], 11)], [{ name: files[0], state: 'starter', size: 10 }], [], [uploaded(files[0]), uploaded(files[1])]]) {
      store = new Map(saved);
      assets = [Windows, ...changed];
      const r = await watch(() => outcome());
      assert.equal(r.hostTaskCalls, 1, JSON.stringify(changed));
      assert.equal(attempts(), 2, 'within the tries');
    }
  });
}

test('exit 3 on the last try stays with the person; changed files then end in gave-up, not in a fourth try', async () => {
  store.set(`attempts:${Tag}`, 2);
  assets = [uploaded(PlatformFiles.linux[0])];
  await watch(mustLook);
  assert.equal(attempts(), 3);
  assert.equal((await watch(mustNotRun)).outputs.at(-1).state, 'needs-person');
  assets = [uploaded(PlatformFiles.linux[0], 11)];
  const r = await watch(mustNotRun);
  assert.equal(r.outputs.at(-1).state, 'gave-up');
  assert.equal(r.reports.length, 1);
});

test('a partial: value an older watcher saved does not stop the finishing run', async () => {
  const name = PlatformFiles.linux[0];
  assets = [uploaded(name)];
  store.set(`partial:${Tag}`, `${Tag} has only some linux files (${name}); left for a person`);
  const r = await watch(() => outcome());
  assert.equal(r.hostTaskCalls, 1);
  assert.equal(r.outputs.at(-1).state, 'ran');
});

test('a partial release uses the same tries and cut-short rules', async () => {
  assets = [uploaded(PlatformFiles.linux[0])];
  await killedRun();
  const cut = await watch(cutOffRefusal);
  assert.deepEqual(cut.outputs.at(-1), { state: 'cut-short', tag: Tag, attempts: 0, cutShortInARow: 2 });
  for (let i = 1; i <= 3; i++) {
    assert.ok((await watch(() => failed())).error);
    assert.equal(attempts(), i);
  }
  assert.equal((await watch(mustNotRun)).outputs.at(-1).state, 'gave-up');
  noMarker();
});

test('a host task stopped or timed out is not read by its exit code', async () => {
  for (const exitCode of [3, 6]) {
    for (const o of [{ timedOut: true, stoppedBy: 'timeout' }, { stoppedBy: 'person' }]) {
      store = new Map();
      const r = await watch(() => failed({ exitCode, ...o }));
      assert.match(String(r.error?.message), /failed for/);
      assert.equal(attempts(), 1);
    }
  }
});

// ---- the connection ----

test('exit 6 gives the try back six times, then each counts, and gave-up carries the RESULT text', async () => {
  for (let i = 1; i <= 9; i++) {
    const r = await watch(noConnection);
    assert.equal(r.error, undefined, 'the run does not fail');
    assert.equal(r.outputs.at(-1).state, 'connection-failed');
    assert.equal(r.outputs.at(-1).connectionFailures, i);
    assert.equal(attempts(), Math.max(0, i - 6), `after ${i}`);
    assert.equal(r.outputs.at(-1).attempts, attempts());
    assert.deepEqual(r.reports, []);
    noMarker();
  }
  const r = await watch(mustNotRun);
  assert.equal(r.outputs.at(-1).state, 'gave-up');
  assert.deepEqual(r.reports, [`Gave up on ${V} for Linux after 3 tries; left for a person. The last try: the connection failed for 15 minutes`]);
  assert.deepEqual((await watch(mustNotRun)).reports, [], 'said once');
});

test('gave-up after a half-sent file names the file and what a person can do', async () => {
  const text = `yawble-${V}-linux-x64.tar.gz on ${Tag} is still not complete (GitHub lists it as half-sent) after 15 minutes of waiting; trying again later may work, or a person can delete that one unfinished file on the release page`;
  for (let i = 0; i < 9; i++) await watch(() => failed({ exitCode: 6, output: `waiting\nRESULT: ${text}\n` }));
  assert.deepEqual((await watch(mustNotRun)).reports, [`Gave up on ${V} for Linux after 3 tries; left for a person. The last try: ${text}`]);
});

test('gave-up after exit 6 without a RESULT text names the connection and the log', async () => {
  for (const output of ['uploading', 'RESULT: ', '', null]) {
    store = new Map();
    for (let i = 0; i < 9; i++) await watch(() => failed({ exitCode: 6, output }));
    assert.deepEqual((await watch(mustNotRun)).reports, [`Gave up on ${V} for Linux after 3 tries; left for a person. The last try: the connection to GitHub failed (see run.log)`], String(output));
  }
});

test('gave-up with a saved reason of a wrong type leaves it out', async () => {
  for (const v of [{}, { a: 1 }, [], ['x'], true, 7, '', ' ']) {
    store = new Map([[`attempts:${Tag}`, 3], [`lastReason:${Tag}`, v]]);
    const r = await watch(mustNotRun);
    assert.equal(r.error, undefined);
    assert.deepEqual(r.reports, [`Gave up on ${V} for Linux after 3 tries; left for a person`], JSON.stringify(v));
  }
});

test('gave-up does not show an old exit 6 text when the last try failed for another reason', async () => {
  for (let i = 0; i < 8; i++) await watch(noConnection);
  assert.equal(attempts(), 2);
  await watch(() => failed());
  assert.deepEqual((await watch(mustNotRun)).reports, [`Gave up on ${V} for Linux after 3 tries; left for a person`]);
});

test('the six are per release in all, not in a row; a successful run clears the count', async () => {
  for (let i = 0; i < 3; i++) await watch(noConnection);
  await watch(() => failed());
  for (let i = 0; i < 3; i++) await watch(noConnection);
  assert.equal(attempts(), 1);
  assert.equal(store.get(`connection:${Tag}`), 6);
  await watch(() => outcome());
  assert.equal(store.has(`connection:${Tag}`), false);
});

test('exit 6 mixed with restarts: each keeps its own rule, and it still ends in gave-up', async () => {
  await killedRun();
  await killedRun();
  await watch(noConnection); // gives back the second restart's try and its own
  assert.equal(attempts(), 0);
  assert.equal(store.has(`cutShort:${Tag}`), false, 'the host task ran to an outcome: restarts start again from none');
  await killedRun();
  const cut = await watch(cutOffRefusal);
  assert.deepEqual(cut.outputs.at(-1), { state: 'cut-short', tag: Tag, attempts: 0, cutShortInARow: 2 });
  assert.equal(store.get(`connection:${Tag}`), 1, 'a restart leaves the connection count');
  // A restart before every exit 6, for ever.
  let runs = 0;
  let last;
  do {
    last = await watch(runs % 2 === 0 ? cutOffRefusal : noConnection);
    runs++;
  } while (last.outputs.at(-1).state !== 'gave-up' && runs < 40);
  assert.ok(runs < 40, 'it ends');
  noMarker();
});

for (const [name, answer] of Object.entries({
  'HTTP 502': httpError(502),
  'a thrown fetch': fetchThrows('getaddrinfo ENOTFOUND api.github.com'),
  "the proxy's 502": fetchThrows('Proxy response (502) !== 200 when HTTP Tunneling'),
  'a time-out': async () => { throw new DOMException('The operation was aborted due to timeout', 'TimeoutError'); },
  'an answer cut off while it was read': async () => ({ ok: true, status: 200, json: async () => { throw new TypeError('terminated'); } }),
})) {
  test(`GitHub not reached (${name}): no try, no failed run, one report after 12 in a row; an answer starts again`, async () => {
    store.set(`attempts:${Tag}`, 1);
    const look = async (times) => {
      const reports = [];
      for (let i = 1; i <= times; i++) {
        const r = await watch(mustNotRun);
        assert.equal(r.error, undefined);
        assert.equal(r.outputs.at(-1).state, 'github-unreachable');
        assert.equal(r.outputs.at(-1).inARow, i);
        if (r.reports.length) reports.push([i, r.reports]);
      }
      return reports;
    };
    github = answer;
    const said = await look(14);
    assert.equal(said.length, 1);
    assert.equal(said[0][0], 12);
    assert.match(said[0][1][0], /^Cannot reach GitHub: 12 looks in a row/);
    assert.equal(attempts(), 1);
    github = answers;
    assert.equal((await watch(() => outcome())).outputs.at(-1).state, 'ran');
    assert.equal(store.has('noAnswer'), false);
    github = answer;
    assert.equal((await look(12)).length, 1, 'a new outage is said again');
  });
}

test('a 4xx fails the run as before, also from the proxy, and uses no try; from GitHub it is an answer', async () => {
  store.set('noAnswer', 5);
  github = fetchThrows('Proxy response (403) !== 200 when HTTP Tunneling');
  const p = await watch(mustNotRun);
  assert.match(String(p.error?.message), /could not ask GitHub .*Proxy response \(403\)/);
  github = httpError(404);
  const r = await watch(mustNotRun);
  assert.match(String(r.error?.message), /GitHub answered 404/);
  assert.equal(attempts(), 0);
  assert.equal(store.has('noAnswer'), false);
});
