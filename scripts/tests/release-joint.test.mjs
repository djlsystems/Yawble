// The release watcher (scripts/release-watcher/main.js) driving the REAL scripts/release-platform.mjs run(), over fakes:
// a fake GitHub that both the watcher's own look and the script's gh calls read, fake gh, git, npm, a build, a smoke
// check and a clock (the script's injected wait). No network, no real gh, no release, nothing really waits.
// What it covers that neither side's own tests do: an outage during the biggest file (the .dmg on macOS, the .tar.gz on
// Linux) and what the next watcher look makes of the partial release; a big file that shows up after the task failed;
// a half-sent file that never completes (the real RESULT text reaches the person); a missing digest, late and at once;
// a build record of another commit. The watcher counts tries and reports; the script uploads.
// Run: node --test scripts/tests/release-joint.test.mjs
import assert from 'node:assert/strict';
import { createHash, generateKeyPairSync, randomBytes } from 'node:crypto';
import { copyFileSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { run, sumsText } from '../release-platform.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));

// ---- the watcher: main.js beside a stand-in 'yawble' module that reads the run from globalThis.__yawble ----

const watcherDir = mkdtempSync(path.join(os.tmpdir(), 'release-joint-watcher-'));
after(() => rmSync(watcherDir, { recursive: true, force: true }));
writeFileSync(path.join(watcherDir, 'package.json'), '{"type":"module"}');
copyFileSync(path.join(here, '..', 'release-watcher', 'main.js'), path.join(watcherDir, 'main.js'));
mkdirSync(path.join(watcherDir, 'node_modules', 'yawble'), { recursive: true });
writeFileSync(path.join(watcherDir, 'node_modules', 'yawble', 'package.json'), '{"name":"yawble","type":"module","main":"index.js"}');
writeFileSync(path.join(watcherDir, 'node_modules', 'yawble', 'index.js'), `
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

// ---- the fake world: one release on a fake GitHub, and the computer that builds ----

const V = '2026.12.01.2';
const Tag = `v${V}`;
const Commit = 'c0ffee0000000000000000000000000000000001';
const OtherCommit = 'badc0de000000000000000000000000000000002';
const Token = randomBytes(30).toString('base64').replace(/[+/=]/g, 'A');
const DownMsg = 'Post "https://uploads.github.com/x": dial tcp: lookup uploads.github.com: no such host';
const down = (extra = {}) => ({ status: 1, stdout: '', stderr: `${DownMsg} (token ${Token})`, ...extra });
const sum = (xs) => xs.reduce((a, b) => a + b, 0);
const digestOf = (file) => `sha256:${createHash('sha256').update(readFileSync(file)).digest('hex')}`;
const PlatformName = { linux: 'Linux', mac: 'macOS' };
const Big = { linux: `yawble-${V}-linux-x64.tar.gz`, mac: `Yawble-${V}-mac-arm64.dmg` };
const Files = {
  linux: [Big.linux, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'],
  mac: [Big.mac, `Yawble-${V}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig'],
};
const WipingCall = /^git (checkout|clean)|^node |^npm |^codesign|^xcrun|^tar /;

function newWorld(plat) {
  const home = mkdtempSync(path.join(os.tmpdir(), 'rj-home-'));
  const config = path.join(home, '.config', 'yawble-release');
  mkdirSync(config, { recursive: true });
  const tmp = path.join(home, 'tmp');
  mkdirSync(tmp);
  const shortTmp = path.join(home, 'short').split(path.sep).join('/');
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const spki = publicKey.export({ format: 'der', type: 'spki' }).toString('base64');
  writeFileSync(path.join(config, 'release-signing.pem'), privateKey.export({ format: 'pem', type: 'pkcs8' }));
  if (plat === 'mac') {
    const p8 = path.join(config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
  }
  // GitHub's files of the release: a Windows installer and the other platform's checksum list are always there.
  const state = { assets: ['SHA256SUMS', `Yawble-Setup-${V}-x64.exe`].map((name) => ({ name, size: 10, state: 'uploaded' })), uploads: [], calls: [], waits: [], out: null, hook: null };
  const cmd = (program, args, opts = {}) => {
    const { cwd } = opts;
    state.calls.push([program, ...args].join(' '));
    if (program === 'xvfb-run') {
      if (args[0] === '--help') return { status: 0, stdout: '' };
      let i = 0;
      while (args[i]?.startsWith('-')) i += args[i] === '-s' ? 2 : 1;
      return cmd(args[i], args.slice(i + 1), opts);
    }
    if (args[0] === '--version') return { status: 0, stdout: program === 'node' ? 'v22.22.0' : `${program} 1.0` };
    if (program === 'xcrun') return { status: 0, stdout: '{"history":[]}' };
    if (program === 'codesign') return { status: 0, stdout: '' };
    if (program === 'tar') {
      const into = args[args.indexOf('-C') + 1];
      mkdirSync(path.join(into, `yawble-${V}-linux-x64`), { recursive: true });
      writeFileSync(path.join(into, `yawble-${V}-linux-x64`, 'yawble'), 'app');
      return { status: 0, stdout: '' };
    }
    if (/[\\/](yawble|Yawble)$/.test(program)) return { status: 124, stdout: '', timedOut: true }; // started, then stopped
    if (program === 'node' && args[0]?.endsWith('smoke-installed.mjs')) return { status: 0, stdout: '' };
    if (program === 'gh') {
      const hooked = state.hook?.(args, state);
      if (hooked) return hooked;
      if (args[0] === 'auth') return { status: 0, stdout: 'Logged in' };
      if (args[1] === 'list') return { status: 0, stdout: JSON.stringify([{ tagName: Tag, publishedAt: '2026-12-01T04:29:41Z', isDraft: false, isPrerelease: false }]) };
      if (args[0] === 'api') return { status: 0, stdout: JSON.stringify({ assets: state.assets }) };
      if (args[1] === 'upload') {
        const f = args[3];
        state.uploads.push(path.basename(f));
        state.assets.push({ name: path.basename(f), size: readFileSync(f).length, state: 'uploaded', digest: digestOf(f) });
        return { status: 0, stdout: '' };
      }
    }
    if (program === 'git') {
      if (args[0] === 'clone') {
        const dir = args[2];
        mkdirSync(path.join(dir, '.git'), { recursive: true });
        mkdirSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates'), { recursive: true });
        writeFileSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), `PinnedKeys =\n    [\n        "${spki}",\n    ];`);
        return { status: 0, stdout: '' };
      }
      if (args[0] === 'merge-base') return { status: 0, stdout: '' };
      if (args[0] === 'rev-parse') return { status: 0, stdout: `${Commit}\n` };
      if (args[0] === 'ls-remote') return { status: 0, stdout: `${Commit}\trefs/tags/${Tag}\n` };
      if (args[0] === 'show') return { status: 0, stdout: readFileSync(path.join(cwd, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), 'utf8') };
      return { status: 0, stdout: '' };
    }
    if (program === 'npm') return { status: 0, stdout: '' };
    if (program === 'node') { // packaging/build.mjs
      const out = path.join(cwd, 'artifacts', 'installers', plat === 'linux' ? 'linux-x64' : 'osx-arm64');
      mkdirSync(out, { recursive: true });
      state.out = out;
      const names = plat === 'linux' ? [Big.linux] : [Big.mac, `Yawble-${V}-mac-arm64.zip`];
      if (plat === 'mac') {
        mkdirSync(path.join(out, 'mac-arm64', 'Yawble.app', 'Contents', 'MacOS'), { recursive: true });
        writeFileSync(path.join(out, 'mac-arm64', 'Yawble.app', 'Contents', 'MacOS', 'Yawble'), 'app');
      }
      for (const n of names) writeFileSync(path.join(out, n), `built ${n}`);
      writeFileSync(path.join(out, plat === 'linux' ? 'SHA256SUMS-linux' : 'SHA256SUMS-mac'), sumsText(names.map((n) => path.join(out, n))));
      return { status: 0, stdout: '' };
    }
    throw new Error(`unexpected program ${program}`);
  };
  const lines = [];
  const owner = { pid: 7001, alive: (pid) => pid === 7001, startOf: () => 'Sat Dec 5 10:00:00 2026' };
  const opts = { cmd, home, platform: plat === 'linux' ? 'linux' : 'darwin', env: { PATH: '/usr/bin', GH_TOKEN: Token }, log: (l) => lines.push(l), nodeDir: '/opt/node/bin', tmp, shortTmp, owner, wait: async (ms) => { state.waits.push(ms); } };
  return { plat, home, config, state, opts, lines, big: Big[plat], files: Files[plat], done: () => rmSync(home, { recursive: true, force: true }) };
}

/** The files on the release that belong to this platform. */
const mineOf = (w) => w.state.assets.filter((a) => w.files.includes(a.name));
const assetOf = (w, name) => w.state.assets.find((a) => a.name === name);
/** The big file as the build on disk made it, listed as complete (what GitHub shows once its upload ends). */
const completeBig = (w) => {
  const file = path.join(w.state.out, w.big);
  return { name: w.big, size: readFileSync(file).length, state: 'uploaded', digest: digestOf(file) };
};
const snap = (out) => (existsSync(out) ? readdirSync(out).sort().filter((n) => statSync(path.join(out, n)).isFile()).map((n) => `${n}:${readFileSync(path.join(out, n)).toString('base64')}`).join('|') : 'none');

// ---- one watcher look: main.js with GitHub's list read from the fake release and the REAL script as the host task ----

let runNo = 0;
async function look(w, store, { maxAttempts = 3 } = {}) {
  const watcherRun = { settings: { platform: w.plat, task: 'Release', maxAttempts }, test: false, saved: store, logs: [], outputs: [], reports: [], hostTaskCalls: 0, hosts: [] };
  watcherRun.hostTask = async () => {
    watcherRun.hostTaskCalls++;
    w.lines.length = 0;
    w.state.waits.length = 0;
    const from = w.state.calls.length;
    const uploadsFrom = w.state.uploads.length;
    let code;
    try { code = await run(['--platform', w.plat], w.opts); } catch (e) { w.lines.push(`RESULT: failed: ${e.message}`); code = 1; }
    const host = { code, lines: [...w.lines], waits: [...w.state.waits], calls: w.state.calls.slice(from), uploads: w.state.uploads.slice(uploadsFrom) };
    watcherRun.hosts.push(host);
    return { ok: code === 0, exitCode: code, timedOut: false, stoppedBy: null, seconds: 1, output: host.lines.join('\n'), log: 'host.log' };
  };
  globalThis.fetch = async () => ({
    ok: true,
    status: 200,
    json: async () => [{ tag_name: Tag, draft: false, prerelease: false, published_at: '2026-12-01T04:29:41Z', assets: w.state.assets.map((a) => ({ name: a.name, state: a.state, size: a.size })) }],
  });
  globalThis.__yawble = watcherRun;
  (await import(pathToFileURL(path.join(watcherDir, 'node_modules', 'yawble', 'index.js')).href)).__begin();
  try { await import(`${pathToFileURL(path.join(watcherDir, 'main.js')).href}?run=${++runNo}`); } catch (e) { watcherRun.error = e; }
  return watcherRun;
}
const stateOf = (r) => r.outputs.at(-1)?.state;
const attemptsOf = (store) => store.get(`attempts:${Tag}`) ?? 0;
const noToken = (...things) => assert.ok(!JSON.stringify(things).includes(Token), 'the token is printed somewhere');
const noDeleteOrClobber = (w) => assert.ok(!w.state.calls.some((c) => /delete|--clobber/.test(c)), 'nothing is deleted or replaced on the release');

for (const plat of ['linux', 'mac']) {
  const Name = PlatformName[plat];

  test(`${plat}: an outage during the big file is no failed try; the next look finishes with only the missing files; reported once`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      let outage = false;
      let reads = 0;
      w.state.hook = (args, state) => {
        if (outage) return down();
        if (args[1] === 'upload' && args[3].endsWith(w.big)) { // the connection dies in the middle of the biggest file
          state.assets.push({ name: w.big, size: 3, state: 'starter' });
          outage = true;
          return { status: 124, stdout: '', stderr: '', timedOut: true };
        }
        if (args[0] === 'api' && state.completeAfter && ++reads === state.completeAfter) Object.assign(assetOf(w, w.big), completeBig(w)); // it completes by itself, as the .dmg did
        return undefined;
      };
      const first = await look(w, store);
      assert.equal(first.error, undefined, 'a connection failure is not a failed run');
      assert.equal(stateOf(first), 'connection-failed');
      assert.equal(first.hosts[0].code, 6);
      assert.equal(sum(first.hosts[0].waits), 15 * 60_000, 'one budget of about 15 minutes in all');
      assert.match(first.hosts[0].lines.at(-1), /^RESULT: .*the connection failed until the 15 minutes of waiting were up/);
      assert.equal(attemptsOf(store), 0, 'the try is given back');
      assert.deepEqual(first.reports, []);
      assert.deepEqual(mineOf(w).map((a) => [a.name, a.state]), [[w.big, 'starter']], 'only the half-sent file is on the release');
      noToken(first.logs, first.outputs, first.reports, first.hosts[0].lines);
      noDeleteOrClobber(w);
      const diskBefore = snap(w.state.out);

      outage = false; // the connection is back; the big file completes on GitHub a little later
      w.state.completeAfter = 4;
      const second = await look(w, store);
      assert.equal(second.error, undefined);
      assert.equal(stateOf(second), 'ran');
      assert.equal(second.hostTaskCalls, 1, 'a partial release starts the host task');
      assert.equal(second.hosts[0].code, 0);
      assert.deepEqual(second.hosts[0].uploads.sort(), w.files.filter((f) => f !== w.big).sort(), 'only the missing files were sent');
      assert.ok(!second.hosts[0].calls.some((c) => WipingCall.test(c)), second.hosts[0].calls.join('\n'));
      assert.equal(snap(w.state.out), diskBefore, 'the build on disk is the same, nothing signed again');
      assert.match(second.hosts[0].lines.at(-1), /^RESULT: finished v2026\.12\.01\.2: uploaded /);
      assert.deepEqual(second.reports, [`Released ${V} for ${Name}`]);
      assert.deepEqual(mineOf(w).map((a) => a.state), w.files.map(() => 'uploaded'));
      noDeleteOrClobber(w);

      const third = await look(w, store);
      assert.equal(third.hostTaskCalls, 0);
      assert.equal(stateOf(third), 'done');
      assert.deepEqual(third.reports, [], 'reported once');
    } finally { w.done(); }
  });

  test(`${plat}: a big file that shows up on GitHub after the task failed is finished from the same build, never rebuilt`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      let outage = false;
      w.state.hook = (args, state) => {
        if (outage) return down();
        if (args[1] === 'upload' && args[3].endsWith(w.big)) { outage = true; return { status: 124, stdout: '', stderr: '', timedOut: true }; } // nothing listed yet
        return undefined;
      };
      const first = await look(w, store);
      assert.equal(stateOf(first), 'connection-failed');
      assert.equal(first.hosts[0].code, 6);
      assert.deepEqual(mineOf(w), [], 'GitHub lists none of the files');
      assert.equal(attemptsOf(store), 0);
      const diskBefore = snap(w.state.out);

      outage = false;
      w.state.assets.push(completeBig(w)); // 86 seconds later, as on 2026-12-28
      const second = await look(w, store);
      assert.equal(second.error, undefined);
      assert.equal(stateOf(second), 'ran');
      assert.equal(second.hosts[0].code, 0);
      assert.deepEqual(second.hosts[0].uploads.sort(), w.files.filter((f) => f !== w.big).sort());
      assert.ok(!second.hosts[0].calls.some((c) => WipingCall.test(c)), second.hosts[0].calls.join('\n'));
      assert.equal(snap(w.state.out), diskBefore);
      assert.equal(w.state.calls.filter((c) => /^node packaging\/build\.mjs/.test(c)).length, 1, 'built once in all');
      assert.deepEqual(second.reports, [`Released ${V} for ${Name}`]);
    } finally { w.done(); }
  });

  test(`${plat}: a big file that arrives with another SHA-256 is not finished over: exit 3, one report, no more runs, nothing uploaded`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      let outage = false;
      w.state.hook = (args) => {
        if (outage) return down();
        if (args[1] === 'upload' && args[3].endsWith(w.big)) { outage = true; return { status: 124, stdout: '', stderr: '', timedOut: true }; }
        return undefined;
      };
      await look(w, store);
      outage = false;
      w.state.assets.push({ ...completeBig(w), digest: `sha256:${'7'.repeat(64)}` }); // another build's file
      const diskBefore = snap(w.state.out);
      const second = await look(w, store);
      assert.equal(second.error, undefined, 'not a failed run');
      assert.equal(stateOf(second), 'needs-person');
      assert.equal(second.hosts[0].code, 3);
      assert.deepEqual(second.hosts[0].uploads, []);
      assert.ok(!second.hosts[0].calls.some((c) => WipingCall.test(c)));
      assert.equal(snap(w.state.out), diskBefore);
      assert.equal(second.reports.length, 1);
      assert.match(second.reports[0], /needs a person: .*SHA-256 is sha256:7+/);
      for (let i = 0; i < 3; i++) {
        const again = await look(w, store);
        assert.equal(again.hostTaskCalls, 0, 'no endless tries');
        assert.deepEqual(again.reports, []);
        assert.equal(stateOf(again), 'needs-person');
      }
      assert.deepEqual(w.state.uploads.filter((n) => n !== w.big), [], 'nothing else was ever sent');
      noDeleteOrClobber(w);
    } finally { w.done(); }
  });

  test(`${plat}: a half-sent file that never completes: the real RESULT text reaches the person in the gave-up report, once`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      w.state.hook = (args, state) => {
        if (args[1] === 'upload' && args[3].endsWith(w.big) && !assetOf(w, w.big)) {
          state.assets.push({ name: w.big, size: 3, state: 'starter' }); // cut off, and it stays so
          return { status: 124, stdout: '', stderr: `cut (token ${Token})`, timedOut: true };
        }
        return undefined;
      };
      const looks = [];
      for (let i = 0; i < 12 && stateOf(looks.at(-1) ?? { outputs: [] }) !== 'gave-up'; i++) looks.push(await look(w, store));
      const hostRuns = looks.flatMap((l) => l.hosts);
      assert.equal(hostRuns.length, 9, '6 free tries of the connection, then the 3 that count');
      assert.ok(hostRuns.every((h) => h.code === 6));
      assert.ok(looks.slice(0, 9).every((l) => l.error === undefined && stateOf(l) === 'connection-failed' && l.reports.length === 0));
      const real = hostRuns.at(-1).lines.at(-1).replace(/^RESULT:\s*/, '');
      assert.ok(real.startsWith(`${w.big} on ${Tag} is still not complete (GitHub lists it as half-sent)`), real);
      assert.ok(real.includes('a person can delete that one unfinished file on the release page'), real);
      assert.equal(stateOf(looks.at(-1)), 'gave-up');
      assert.deepEqual(looks.at(-1).reports, [`Gave up on ${V} for ${Name} after 3 tries; left for a person. The last try: ${real}`]);
      const more = await look(w, store);
      assert.deepEqual(more.reports, [], 'said once');
      assert.equal(more.hostTaskCalls, 0);
      // The script built once, and every later run only waited: no clean, no second upload of the half-sent name.
      assert.equal(w.state.calls.filter((c) => /^node packaging\/build\.mjs/.test(c)).length, 1);
      assert.equal(w.state.calls.filter((c) => c.startsWith('git clean')).length, 1);
      assert.equal(w.state.calls.filter((c) => c.startsWith('gh release upload') && c.includes(w.big)).length, 1, 'the half-sent name is never sent again');
      assert.ok(hostRuns.every((h) => sum(h.waits) === 15 * 60_000));
      noDeleteOrClobber(w);
      noToken(looks.map((l) => [l.logs, l.outputs, l.reports]), hostRuns.map((h) => h.lines));
    } finally { w.done(); }
  });

  test(`${plat}: a digest that never comes after our own upload is exit 3 after the 15 minutes: one report, then the release is done and nothing runs again`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      w.state.hook = (args, state) => (args[0] === 'api' && state.uploads.length > 0
        ? { status: 0, stdout: JSON.stringify({ assets: state.assets.map(({ digest, ...rest }) => rest) }) }
        : undefined);
      const first = await look(w, store);
      assert.equal(first.error, undefined);
      assert.equal(first.hosts[0].code, 3);
      assert.equal(sum(first.hosts[0].waits), 15 * 60_000);
      assert.equal(stateOf(first), 'needs-person');
      assert.equal(first.reports.length, 1);
      assert.match(first.reports[0], /needs a person: .*gives no digest, so it cannot be checked/);
      assert.equal(attemptsOf(store), 1);
      for (let i = 0; i < 3; i++) {
        const again = await look(w, store);
        assert.equal(again.hostTaskCalls, 0, 'no endless tries');
        assert.deepEqual(again.reports, []);
        assert.equal(stateOf(again), 'done', 'every file is on the release now');
      }
      assert.equal(w.state.uploads.length, w.files.length);
      assert.equal(new Set(w.state.uploads).size, w.files.length, 'nothing sent twice');
    } finally { w.done(); }
  });

  test(`${plat}: a file with no digest BEFORE any upload is exit 3 at once; one report; the same files do not run again`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      assert.equal(stateOf(await look(w, store)), 'ran');
      w.state.assets = w.state.assets.filter((a) => a.name !== `${w.plat === 'linux' ? 'SHA256SUMS-linux' : 'SHA256SUMS-mac'}.sig`);
      const diskBefore = snap(w.state.out);
      const uploadsBefore = w.state.uploads.length;
      w.state.hook = (args, state) => (args[0] === 'api'
        ? { status: 0, stdout: JSON.stringify({ assets: state.assets.map((a) => (a.name === w.big ? { name: a.name, size: a.size, state: a.state } : a)) }) }
        : undefined);
      const second = await look(w, store);
      assert.equal(second.hosts[0].code, 3);
      assert.deepEqual(second.hosts[0].waits, [], 'at once, no waiting');
      assert.equal(w.state.uploads.length, uploadsBefore, 'nothing uploaded');
      assert.ok(!second.hosts[0].calls.some((c) => WipingCall.test(c)));
      assert.equal(snap(w.state.out), diskBefore);
      assert.match(second.hosts[0].lines.at(-1), /nothing was uploaded and nothing on disk was changed/);
      assert.equal(second.reports.length, 1);
      const third = await look(w, store);
      assert.equal(third.hostTaskCalls, 0);
      assert.deepEqual(third.reports, []);
    } finally { w.done(); }
  });

  test(`${plat}: a build record of another commit cannot finish a release: exit 3 naming it, one report, nothing uploaded or changed`, async () => {
    const w = newWorld(plat);
    const store = new Map();
    try {
      assert.equal(stateOf(await look(w, store)), 'ran');
      w.state.assets = w.state.assets.filter((a) => !a.name.endsWith('.sig'));
      const record = path.join(w.state.out, 'release-record.json');
      writeFileSync(record, JSON.stringify({ ...JSON.parse(readFileSync(record, 'utf8')), commit: OtherCommit }));
      const diskBefore = snap(w.state.out);
      const uploadsBefore = w.state.uploads.length;
      const second = await look(w, store);
      assert.equal(second.hosts[0].code, 3);
      assert.match(second.hosts[0].lines.at(-1), /the build record is for commit badc0de0+2, the tag is at c0ffee0+1 on origin/);
      assert.equal(w.state.uploads.length, uploadsBefore);
      assert.equal(snap(w.state.out), diskBefore);
      assert.ok(!second.hosts[0].calls.some((c) => WipingCall.test(c)));
      assert.equal(second.reports.length, 1);
      assert.equal((await look(w, store)).hostTaskCalls, 0);
    } finally { w.done(); }
  });
}
