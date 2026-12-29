// scripts/release-platform.mjs: the pure parts (which release, what it already has, checksums, the Linux signature)
// and whole runs against FAKES: a fake gh holding a release's files, fake git, npm and build.mjs that write files into
// a temp folder. Nothing real runs: no gh, no git, no network, no build.
// Run: node --test scripts/tests/release-platform.test.mjs
import assert from 'node:assert/strict';
import { generateKeyPairSync, randomBytes } from 'node:crypto';
import { EventEmitter } from 'node:events';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, utimesSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import { createHash } from 'node:crypto';
import {
  assetState, buildPath, ghFailureIsConnection, uploadLimitMs, checkSums, checksScratch, childOutput, compareTags, maskSecrets, parseLock, pickRelease, pinnedKeysFrom, releaseKeyFile, releaseLock, run, secretDir, secretValues, signatureValid, signSums, spawnCmd,
  sumsSignatureProblem, sumsText,
} from '../release-platform.mjs';

const rel = (tagName, publishedAt, extra = {}) => ({ tagName, publishedAt, isDraft: false, isPrerelease: false, ...extra });

test('the newest published release named like a release tag', () => {
  assert.deepEqual(pickRelease([rel('v2026.12.01.1', '2026-12-01T00:36:12Z'), rel('v2026.12.01.2', '2026-12-01T04:29:41Z')]), { tag: 'v2026.12.01.2', version: '2026.12.01.2' });
  assert.equal(pickRelease([rel('v2026.12.02.1', '2026-12-02T00:00:00Z', { isDraft: true }), rel('v2026.12.01.2', '2026-12-01T04:29:41Z')]).tag, 'v2026.12.01.2');
  assert.equal(pickRelease([rel('v2026.12.02.1', '2026-12-02T00:00:00Z', { isPrerelease: true })]), null);
  assert.equal(pickRelease([rel('nightly', '2026-12-03T00:00:00Z')]), null);
  assert.ok(compareTags('v2026.12.01.10', 'v2026.12.01.9') > 0);
});

test("what a release already has of a platform's files", () => {
  const v = '2026.12.01.2';
  const win = ['SHA256SUMS', `Yawble-Setup-${v}-x64.exe`];
  assert.equal(assetState('mac', v, win).state, 'none');
  assert.equal(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac']).state, 'partial'); // no .sig: Macs would not be offered it
  assert.equal(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig']).state, 'done');
  assert.deepEqual(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`]).missing, [`Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig']);
  assert.equal(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`]).state, 'partial');
  assert.equal(assetState('linux', v, [...win, `yawble-${v}-linux-x64.tar.gz`, 'SHA256SUMS-linux']).state, 'partial'); // no .sig: Linux users would be stranded
  assert.equal(assetState('linux', v, [...win, `yawble-${v}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig']).state, 'done');
  // The Mac's files do not count for Linux, nor the other way round.
  assert.equal(assetState('linux', v, ['SHA256SUMS-mac', `Yawble-${v}-mac-arm64.dmg`]).state, 'none');
});

test('checksum lists: written as sha256sum does, and checked file by file', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'rp-sums-'));
  try {
    writeFileSync(path.join(dir, 'a.tar.gz'), 'alpha');
    const text = sumsText([path.join(dir, 'a.tar.gz')]);
    assert.match(text, /^[0-9a-f]{64} {2}a\.tar\.gz\n$/);
    assert.deepEqual(checkSums(text, dir), []);
    writeFileSync(path.join(dir, 'a.tar.gz'), 'changed');
    assert.match(checkSums(text, dir)[0], /a\.tar\.gz: SHA-256/);
    assert.match(checkSums(text + `${'0'.repeat(64)}  gone.zip\n`, dir).at(-1), /listed but missing: gone\.zip/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('the Linux signature is ECDSA P-256 DER in base64, and only the pinned key verifies it', () => {
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const other = generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).publicKey;
  const spki = (k) => k.export({ format: 'der', type: 'spki' }).toString('base64');
  const sums = Buffer.from('abc  yawble-2026.12.01.2-linux-x64.tar.gz\n');
  const sig = signSums(sums, privateKey.export({ format: 'pem', type: 'pkcs8' }));
  assert.match(sig, /^[A-Za-z0-9+/=]+$/);
  assert.equal(signatureValid(sums, sig, [spki(publicKey)]), true);
  assert.equal(signatureValid(sums, sig, [spki(other)]), false);
  assert.equal(signatureValid(Buffer.from('changed'), sig, [spki(publicKey)]), false);
  const rsa = generateKeyPairSync('rsa', { modulusLength: 2048 }).privateKey.export({ format: 'pem', type: 'pkcs8' });
  assert.throws(() => signSums(sums, rsa), /EC P-256/);
});

test('the pinned keys are read from ReleaseSignature.cs', () => {
  const cs = readFileSync(new URL('../../core/src/Yawble.Core/Updates/ReleaseSignature.cs', import.meta.url), 'utf8');
  const keys = pinnedKeysFrom(cs);
  assert.ok(keys.length >= 1);
  assert.ok(keys.every((k) => k.startsWith('MFkw')));
});

// ---- whole runs against fakes ----

const digestOf = (file) => `sha256:${createHash('sha256').update(readFileSync(file)).digest('hex')}`;
const Commit = 'c0ffee0000000000000000000000000000000001';
const OtherCommit = 'badc0de000000000000000000000000000000002';
const OwnPid = 7001;
const OwnStart = 'Sat Dec 5 10:00:00 2026';

/** A fake world: a release with files, and fake gh / git / npm / node (build.mjs) that act on temp folders. */
function world({ platform = 'linux', assets = ['SHA256SUMS', 'Yawble-Setup-2026.12.01.2-x64.exe'], onMain = true, buildMakes = null,
  smokeOk = true, xvfb = true, asNode = 'app', codesign = 'ok', nodeVersion = 'v22.22.0', onSmoke = null, env = {}, notarytool = 'ok', ghFails = null, procs = {}, ghHook = null, gitHook = null } = {}) {
  const home = mkdtempSync(path.join(os.tmpdir(), 'rp-home-'));
  const config = path.join(home, '.config', 'yawble-release');
  mkdirSync(config, { recursive: true });
  const tmp = path.join(home, 'tmp'); // the run's temp root: the secrets folder is made (and must be gone) here
  mkdirSync(tmp);
  // Where a mac run's short smoke-check folder goes (a real run: /tmp), so no test writes to the host's /tmp.
  const shortTmp = path.join(home, 'short').split(path.sep).join('/');
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const spki = publicKey.export({ format: 'der', type: 'spki' }).toString('base64');
  const state = { assets: assets.map((name) => ({ name, size: 10, state: 'uploaded' })), uploads: [], calls: [], ghEnvs: [], otherEnvs: [], notaryKeySeen: [], waits: [] };
  const v = '2026.12.01.2';
  /** What a program got as the .p8: the file's text and modes while it ran. */
  const seeKey = (file) => {
    if (!file || !existsSync(file)) { state.notaryKeySeen.push(null); return; }
    state.notaryKeySeen.push({ file, text: readFileSync(file, 'utf8'), mode: statSync(file).mode & 0o777, dirMode: statSync(path.dirname(file)).mode & 0o777 });
  };
  const cmd = (program, args, opts = {}) => {
    const { cwd } = opts;
    state.calls.push([program, ...args].join(' '));
    (program === 'gh' ? state.ghEnvs : state.otherEnvs).push(opts.env ?? {});
    if (program === 'xvfb-run') {
      if (args[0] === '--help') return { status: xvfb ? 0 : 127, stdout: '' };
      let i = 0; // -a, -s '<server args>', then the program under the virtual display
      while (args[i]?.startsWith('-')) i += args[i] === '-s' ? 2 : 1;
      return cmd(args[i], args.slice(i + 1), opts);
    }
    if (args[0] === '--version') return { status: 0, stdout: program === 'node' ? nodeVersion : `${program} 1.0` };
    if (program === 'xcrun') {
      seeKey(args.includes('--key') ? args[args.indexOf('--key') + 1] : null);
      if (notarytool === 'hang') return { status: 124, stdout: '', timedOut: true };
      return notarytool === 'ok' ? { status: 0, stdout: '{"history":[]}' } : { status: 1, stdout: 'Error: HTTP status code: 401. Unable to authenticate.' };
    }
    if (program === 'codesign') return codesign === 'hang' ? { status: 124, stdout: '', timedOut: true } : { status: codesign === 'ok' ? 0 : 1, stdout: 'no identity found' };
    if (program === 'tar') {
      const into = args[args.indexOf('-C') + 1];
      mkdirSync(path.join(into, `yawble-${v}-linux-x64`), { recursive: true });
      writeFileSync(path.join(into, `yawble-${v}-linux-x64`, 'yawble'), 'app');
      return { status: 0, stdout: '' };
    }
    if (/[\\/](yawble|Yawble)$/.test(program)) {
      state.asNodeEnv = opts.env;
      if (asNode === 'node') return { status: 0, stdout: 'YAWBLE_RUN_AS_NODE_ACTIVE' };
      if (asNode === 'bad-option') return { status: 9, stdout: `${program}: bad option: --user-data-dir=/tmp/x` };
      return { status: 124, stdout: '', timedOut: true }; // the app started and was stopped after 20 s
    }
    if (program === 'node' && args[0]?.endsWith('smoke-installed.mjs')) { state.smokeEnv = opts.env; onSmoke?.(state.out); }
    if (program === 'node' && args[0]?.endsWith('smoke-installed.mjs')) return { status: smokeOk ? 0 : 1, stdout: '' };
    if (program === 'gh') {
      const hooked = ghHook?.(args, state, opts);
      if (hooked) return hooked;
      if (ghFails?.(args)) return { status: 1, stdout: `HTTP 404: Not Found (token ${opts.env?.GH_TOKEN ?? 'none'})` }; // a gh that echoes the token back
      if (args[0] === 'auth') return { status: 0, stdout: 'Logged in' };
      if (args[1] === 'list') return { status: 0, stdout: JSON.stringify([rel(`v${v}`, '2026-12-01T04:29:41Z'), rel('v2026.12.01.1', '2026-12-01T00:36:12Z')]) };
      if (args[0] === 'api') return { status: 0, stdout: JSON.stringify({ assets: state.assets }) };
      if (args[1] === 'upload') {
        for (const f of args.slice(3).filter((a) => !a.startsWith('--') && a !== 'djlsystems/Yawble')) {
          state.uploads.push(path.basename(f));
          state.assets.push({ name: path.basename(f), size: readFileSync(f).length, state: 'uploaded', digest: digestOf(f) });
        }
        return { status: 0, stdout: '' };
      }
    }
    if (program === 'git') {
      const hooked = gitHook?.(args, state);
      if (hooked) return hooked;
      if (args[0] === 'clone') {
        const dir = args[2];
        mkdirSync(path.join(dir, '.git'), { recursive: true });
        mkdirSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates'), { recursive: true });
        writeFileSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), `PinnedKeys =\n    [\n        "${spki}",\n    ];`);
        return { status: 0, stdout: '' };
      }
      if (args[0] === 'merge-base') return { status: onMain ? 0 : 1, stdout: '' };
      if (args[0] === 'rev-parse') return { status: 0, stdout: `${Commit}\n` };
      if (args[0] === 'ls-remote') return { status: 0, stdout: `${Commit}\trefs/tags/v${v}\n` };
      if (args[0] === 'show') return { status: 0, stdout: readFileSync(path.join(cwd, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), 'utf8') };
      return { status: 0, stdout: '' };
    }
    if (program === 'npm') return { status: 0, stdout: '' };
    if (program === 'node') {
      if (platform !== 'linux') seeKey(opts.env?.YAWBLE_NOTARY_KEY);
      const out = path.join(cwd, 'artifacts', 'installers', platform === 'linux' ? 'linux-x64' : 'osx-arm64');
      mkdirSync(out, { recursive: true });
      state.out = out;
      const names = buildMakes ?? (platform === 'linux' ? [`yawble-${v}-linux-x64.tar.gz`] : [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`]);
      if (platform !== 'linux') {
        mkdirSync(path.join(out, 'mac-arm64', 'Yawble.app', 'Contents', 'MacOS'), { recursive: true });
        writeFileSync(path.join(out, 'mac-arm64', 'Yawble.app', 'Contents', 'MacOS', 'Yawble'), 'app');
      }
      for (const n of names) writeFileSync(path.join(out, n), `built ${n}`);
      writeFileSync(path.join(out, platform === 'linux' ? 'SHA256SUMS-linux' : 'SHA256SUMS-mac'), sumsText(names.map((n) => path.join(out, n))));
      return { status: 0, stdout: '' };
    }
    throw new Error(`unexpected program ${program}`);
  };
  const lines = [];
  // The processes the lock check sees (pid -> start time): this run is pid 7001; no real process is ever looked at.
  const running = { [OwnPid]: OwnStart, ...procs };
  const owner = { pid: OwnPid, alive: (pid) => Object.hasOwn(running, pid), startOf: (pid) => running[pid] ?? null };
  const opts = { cmd, home, platform: platform === 'linux' ? 'linux' : 'darwin', env: { PATH: '/usr/bin', YAWBLE_BUILD_VERSION: '9.9.9.9', ...env }, log: (l) => lines.push(l), nodeDir: '/opt/node/bin', pinned: [spki], tmp, shortTmp, owner, wait: async (ms) => { state.waits.push(ms); } };
  const done = () => rmSync(home, { recursive: true, force: true });
  const key = (name = 'linux-signing.pem') => writeFileSync(path.join(config, name), privateKey.export({ format: 'pem', type: 'pkcs8' }));
  const pem = () => privateKey.export({ format: 'pem', type: 'pkcs8' });
  return { home, config, tmp, shortTmp, privateKey, spki, state, opts, lines, done, v, key, pem, running };
}

test('Linux: builds at the tag in its own clone, signs SHA256SUMS-linux with the pinned key, uploads all three', async () => {
  const w = world();
  try {
    writeFileSync(path.join(w.config, 'linux-signing.pem'), w.privateKey.export({ format: 'pem', type: 'pkcs8' }));
    assert.equal(await run(['--platform', 'linux'], w.opts), 0);
    assert.deepEqual(w.state.uploads.sort(), ['SHA256SUMS-linux', 'SHA256SUMS-linux.sig', `yawble-${w.v}-linux-x64.tar.gz`]);
    assert.ok(w.state.calls.includes(`git checkout --force --detach v${w.v}`));
    assert.ok(w.state.calls.some((c) => c === 'node packaging/build.mjs --rid linux-x64'));
    assert.ok(!w.state.calls.some((c) => c.includes('--clobber')));
    assert.equal(w.lines.at(-1), `RESULT: uploaded yawble-${w.v}-linux-x64.tar.gz, SHA256SUMS-linux, SHA256SUMS-linux.sig to v${w.v}`);
    assert.equal(existsSync(path.join(w.config, 'linux.lock')), false); // the lock is given back
    // Again: the release has them now, so nothing is built or uploaded.
    w.state.calls.length = 0;
    assert.equal(await run(['--platform', 'linux'], w.opts), 0);
    assert.match(w.lines.at(-1), /nothing to do: v2026\.12\.01\.2 already has its linux files/);
    assert.ok(!w.state.calls.some((c) => c.startsWith('node ')));
  } finally { w.done(); }
});

test('a signing key the app does not pin: nothing is uploaded', async () => {
  const w = world();
  try {
    const stranger = generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).privateKey;
    writeFileSync(path.join(w.config, 'linux-signing.pem'), stranger.export({ format: 'pem', type: 'pkcs8' }));
    await assert.rejects(run(['--platform', 'linux'], w.opts), /does not verify with the key the app pins/);
    assert.deepEqual(w.state.uploads, []);
  } finally { w.done(); }
});

test('partial files, a tag not on main, a held lock and a dry run change nothing', async () => {
  const partial = world({ assets: ['SHA256SUMS', 'yawble-2026.12.01.2-linux-x64.tar.gz'] });
  try {
    assert.equal(await run(['--platform', 'linux'], partial.opts), 3);
    assert.match(partial.lines.at(-1), /only some linux files .* a person must look/);
    assert.ok(!partial.state.calls.some((c) => c.startsWith('git ')));
  } finally { partial.done(); }

  const offMain = world({ onMain: false });
  try {
    writeFileSync(path.join(offMain.config, 'linux-signing.pem'), offMain.privateKey.export({ format: 'pem', type: 'pkcs8' }));
    assert.equal(await run(['--platform', 'linux'], offMain.opts), 5);
    assert.match(offMain.lines.at(-1), /not on origin\/main/);
    assert.deepEqual(offMain.state.uploads, []);
  } finally { offMain.done(); }

  const locked = world();
  try {
    writeFileSync(path.join(locked.config, 'linux-signing.pem'), locked.privateKey.export({ format: 'pem', type: 'pkcs8' }));
    writeFileSync(path.join(locked.config, 'linux.lock'), 'v2026.12.01.2 earlier\n');
    assert.equal(await run(['--platform', 'linux'], locked.opts), 4);
    assert.ok(existsSync(path.join(locked.config, 'linux.lock'))); // another run's lock is left alone
  } finally { locked.done(); }

  const dry = world();
  try {
    assert.equal(await run(['--platform', 'linux', '--dry-run'], dry.opts), 0);
    assert.match(dry.lines.at(-1), /dry run: would build and upload the linux files of v2026\.12\.01\.2/);
    assert.ok(!dry.state.calls.some((c) => !c.startsWith('gh ')));
  } finally { dry.done(); }
});

/** A Mac world with notary.json set up. */
function macWorld(opts = {}) {
  const w = world({ platform: 'mac', ...opts });
  const p8 = path.join(w.config, 'AuthKey_TEST.p8');
  writeFileSync(p8, 'fake key');
  writeFileSync(path.join(w.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
  return Object.assign(w, { p8 });
}

test('macOS: notarizes with the API key from notary.json, builds with --sign, uploads dmg, zip, SHA256SUMS-mac and its .sig', async () => {
  const w = world({ platform: 'mac' });
  try {
    await assert.rejects(run(['--platform', 'mac'], w.opts), /notary\.json/); // no key set up yet: refused before any build
    assert.ok(!w.state.calls.some((c) => c.startsWith('node ')));
    const p8 = path.join(w.config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(w.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
    await assert.rejects(run(['--platform', 'mac'], w.opts), /release-signing\.pem/); // no release key: refused before any build
    assert.ok(!w.state.calls.some((c) => c.startsWith('node ')));
    w.key('release-signing.pem');
    let seenEnv = null;
    const cmd = w.opts.cmd;
    const opts = { ...w.opts, cmd: (program, args, o) => { if (program === 'node' && args[0] === 'packaging/build.mjs') seenEnv = o.env; return cmd(program, args, o); } };
    assert.equal(await run(['--platform', 'mac'], opts), 0);
    assert.deepEqual(w.state.uploads.sort(), ['SHA256SUMS-mac', 'SHA256SUMS-mac.sig', `Yawble-${w.v}-mac-arm64.dmg`, `Yawble-${w.v}-mac-arm64.zip`]);
    const out = w.state.out;
    assert.equal(signatureValid(readFileSync(path.join(out, 'SHA256SUMS-mac')), readFileSync(path.join(out, 'SHA256SUMS-mac.sig'), 'utf8'), [w.spki]), true);
    assert.ok(w.state.calls.includes('node packaging/build.mjs --rid osx-arm64 --sign'));
    assert.equal(seenEnv.YAWBLE_NOTARY_KEY, p8);
    assert.equal(seenEnv.YAWBLE_NOTARY_KEY_ID, 'KEYID');
    assert.equal(seenEnv.YAWBLE_BUILD_VERSION, undefined); // the version comes from the tag, never from outside
    assert.match(seenEnv.PATH, /\/opt\/homebrew\/bin/);
    assert.ok(w.state.calls.some((c) => c.startsWith('codesign --force --sign Developer ID Application')));
    assert.ok(w.state.calls.some((c) => c.includes('smoke-installed.mjs') && c.endsWith(path.join('Yawble.app', 'Contents', 'MacOS', 'Yawble'))));
  } finally { w.done(); }
});

test('macOS: a release key the app does not pin, a .sig that stops verifying, or a missing file: nothing is uploaded', async () => {
  // A key the app does not pin: refused when it signs, before the smoke check.
  const stranger = macWorld();
  try {
    writeFileSync(path.join(stranger.config, 'release-signing.pem'), generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).privateKey.export({ format: 'pem', type: 'pkcs8' }));
    await assert.rejects(run(['--platform', 'mac'], stranger.opts), /signature of SHA256SUMS-mac does not verify with the key the app pins: wrong release-signing\.pem/);
    assert.deepEqual(stranger.state.uploads, []);
    assert.equal(existsSync(path.join(stranger.state.out, 'SHA256SUMS-mac.sig')), false);
  } finally { stranger.done(); }

  // The .sig (or the list) changed after it was written: checked again on the files just before the upload.
  for (const [what, change] of [
    ['a .sig of other bytes', (out) => writeFileSync(path.join(out, 'SHA256SUMS-mac.sig'), signSums(Buffer.from('other'), stranger.privateKey.export({ format: 'pem', type: 'pkcs8' })))],
    ['a .sig that is not base64 DER', (out) => writeFileSync(path.join(out, 'SHA256SUMS-mac.sig'), 'not a signature\n')],
    ['the list changed after signing', (out) => writeFileSync(path.join(out, 'SHA256SUMS-mac'), readFileSync(path.join(out, 'SHA256SUMS-mac'), 'utf8') + '\n')],
  ]) {
    const w = macWorld({ onSmoke: change });
    try {
      w.key('release-signing.pem');
      await assert.rejects(run(['--platform', 'mac'], w.opts), /SHA256SUMS-mac\.sig does not verify with the key the app pins: nothing uploaded/, what);
      assert.deepEqual(w.state.uploads, [], what);
    } finally { w.done(); }
  }

  // Any of the files missing: the zip or the list from the build, or the .sig gone before the upload.
  for (const [what, opts, why] of [
    ['no zip', { buildMakes: ['Yawble-2026.12.01.2-mac-arm64.dmg'] }, /did not make Yawble-2026\.12\.01\.2-mac-arm64\.zip/],
    ['no .sig', { onSmoke: (out) => rmSync(path.join(out, 'SHA256SUMS-mac.sig')) }, /SHA256SUMS-mac\.sig went missing: nothing uploaded/],
    ['no list', { onSmoke: (out) => rmSync(path.join(out, 'SHA256SUMS-mac')) }, /SHA256SUMS-mac went missing: nothing uploaded/],
  ]) {
    const w = macWorld(opts);
    try {
      w.key('release-signing.pem');
      await assert.rejects(run(['--platform', 'mac'], w.opts), why, what);
      assert.deepEqual(w.state.uploads, [], what);
    } finally { w.done(); }
  }
});

test('the release key: release-signing.pem, else its first name linux-signing.pem; the .sig checked on the files', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'rp-key-'));
  try {
    assert.equal(path.basename(releaseKeyFile(dir)), 'release-signing.pem'); // neither: the name to put it under
    writeFileSync(path.join(dir, 'linux-signing.pem'), 'x');
    assert.equal(path.basename(releaseKeyFile(dir)), 'linux-signing.pem');
    writeFileSync(path.join(dir, 'release-signing.pem'), 'x');
    assert.equal(path.basename(releaseKeyFile(dir)), 'release-signing.pem');

    const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
    const pinned = [publicKey.export({ format: 'der', type: 'spki' }).toString('base64')];
    assert.equal(sumsSignatureProblem(dir, 'SHA256SUMS-mac', pinned), 'there is no SHA256SUMS-mac');
    writeFileSync(path.join(dir, 'SHA256SUMS-mac'), 'abc  Yawble-1-mac-arm64.zip\n');
    assert.equal(sumsSignatureProblem(dir, 'SHA256SUMS-mac', pinned), 'there is no SHA256SUMS-mac.sig');
    writeFileSync(path.join(dir, 'SHA256SUMS-mac.sig'), signSums(readFileSync(path.join(dir, 'SHA256SUMS-mac')), privateKey.export({ format: 'pem', type: 'pkcs8' })) + '\n');
    assert.equal(sumsSignatureProblem(dir, 'SHA256SUMS-mac', pinned), null);
    const other = [generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).publicKey.export({ format: 'der', type: 'spki' }).toString('base64')];
    assert.match(sumsSignatureProblem(dir, 'SHA256SUMS-mac', other), /does not verify with the key the app pins/);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('the wrong computer is refused before anything', async () => {
  const w = world();
  try {
    await assert.rejects(run(['--platform', 'mac'], w.opts), /built on darwin; this is linux/);
    assert.deepEqual(w.state.calls, []);
    await assert.rejects(run(['--platform', 'windows'], w.opts), /--platform mac or --platform linux/);
    await assert.rejects(run(['--platform', 'linux', '--tag', 'latest'], w.opts), /--tag must look like/);
  } finally { w.done(); }
});

test('the build PATH: the running node and ~/.dotnet first, then the given PATH, then the usual places', () => {
  assert.equal(buildPath('/usr/bin:/bin', '/home/pat', 'linux', '/home/pat/.local/node/bin', ':'),
    '/home/pat/.local/node/bin:/home/pat/.dotnet:/usr/bin:/bin:/usr/local/bin:/home/pat/.local/bin');
  assert.equal(buildPath('/usr/bin', '/Users/pat', 'darwin', '/opt/homebrew/bin', ':'),
    '/opt/homebrew/bin:/Users/pat/.dotnet:/usr/bin:/usr/local/bin:/usr/local/share/dotnet');
});

test('Linux: the smoke check and the RunAsNode check run under xvfb-run, on the unpacked tarball, before the upload', async () => {
  const w = world();
  try {
    writeFileSync(path.join(w.config, 'linux-signing.pem'), w.privateKey.export({ format: 'pem', type: 'pkcs8' }));
    assert.equal(await run(['--platform', 'linux'], w.opts), 0);
    const smoke = w.state.calls.findIndex((c) => c.startsWith('xvfb-run -a -s -screen 0 1920x1080x24 node ') && c.includes('smoke-installed.mjs') && c.endsWith(`yawble-${w.v}-linux-x64${path.sep}yawble`));
    const asNode = w.state.calls.findIndex((c) => c.startsWith('xvfb-run -a ') && c.includes('--user-data-dir='));
    const upload = w.state.calls.findIndex((c) => c.startsWith('gh release upload'));
    assert.ok(smoke >= 0 && asNode > smoke && upload > asNode, w.state.calls.join('\n'));
    assert.equal(w.state.asNodeEnv.ELECTRON_RUN_AS_NODE, '1');
    assert.match(w.state.asNodeEnv.YAWBLE_DATA_DIR, /yawble-release-checks-/); // never the person's data
    // Never the person's companion: both started apps get a scratch YAWBLE_HOME (and TMPDIR, for xvfb-run's own folder).
    for (const env of [w.state.smokeEnv, w.state.asNodeEnv]) {
      assert.match(env.YAWBLE_HOME, /yawble-release-checks-\d+[\\/]companion$/);
      assert.match(env.TMPDIR, /yawble-release-checks-\d+[\\/]tmp$/);
    }
    assert.ok(!existsSync(path.dirname(w.state.asNodeEnv.YAWBLE_HOME))); // deleted after the checks
  } finally { w.done(); }
});

test('a failed smoke check, no display, or an app that acts as Node: nothing is uploaded', async () => {
  for (const [opts, why] of [
    [{ smokeOk: false }, /the smoke check failed/],
    [{ xvfb: false }, /no display for the smoke check/],
    [{ asNode: 'node' }, /ran as Node/],
    [{ asNode: 'bad-option' }, /ran as Node/],
  ]) {
    const w = world(opts);
    try {
      writeFileSync(path.join(w.config, 'linux-signing.pem'), w.privateKey.export({ format: 'pem', type: 'pkcs8' }));
      await assert.rejects(run(['--platform', 'linux'], w.opts), why);
      assert.deepEqual(w.state.uploads, []);
      assert.equal(existsSync(path.join(w.config, 'linux.lock')), false);
    } finally { w.done(); }
  }
});

test('macOS: a Developer ID key that waits on a keychain prompt fails at once, before the build', async () => {
  const w = world({ platform: 'mac', codesign: 'hang' });
  try {
    w.key();
    const p8 = path.join(w.config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(w.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
    await assert.rejects(run(['--platform', 'mac'], w.opts), /keychain is asking to use the Developer ID key/);
    assert.ok(!w.state.calls.some((c) => c.startsWith('node ') || c.startsWith('git ')));
  } finally { w.done(); }
});

test('--check-setup checks the computer without a release, and builds or uploads nothing', async () => {
  const linux = world();
  try {
    assert.equal(await run(['--platform', 'linux', '--check-setup'], linux.opts), 7); // no key yet
    assert.ok(linux.lines.some((l) => l.startsWith('FAIL  the release key signs')));
    assert.ok(linux.lines.some((l) => l === 'ok    a display for the smoke check (xvfb-run): xvfb-run'));
    assert.ok(!linux.state.calls.some((c) => c.startsWith('git clone') || c.startsWith('gh release upload') || c.includes('build.mjs')));
  } finally { linux.done(); }

  const mac = world({ platform: 'mac', codesign: 'hang', nodeVersion: 'v20.11.0' });
  try {
    mac.key();
    const p8 = path.join(mac.config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(mac.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
    assert.equal(await run(['--platform', 'mac', '--check-setup'], mac.opts), 7);
    assert.ok(mac.lines.includes(`ok    notary key: ${path.join(mac.config, 'notary.json')}`));
    assert.ok(mac.lines.includes(`ok    release key: ${path.join(mac.config, 'linux-signing.pem')}`));
    assert.ok(mac.lines.includes("ok    GitHub token: gh's own sign-in"));
    assert.ok(mac.lines.includes('ok    notarytool signs in: yes'));
    assert.ok(mac.lines.some((l) => l.startsWith('FAIL  codesign uses the Developer ID key without a prompt: codesign waited over a minute')));
    assert.ok(mac.lines.some((l) => l.startsWith('FAIL  Node.js 22 or later: v20.11.0 is older than 22')));
    assert.match(mac.lines.at(-1), /^RESULT: setup has 2 problem\(s\)/);
    assert.ok(mac.state.calls.some((c) => c.startsWith('xcrun notarytool history --key ')));
  } finally { mac.done(); }

  const ready = world({ platform: 'mac' });
  try {
    ready.key('release-signing.pem');
    const p8 = path.join(ready.config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(ready.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
    assert.equal(await run(['--platform', 'mac', '--check-setup'], ready.opts), 0);
    assert.equal(ready.lines.at(-1), 'RESULT: setup ok for mac releases');
  } finally { ready.done(); }
});

// ---- secrets from Connection variables ----

const P8 = '-----BEGIN PRIVATE KEY-----\nMIGTAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBHkwdwIBAQQgVARIABLEKEYxx\n-----END PRIVATE KEY-----\n';
const GhToken = 'ghp_variableTokenValue0123456789abcdef';
const SecretNames = ['APPLE_NOTARY_KEY', 'APPLE_NOTARY_KEY_ID', 'APPLE_NOTARY_ISSUER', 'LINUX_RELEASE_SIGNING_KEY', 'GH_TOKEN'];
const macVars = (w) => ({ APPLE_NOTARY_KEY: P8, APPLE_NOTARY_KEY_ID: 'VARKEYID99', APPLE_NOTARY_ISSUER: 'var-issuer-0000-1111', LINUX_RELEASE_SIGNING_KEY: w.pem(), GH_TOKEN: GhToken });
const posix = process.platform !== 'win32';
/** A key the app does not pin, put in the file: a run that read the file instead of the variable would fail. */
const strangerFile = (w, name) => writeFileSync(path.join(w.config, name), generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).privateKey.export({ format: 'pem', type: 'pkcs8' }));

/** No secret value, nor any long line of one, in what the run printed. */
function assertNoValue(lines, values) {
  const text = lines.join('\n');
  for (const v of values) {
    for (const part of [v, ...v.split('\n').filter((l) => l.length >= 16 && !l.startsWith('-----'))]) assert.ok(!text.includes(part), `printed: ${part.slice(0, 12)}...`);
  }
}

test('macOS: the variables win over notary.json and the key file; the .p8 is a user-only temp file, gone after the run; only gh gets GH_TOKEN', async () => {
  const w = macWorld();
  try {
    strangerFile(w, 'release-signing.pem');
    w.opts.env = { ...w.opts.env, ...macVars(w) };
    assert.equal(await run(['--platform', 'mac'], w.opts), 0, w.lines.join('\n'));
    assert.equal(w.state.uploads.length, 4); // signed with the variable's key: the file's would not verify
    const build = w.state.otherEnvs.find((e) => e.YAWBLE_NOTARY_KEY);
    assert.equal(build.YAWBLE_NOTARY_KEY_ID, 'VARKEYID99');
    assert.equal(build.YAWBLE_NOTARY_ISSUER, 'var-issuer-0000-1111');
    const seen = w.state.notaryKeySeen.at(-1);
    assert.equal(seen.text, P8); // the variable's .p8, not notary.json's
    assert.notEqual(seen.file, w.p8);
    assert.ok(seen.file.startsWith(w.tmp + path.sep));
    if (posix) { assert.equal(seen.mode, 0o600); assert.equal(seen.dirMode, 0o700); }
    assert.equal(existsSync(seen.file), false);
    assert.deepEqual(readdirSync(w.tmp), []); // the temp folder is gone too
    // GH_TOKEN reaches gh only; no other program gets any secret variable.
    assert.ok(w.state.ghEnvs.length > 0 && w.state.ghEnvs.every((e) => e.GH_TOKEN === GhToken));
    for (const e of [...w.state.otherEnvs, ...w.state.ghEnvs]) for (const n of SecretNames.filter((x) => x !== 'GH_TOKEN')) assert.equal(e[n], undefined, n);
    assert.ok(w.state.otherEnvs.every((e) => e.GH_TOKEN === undefined));
    assertNoValue(w.lines, Object.values(macVars(w)).filter((v) => v.length > 12));
  } finally { w.done(); }
});

test('Linux: LINUX_RELEASE_SIGNING_KEY wins over the key file; without it the file still works', async () => {
  const w = world({ env: {} });
  try {
    strangerFile(w, 'release-signing.pem');
    w.opts.env = { ...w.opts.env, LINUX_RELEASE_SIGNING_KEY: w.pem(), GH_TOKEN: GhToken };
    assert.equal(await run(['--platform', 'linux'], w.opts), 0, w.lines.join('\n'));
    assert.deepEqual(w.state.uploads.sort(), ['SHA256SUMS-linux', 'SHA256SUMS-linux.sig', `yawble-${w.v}-linux-x64.tar.gz`]);
    assertNoValue(w.lines, [w.pem(), GhToken]);
    assert.deepEqual(readdirSync(w.tmp), []); // the PEM is never written
  } finally { w.done(); }

  const files = world();
  try {
    files.key('release-signing.pem');
    assert.equal(await run(['--platform', 'linux'], files.opts), 0);
    assert.equal(files.state.uploads.length, 3);
  } finally { files.done(); }
});

test('the temp .p8 is removed after a failure and a time-out, and in --check-setup', async () => {
  for (const [what, opts, expect] of [
    ['a failed smoke check', { smokeOk: false }, /the smoke check failed/],
    ['codesign timing out', { codesign: 'hang' }, /keychain is asking/],
  ]) {
    const w = world({ platform: 'mac', ...opts });
    try {
      w.opts.env = { ...w.opts.env, ...macVars(w) };
      await assert.rejects(run(['--platform', 'mac'], w.opts), expect, what);
      assert.deepEqual(readdirSync(w.tmp), [], what);
    } finally { w.done(); }
  }
  for (const notarytool of ['ok', 'fails', 'hang']) {
    const w = world({ platform: 'mac', notarytool });
    try {
      w.opts.env = { ...w.opts.env, ...macVars(w) };
      await run(['--platform', 'mac', '--check-setup'], w.opts);
      assert.equal(w.state.notaryKeySeen.at(-1).text, P8, notarytool); // notarytool had the key
      assert.deepEqual(readdirSync(w.tmp), [], notarytool);
      assert.ok(w.lines.some((l) => l.startsWith(notarytool === 'ok' ? 'ok    notarytool signs in: yes' : 'FAIL  notarytool signs in: notarytool history failed')), notarytool);
      assertNoValue(w.lines, Object.values(macVars(w)).filter((v) => v.length > 12));
    } finally { w.done(); }
  }
});

test('a signal deletes the secrets folder and exits; a folder a killed run left is deleted by the next', () => {
  const tmp = mkdtempSync(path.join(os.tmpdir(), 'rp-secrets-'));
  try {
    const proc = Object.assign(new EventEmitter(), { pid: 4242, exits: [], exit(code) { this.exits.push(code); } });
    const s = secretDir({ tmp, proc, alive: () => true });
    assert.equal(proc.listenerCount('SIGTERM'), 0); // nothing until a file is written
    const file = s.write('AuthKey.p8', P8);
    assert.equal(readFileSync(file, 'utf8'), P8);
    if (posix) { assert.equal(statSync(file).mode & 0o777, 0o600); assert.equal(statSync(path.dirname(file)).mode & 0o777, 0o700); }
    proc.emit('SIGTERM', 'SIGTERM');
    assert.equal(existsSync(path.dirname(file)), false);
    assert.deepEqual(proc.exits, [128 + os.constants.signals.SIGTERM]);
    s.close();
    for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP', 'exit']) assert.equal(proc.listenerCount(sig), 0, sig);

    // SIGINT and SIGHUP the same; and process exit removes it without exiting again.
    for (const sig of ['SIGINT', 'SIGHUP', 'exit']) {
      const t = secretDir({ tmp, proc, alive: () => true });
      const f = t.write('AuthKey.p8', P8);
      proc.emit(sig, sig);
      assert.equal(existsSync(f), false, sig);
      t.close();
    }

    // Left by a run that was killed outright (its pid is gone): deleted when the next starts. A live run's is kept.
    const dead = path.join(tmp, 'yawble-release-secrets-999001-abc');
    const live = path.join(tmp, 'yawble-release-secrets-999002-abc');
    const other = path.join(tmp, 'someone-else');
    for (const d of [dead, live, other]) { mkdirSync(d); writeFileSync(path.join(d, 'AuthKey.p8'), P8); }
    secretDir({ tmp, proc, alive: (pid) => pid === 999002 }).close();
    assert.equal(existsSync(dead), false);
    assert.equal(existsSync(live), true);
    assert.equal(existsSync(other), true);
  } finally { rmSync(tmp, { recursive: true, force: true }); }
});

test('--check-setup says where each secret was found, never its value, in the exact line format', async () => {
  const lineFormat = /^(ok {4}|FAIL {2})[^:]+: .+$/;
  const vars = world({ platform: 'mac' });
  try {
    vars.opts.env = { ...vars.opts.env, ...macVars(vars) };
    assert.equal(await run(['--platform', 'mac', '--check-setup'], vars.opts), 0, vars.lines.join('\n'));
    assert.ok(vars.lines.includes('ok    GitHub token: Connection variable GH_TOKEN'));
    assert.ok(vars.lines.includes('ok    notary key: Connection variable APPLE_NOTARY_KEY'));
    assert.ok(vars.lines.includes('ok    release key: Connection variable LINUX_RELEASE_SIGNING_KEY'));
    assert.ok(vars.lines.includes('ok    gh can read djlsystems/Yawble\'s releases: newest v2026.12.01.2'));
    assert.ok(vars.state.ghEnvs.some((e) => e.GH_TOKEN === GhToken)); // the releases check ran with the token
    for (const l of vars.lines.slice(0, -1)) assert.match(l, lineFormat);
    assertNoValue(vars.lines, Object.values(macVars(vars)).filter((v) => v.length > 12));
  } finally { vars.done(); }

  // Nothing set up: each secret FAILs saying what to do.
  const none = world({ platform: 'mac', ghFails: (args) => args[0] === 'auth' });
  try {
    assert.equal(await run(['--platform', 'mac', '--check-setup'], none.opts), 7);
    const connection = 'Add the Connection Release keys (Mac) with fields key, keyId, issuer, signingKey, githubToken';
    assert.ok(none.lines.includes(`FAIL  GitHub token: missing: no GH_TOKEN and gh is not signed in. ${connection}`), none.lines.join('\n'));
    assert.ok(none.lines.some((l) => l.startsWith(`FAIL  notary key: missing: ${connection}`)));
    assert.ok(none.lines.some((l) => l.startsWith('FAIL  release key: missing: set LINUX_RELEASE_SIGNING_KEY')));
    for (const l of none.lines.slice(0, -1)) assert.match(l, lineFormat);
  } finally { none.done(); }

  // Only some of the notary variables: names the missing ones. A token gh cannot list releases with: says so, masked.
  const partial = world({ platform: 'mac', ghFails: (args) => args[1] === 'list' });
  try {
    partial.key();
    partial.opts.env = { ...partial.opts.env, APPLE_NOTARY_KEY: P8, GH_TOKEN: GhToken };
    assert.equal(await run(['--platform', 'mac', '--check-setup'], partial.opts), 7);
    assert.ok(partial.lines.some((l) => l.startsWith('FAIL  notary key: APPLE_NOTARY_KEY_ID and APPLE_NOTARY_ISSUER not set')), partial.lines.join('\n'));
    const releases = partial.lines.find((l) => l.startsWith("FAIL  gh can read djlsystems/Yawble's releases: "));
    assert.match(releases, /\(token \*\*\*\)/); // gh echoed the token: masked
    assert.match(releases, /Give the GitHub token \(githubToken\) read and write access/);
    assertNoValue(partial.lines, [P8, GhToken]);
  } finally { partial.done(); }

  // Linux without xvfb-run: says how to install it.
  const linux = world({ xvfb: false });
  try {
    linux.key();
    await run(['--platform', 'linux', '--check-setup'], linux.opts);
    assert.ok(linux.lines.includes('FAIL  a display for the smoke check (xvfb-run): no xvfb-run. Install Xvfb: sudo dnf install xorg-x11-server-Xvfb'));
    assert.ok(linux.lines.includes(`ok    release key: ${path.join(linux.config, 'linux-signing.pem')}`));
  } finally { linux.done(); }
});

test('a failing run masks the values in its error too', async () => {
  const w = world({ ghFails: (args) => args[1] === 'list' });
  try {
    w.opts.env = { ...w.opts.env, GH_TOKEN: GhToken };
    await assert.rejects(run(['--platform', 'linux'], w.opts), (e) => !e.message.includes(GhToken) && e.message.includes('(token ***)'));
  } finally { w.done(); }
});

test('masking: the whole value, each long line of a PEM, the longest first', () => {
  const env = { LINUX_RELEASE_SIGNING_KEY: P8, GH_TOKEN: 'short-tok', OTHER: 'not a secret value' };
  const values = secretValues(env);
  assert.ok(values.includes('MIGTAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBHkwdwIBAQQgVARIABLEKEYxx'));
  assert.ok(!values.includes('not a secret value'));
  assert.equal(maskSecrets(`a ${P8.split('\n')[1]} b short-tok c`, values), 'a *** b *** c');
  assert.equal(maskSecrets('short-tok-and-more', secretValues({ GH_TOKEN: 'short-tok-and-more', APPLE_NOTARY_KEY_ID: 'short-tok' })), '***');
});

test('all partial notary variable combinations refuse and name every missing variable', async () => {
  const names = SecretNames.slice(0, 3);
  for (let bits = 1; bits < 7; bits++) {
    const w = macWorld();
    try {
      w.key();
      names.forEach((n, i) => { if (bits & (1 << i)) w.opts.env[n] = `test-value-${i}`; });
      await assert.rejects(run(['--platform', 'mac'], w.opts), (e) => names.every((n, i) => (bits & (1 << i)) || e.message.includes(n)));
      assert.deepEqual(readdirSync(w.tmp), []);
    } finally { w.done(); }
  }
});

test('mask bypasses: many PEM lines, substring, regex characters and empty values', () => {
  const lines = Array.from({ length: 24 }, (_, i) => `${i}`.padStart(3, '0') + 'AbCd0123456789'.repeat(12));
  const pem = `-----BEGIN PRIVATE KEY-----\n${lines.join('\n')}\n-----END PRIVATE KEY-----`;
  const values = secretValues({ APPLE_NOTARY_KEY: pem, GH_TOKEN: 'a.*[x]($)^+?\\token', APPLE_NOTARY_KEY_ID: 'inside', APPLE_NOTARY_ISSUER: '' });
  for (const line of lines) assert.equal(maskSecrets(`before ${line} after`, values), 'before *** after');
  assert.equal(maskSecrets('prefixinsideSuffix a.*[x]($)^+?\\token', values), 'prefix***Suffix ***');
  assert.equal(maskSecrets('ordinary output', secretValues({ GH_TOKEN: '' })), 'ordinary output');
});

test('a child throwing an error containing a secret is masked and cleans up', async () => {
  const w = world({ platform: 'mac' });
  try {
    w.opts.env = { ...w.opts.env, ...macVars(w), GH_TOKEN: 'regex.*[secret]($)' };
    const cmd = w.opts.cmd;
    w.opts.cmd = (p, args, opts) => {
      if (p === 'codesign') throw new Error(`child said ${w.opts.env.GH_TOKEN}`);
      return cmd(p, args, opts);
    };
    await assert.rejects(run(['--platform', 'mac'], w.opts), { message: 'child said ***' });
    assert.deepEqual(readdirSync(w.tmp), []);
  } finally { w.done(); }
});

test('a child echoing a multi-line secret cannot leak a truncated line', async () => {
  const token = Array.from({ length: 8 }, (_, i) => `${i}`.padStart(3, '0') + 'AbCd0123456789'.repeat(12)).join('\n');
  const w = world({ env: { GH_TOKEN: token }, ghFails: (args) => args[1] === 'list' });
  try {
    await assert.rejects(run(['--platform', 'linux'], w.opts), (e) => {
      assert.ok(!e.message.includes('AbCd0123456789'), 'a truncated secret line leaked in the error');
      return true;
    });
  } finally { w.done(); }
});

// ---- child output is masked whole, then cut (card 1050) ----

/** A random base64 run of `n` characters (no secret shares a window with another or with the fixed text). */
const b64 = (n) => randomBytes(Math.ceil(n * 0.75) + 3).toString('base64').replace(/[+/=]/g, 'A').slice(0, n);
/** A PEM of base64 lines of these lengths (the last one short, as real PEMs end), joined with `eol`. */
const fakePem = (lengths, eol = '\n') => ['-----BEGIN PRIVATE KEY-----', ...lengths.map(b64), '-----END PRIVATE KEY-----', ''].join(eol);

/** No run of 8 or more characters of any line of any secret is in `text`. */
function assertNoSecretRun(text, secrets) {
  for (const s of secrets) {
    for (const line of s.split(/\r?\n/).map((l) => l.trim()).filter((l) => l.length >= 8 && !l.startsWith('-----'))) {
      for (let i = 0; i + 8 <= line.length; i++) {
        assert.ok(!text.includes(line.slice(i, i + 8)), `leaked ${line.slice(i, i + 8)} (from a secret line at ${i}) in: ${text}`);
      }
    }
  }
}

/** A Linux world whose gh fails `release list` printing `said` ({ stdout, stderr }); the run's error message. */
async function ghFailMessage(env, said) {
  const w = world({ env });
  try {
    const cmd = w.opts.cmd;
    w.opts.cmd = (p, args, opts) => (p === 'gh' && args[1] === 'list' ? { status: 1, stdout: '', ...said } : cmd(p, args, opts));
    let message = null;
    await assert.rejects(run(['--platform', 'linux'], w.opts), (e) => { message = e.message; return true; });
    assertNoSecretRun(w.lines.join('\n'), Object.values(env));
    assert.deepEqual(readdirSync(w.tmp), []);
    return message;
  } finally { w.done(); }
}

test('gh: a long secret across the 400-character cut, at the start, at the end, and on stderr is never cut before it is masked', async () => {
  const token = b64(300);
  const cases = [
    ['across the cut', { stdout: `${'x'.repeat(200)}${token}${'y'.repeat(250)}` }, true],
    ['at the very end', { stdout: `${'z'.repeat(1000)}${token}` }, true],
    ['at the very start', { stdout: `${token}${'z'.repeat(1000)}` }, false],
    ['on stderr, across the cut', { stdout: 'HTTP 401', stderr: `${'x'.repeat(200)}${token}${'y'.repeat(250)}` }, true],
    ['on stdout and stderr', { stdout: `${token}\n${'a'.repeat(150)}`, stderr: `${'b'.repeat(100)}${token}${'c'.repeat(100)}` }, true],
  ];
  for (const [what, said, shows] of cases) {
    const message = await ghFailMessage({ GH_TOKEN: token }, said);
    assertNoSecretRun(message, [token]);
    assert.match(message, /^gh release list failed \(exit 1\): /, what);
    assert.equal(message.includes('***'), shows, `${what}: ${message}`);
    assert.ok(message.length <= 'gh release list failed (exit 1): '.length + 400, what);
  }
});

test('gh: a multi-line PEM echoed with LF or CRLF line ends, set with either, and two secrets in one output', async () => {
  const lengths = [64, 64, 64, 64, 10]; // the last line short, as a real PEM's is
  for (const [setEol, saidEol] of [['\n', '\n'], ['\n', '\r\n'], ['\r\n', '\n'], ['\r\n', '\r\n']]) {
    const pem = fakePem(lengths, setEol);
    const echoed = pem.split(/\r?\n/).join(saidEol);
    const message = await ghFailMessage({ LINUX_RELEASE_SIGNING_KEY: pem }, { stdout: `${'x'.repeat(120)}${echoed}${'y'.repeat(100)}` });
    assertNoSecretRun(message, [pem]);
    assert.ok(message.includes('***'), JSON.stringify({ setEol, saidEol }));
  }
  const pem = fakePem(lengths);
  const token = b64(90);
  const message = await ghFailMessage({ LINUX_RELEASE_SIGNING_KEY: pem, GH_TOKEN: token }, {
    stdout: `${'q'.repeat(30)}${pem.split('\n').join('\r\n')}token=${token}`,
    stderr: `${token} and ${pem}`,
  });
  assertNoSecretRun(message, [pem, token]);
});

test('codesign: a secret on stdout or stderr across the 300-character cut is masked whole, in a release run and in --check-setup', async () => {
  const token = b64(250);
  const pem = fakePem([64, 64, 64, 12], '\r\n');
  for (const said of [
    { stdout: `${'x'.repeat(120)}${token}${'y'.repeat(200)}` },
    { stdout: 'error:', stderr: `${'x'.repeat(120)}${token}${'y'.repeat(200)}` },
    { stdout: `${token}${'z'.repeat(400)}` },
    { stdout: `${'z'.repeat(400)}${token}` },
    { stdout: `${'z'.repeat(100)}${pem.split('\r\n').join('\n')}`, stderr: `${token}${'w'.repeat(10)}` },
  ]) {
    for (const checkSetup of [false, true]) {
      const w = macWorld();
      try {
        w.key('release-signing.pem');
        w.opts.env = { ...w.opts.env, GH_TOKEN: token, LINUX_RELEASE_SIGNING_KEY: w.pem(), APPLE_NOTARY_KEY_ID: 'VARKEYID99', APPLE_NOTARY_ISSUER: 'var-issuer-0000-1111', APPLE_NOTARY_KEY: pem };
        const cmd = w.opts.cmd;
        w.opts.cmd = (p, args, opts) => (p === 'codesign' ? { status: 1, stdout: '', ...said } : cmd(p, args, opts));
        let text;
        if (checkSetup) {
          assert.equal(await run(['--platform', 'mac', '--check-setup'], w.opts), 7);
          text = w.lines.find((l) => l.startsWith('FAIL  codesign uses the Developer ID key without a prompt: codesign cannot sign'));
          assert.ok(text, w.lines.join('\n'));
        } else {
          await assert.rejects(run(['--platform', 'mac'], w.opts), (e) => { text = e.message; return /^codesign cannot sign/.test(e.message); });
        }
        assertNoSecretRun(text, [token, pem]);
        assertNoSecretRun(w.lines.join('\n'), [token, pem]);
        assert.deepEqual(readdirSync(w.tmp), []);
      } finally { w.done(); }
    }
  }
});

test('childOutput masks the whole text, then keeps its last characters', () => {
  const secret = b64(40);
  const values = secretValues({ GH_TOKEN: secret });
  assert.equal(childOutput({ stdout: `${'a'.repeat(30)}${secret}bc`, stderr: '' }, values, 10), 'aaaaa***bc');
  assert.equal(childOutput({ stdout: ' out ', stderr: `${secret} ` }, values, 100), 'out \n***');
  assert.equal(childOutput({}, values, 10), '');
});

test('spawnCmd with capture: true gives stderr apart (never straight to the terminal); capture all joins them', () => {
  const script = "process.stdout.write('OUT'); process.stderr.write('ERR')";
  assert.deepEqual(spawnCmd(process.execPath, ['-e', script], { capture: true }), { status: 0, stdout: 'OUT', stderr: 'ERR' });
  assert.deepEqual(spawnCmd(process.execPath, ['-e', script], { capture: 'all' }), { status: 0, stdout: 'OUTERR' });
});

test('Robert reverify: independent boundary, CR PEM and successful stderr bypasses', async () => {
  const token = 'RobertFakeToken_9zQ7mK2pV6aN4sX8'.repeat(11);
  const pem = '-----BEGIN PRIVATE KEY-----\rAa91Bb82Cc73Dd64\rEe55Ff46Gg37Hh28\rJk19Lm20\r-----END PRIVATE KEY-----';
  for (const channel of ['stdout', 'stderr', 'both']) {
    for (const text of [token + '.'.repeat(700), '.'.repeat(700) + token, '.'.repeat(90) + token + '.'.repeat(250)]) {
      const said = { stdout: channel === 'stderr' ? '' : text, stderr: channel === 'stdout' ? '' : text };
      assertNoSecretRun(await ghFailMessage({ GH_TOKEN: token }, said), [token]);
    }
  }
  for (const eol of ['\n', '\r\n']) {
    const echoed = pem.split('\r').join(eol);
    const message = await ghFailMessage({ APPLE_NOTARY_KEY: pem, GH_TOKEN: token }, { stdout: echoed, stderr: token + echoed });
    assertNoSecretRun(message, [pem.split('\r').join('\n'), token]);
  }
  const w = world({ env: { GH_TOKEN: token } });
  try {
    const cmd = w.opts.cmd;
    w.opts.cmd = (p, args, opts) => {
      const r = cmd(p, args, opts);
      return p === 'gh' ? { ...r, stderr: `warning ${token}` } : r;
    };
    assert.equal(await run(['--platform', 'linux', '--dry-run'], w.opts), 0);
    assertNoSecretRun(w.lines.join('\n'), [token]);
    assert.deepEqual(readdirSync(w.tmp), []);
  } finally { w.done(); }
});

test('Robert reverify: gh upload must capture output so a child cannot print the token directly', async () => {
  const w = world({ env: { GH_TOKEN: 'RobertFakeUploadToken_1a2b3c4d' } });
  try {
    w.key('release-signing.pem');
    const cmd = w.opts.cmd;
    let uploadCapture;
    w.opts.cmd = (p, args, opts) => {
      if (p === 'gh' && args[1] === 'upload') uploadCapture = opts.capture;
      return cmd(p, args, opts);
    };
    assert.equal(await run(['--platform', 'linux'], w.opts), 0);
    assert.deepEqual(readdirSync(w.tmp), []);
    assert.equal(uploadCapture, true, 'capture:false inherits stdout/stderr and bypasses masking');
  } finally { w.done(); }
});

/**
 * A Linux release run whose gh upload, after the fake has uploaded (or not, when `fail`), prints `said`. Returns the
 * printed lines, the error message (null when it passed) and the exit code.
 */
async function uploadRun(token, said, { fail = false } = {}) {
  const w = world({ env: { GH_TOKEN: token } });
  try {
    w.key('release-signing.pem');
    const cmd = w.opts.cmd;
    w.opts.cmd = (p, args, opts) => {
      if (p !== 'gh' || args[1] !== 'upload') return cmd(p, args, opts);
      assert.equal(opts.capture, true, 'gh upload must capture its output');
      if (fail) return { status: 1, stdout: '', stderr: '', ...said };
      return { ...cmd(p, args, opts), ...said };
    };
    let message = null;
    let code = null;
    try { code = await run(['--platform', 'linux'], w.opts); } catch (e) { message = e.message; }
    assert.deepEqual(readdirSync(w.tmp), []);
    return { lines: w.lines.join('\n'), message, code };
  } finally { w.done(); }
}

test('gh upload that succeeds and echoes GH_TOKEN on stdout and on stderr: shown, masked', async () => {
  const token = b64(120);
  for (const [what, said] of [
    ['stdout', { stdout: `uploaded with ${token}\n` }],
    ['stderr', { stderr: `warning: token ${token}\n` }],
    ['both', { stdout: `out ${token} out`, stderr: `err ${token} err` }],
  ]) {
    const r = await uploadRun(token, said);
    assert.equal(r.message, null, what);
    assert.equal(r.code, 0, what);
    assertNoSecretRun(r.lines, [token]);
    if (said.stdout) assert.match(r.lines, /out \*\*\* out|uploaded with \*\*\*/, `${what}: stdout is shown masked`);
    if (said.stderr) assert.match(r.lines, /err \*\*\* err|warning: token \*\*\*/, `${what}: stderr is shown masked`);
    assert.match(r.lines, /RESULT: uploaded /, what);
  }
});

test('gh upload that fails and echoes GH_TOKEN: the error has it masked, nothing printed has it', async () => {
  const token = b64(120);
  for (const said of [{ stdout: `HTTP 401 ${token}` }, { stderr: `HTTP 401 ${token}` }, { stdout: token, stderr: token }]) {
    const r = await uploadRun(token, said, { fail: true });
    assert.match(r.message, /^gh release upload failed \(exit 1\): /);
    assert.ok(r.message.includes('***'), r.message);
    assertNoSecretRun(r.message, [token]);
    assertNoSecretRun(r.lines, [token]);
  }
});

test('gh upload: a token across the 400-character cut, failing or not, is masked before it is cut', async () => {
  const token = b64(300);
  const across = `${'x'.repeat(200)}${token}${'y'.repeat(250)}`;
  for (const said of [{ stdout: across }, { stderr: across }, { stdout: across, stderr: across }]) {
    const failed = await uploadRun(token, said, { fail: true });
    assertNoSecretRun(failed.message, [token]);
    assertNoSecretRun(failed.lines, [token]);
    assert.ok(failed.message.length <= 'gh release upload failed (exit 1): '.length + 400, failed.message);
    const passed = await uploadRun(token, said);
    assert.equal(passed.code, 0);
    assertNoSecretRun(passed.lines, [token]);
  }
});

test('every child that keeps inherited output (capture off) gets no secret; every gh call captures', async () => {
  for (const platform of ['linux', 'mac']) {
    const secrets = { GH_TOKEN: b64(40), APPLE_NOTARY_KEY: `-----BEGIN PRIVATE KEY-----\n${b64(64)}\n-----END PRIVATE KEY-----`, APPLE_NOTARY_KEY_ID: 'KEYID12345', APPLE_NOTARY_ISSUER: '69a6de7e-1111-2222-3333-444455556666' };
    const w = world({ platform, env: platform === 'linux' ? { GH_TOKEN: secrets.GH_TOKEN } : secrets });
    try {
      w.key('release-signing.pem');
      const releaseKey = w.pem();
      const cmd = w.opts.cmd;
      const inherited = [];
      w.opts.cmd = (p, args, opts) => {
        if (p === 'gh') assert.equal(opts.capture, true, `gh ${args.slice(0, 2).join(' ')} must capture`);
        if (!opts.capture && args[0] !== '--version') inherited.push({ p, args, env: opts.env ?? {} });
        return cmd(p, args, opts);
      };
      assert.equal(await run(['--platform', platform], w.opts), 0);
      const programs = [...new Set(inherited.map((c) => c.p))].sort();
      // git, npm ci, node build, tar, and the smoke check (node smoke-installed.mjs, under xvfb-run on Linux).
      assert.deepEqual(programs, platform === 'linux' ? ['git', 'node', 'npm', 'tar', 'xvfb-run'] : ['git', 'node', 'npm'], platform);
      for (const c of inherited) {
        const env = JSON.stringify(c.env);
        assert.ok(!env.includes(secrets.GH_TOKEN), `${c.p} ${c.args.join(' ')} got GH_TOKEN`);
        assert.ok(!Object.keys(c.env).some((k) => ['GH_TOKEN', 'APPLE_NOTARY_KEY', 'LINUX_RELEASE_SIGNING_KEY'].includes(k)), `${c.p} got a secret variable`);
        assertNoSecretRun(env, [releaseKey, secrets.APPLE_NOTARY_KEY]);
      }
    } finally { w.done(); }
  }
});

test('a timed run that hits its limit takes everything it started with it (POSIX)', { skip: process.platform === 'win32' && 'process groups are POSIX' }, async () => {
  // sh starts a background sleep (as xvfb-run starts Xvfb, or the app its core), prints its pid, and waits.
  const r = await spawnCmd('sh', ['-c', 'sleep 30 & echo $!; wait'], { capture: 'all', timeoutMs: 1500 });
  assert.equal(r.timedOut, true);
  const pid = Number(r.stdout.trim().split(/\s+/)[0]);
  assert.ok(pid > 0, r.stdout);
  assert.throws(() => process.kill(pid, 0), { code: 'ESRCH' }); // the background child is gone too
});

test('on macOS the smoke checks use a short folder in /tmp, so the core socket of the started app stays under 104 bytes', () => {
  const mac = checksScratch('darwin', '/var/folders/t3/wp9_sqyn34n00z68f8bbn0040000gn/T/', 99999);
  assert.equal(mac, '/tmp/yawble-rc-99999');
  // The longest socket the started app makes there (TMPDIR/yawble-XXXXXX/core.sock), with room to spare.
  assert.ok(Buffer.byteLength(`${mac}/tmp/yawble-XXXXXX/core.sock`) < 80);
  assert.equal(checksScratch('linux', '/tmp', 12), path.join('/tmp', 'yawble-release-checks-12'));
  assert.equal(checksScratch('win32', 'C:\\Temp', 12), path.join('C:\\Temp', 'yawble-release-checks-12'));
  assert.equal(checksScratch('darwin', '/var/folders/x/T/', 12, '/short'), '/short/yawble-rc-12'); // the short root a test gives
  assert.equal(checksScratch('linux', '/tmp', 12, '/short'), path.join('/tmp', 'yawble-release-checks-12')); // only macOS uses it
});

test('the smoke checks\' folder follows the platform being released, whatever OS the host is (darwin, linux, win32)', async () => {
  const real = Object.getOwnPropertyDescriptor(process, 'platform');
  try {
    for (const host of ['darwin', 'linux', 'win32']) {
      Object.defineProperty(process, 'platform', { ...real, value: host });
      for (const platform of ['linux', 'mac']) {
        const w = platform === 'mac' ? macWorld() : world();
        try {
          w.key(platform === 'linux' ? 'linux-signing.pem' : 'release-signing.pem');
          assert.equal(await run(['--platform', platform], w.opts), 0, `${host} host, ${platform}: ${w.lines.join('\n')}`);
          const want = platform === 'linux' ? path.join(w.tmp, `yawble-release-checks-${process.pid}`) : `${w.shortTmp}/yawble-rc-${process.pid}`;
          for (const env of [w.state.smokeEnv, w.state.asNodeEnv]) {
            assert.equal(env.YAWBLE_HOME, path.join(want, 'companion'), `${host} host, ${platform}`);
            assert.equal(env.TMPDIR, path.join(want, 'tmp'), `${host} host, ${platform}`);
          }
          assert.equal(w.state.asNodeEnv.YAWBLE_DATA_DIR, path.join(want, 'data'), `${host} host, ${platform}`);
          assert.ok(!existsSync(want), `${host} host, ${platform}: deleted after the checks`);
        } finally { w.done(); }
      }
    }
  } finally {
    Object.defineProperty(process, 'platform', real);
  }
});

// ---- the per-platform lock: its owner process decides, through the fake `owner` (no real process is looked at) ----

/** A world for `platform` ready to build (keys in place), with `procs` running (pid -> start time). */
function lockWorld(platform, procs = {}) {
  const w = platform === 'mac' ? macWorld({ procs }) : world({ procs });
  w.key(platform === 'mac' ? 'release-signing.pem' : 'linux-signing.pem');
  return Object.assign(w, { lock: path.join(w.config, `${platform}.lock`) });
}
const ownerLock = (pid, start, extra = {}) => `${JSON.stringify({ pid, start, tag: 'v2026.12.01.1', time: '2026-12-05T09:00:00.000Z', ...extra })}\n`;
const hoursAgo = (file, h) => { const t = new Date(Date.now() - h * 3600_000); utimesSync(file, t, t); };
const built = (w) => w.state.calls.some((c) => c.startsWith('node packaging/build.mjs'));

for (const platform of ['mac', 'linux']) {
  test(`${platform}: a lock whose owner process is gone is taken over at once, the run goes on, and the lock is given back`, async () => {
    const w = lockWorld(platform);
    try {
      writeFileSync(w.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026')); // a minute old: the run that wrote it was killed
      let during = null;
      const cmd = w.opts.cmd;
      const opts = { ...w.opts, cmd: (program, args, o) => { if (program === 'npm' && !during) during = readFileSync(w.lock, 'utf8'); return cmd(program, args, o); } };
      assert.equal(await run(['--platform', platform], opts), 0);
      assert.ok(built(w));
      assert.ok(w.lines.includes(`> taking over ${w.lock}: its owner (pid 4242, started Sat Dec 5 09:00:00 2026, since 2026-12-05T09:00:00.000Z) is no longer running`), w.lines.join('\n'));
      // While it built, the lock was this run's: one JSON line with its pid, start time, tag and time.
      const held = JSON.parse(during);
      assert.equal(during.split('\n').filter(Boolean).length, 1);
      assert.deepEqual({ pid: held.pid, start: held.start, tag: held.tag }, { pid: OwnPid, start: OwnStart, tag: 'v2026.12.01.2' });
      assert.ok(!Number.isNaN(Date.parse(held.time)));
      assert.equal(existsSync(w.lock), false);
      assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')), []); // no temp file left either
    } finally { w.done(); }
  });

  test(`${platform}: a lock whose owner still runs (same pid, same start time) refuses with exit 4 and changes nothing`, async () => {
    const w = lockWorld(platform, { 4242: 'Sat Dec 5 09:00:00 2026' });
    try {
      const text = ownerLock(4242, 'Sat Dec 5 09:00:00 2026');
      writeFileSync(w.lock, text);
      const { mtime, mtimeMs } = statSync(w.lock);
      assert.equal(await run(['--platform', platform], w.opts), 4);
      assert.equal(w.lines.at(-1), `RESULT: another ${platform} release run holds ${w.lock} (since ${mtime.toISOString()}): nothing was changed`);
      assert.ok(!w.lines.some((l) => l.includes('taking over')));
      assert.equal(readFileSync(w.lock, 'utf8'), text);
      assert.equal(statSync(w.lock).mtimeMs, mtimeMs);
      assert.ok(!w.state.calls.some((c) => c.startsWith('git ')) && !built(w));
      assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')), [`${platform}.lock`]);
    } finally { w.done(); }
  });

  test(`${platform}: a pid now used by another process (a different start time) is taken over`, async () => {
    const w = lockWorld(platform, { 4242: 'Sat Dec 5 11:30:00 2026' });
    try {
      writeFileSync(w.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026'));
      assert.equal(await run(['--platform', platform], w.opts), 0);
      assert.ok(w.lines.some((l) => l.startsWith(`> taking over ${w.lock}: its owner (pid 4242, started Sat Dec 5 09:00:00 2026`) && l.endsWith('pid 4242 is now another process (started Sat Dec 5 11:30:00 2026)')), w.lines.join('\n'));
      assert.equal(existsSync(w.lock), false);
    } finally { w.done(); }
  });

  test(`${platform}: an old-format lock (no pid) keeps today's rule: refused under 3 h, taken over after`, async () => {
    const young = lockWorld(platform);
    try {
      writeFileSync(young.lock, 'v2026.12.01.2 2026-12-05T09:00:00.000Z\n');
      assert.equal(await run(['--platform', platform], young.opts), 4);
      assert.match(young.lines.at(-2), /names no owner process \(an older run's format, or unreadable\): kept until it is 3 h old/);
      assert.match(young.lines.at(-1), /^RESULT: another .* release run holds .*: nothing was changed$/);
      assert.equal(readFileSync(young.lock, 'utf8'), 'v2026.12.01.2 2026-12-05T09:00:00.000Z\n');
    } finally { young.done(); }
    const old = lockWorld(platform);
    try {
      writeFileSync(old.lock, 'v2026.12.01.2 2026-12-05T05:00:00.000Z\n');
      hoursAgo(old.lock, 4);
      assert.equal(await run(['--platform', platform], old.opts), 0);
      assert.ok(old.lines.some((l) => l.startsWith(`> taking over ${old.lock}: it names no owner process`) && l.endsWith('over 3 h ago')), old.lines.join('\n'));
      assert.equal(existsSync(old.lock), false);
    } finally { old.done(); }
  });

  test(`${platform}: an empty, half-written or garbage lock, or one with a pid that is no process id, is treated as naming no owner`, async () => {
    for (const text of ['', '{"pid":42', 'garbage \u0000\u0001', '{"pid":0}', '{"pid":-1}', '{"pid":"4242"}', '{"pid":1.5}', 'null', '[]']) {
      const young = lockWorld(platform, { 0: 'x', [-1]: 'x' }); // were 0 or -1 ever checked they would look alive
      try {
        writeFileSync(young.lock, text);
        assert.equal(await run(['--platform', platform], young.opts), 4, JSON.stringify(text));
        assert.ok(!built(young));
      } finally { young.done(); }
      const old = lockWorld(platform);
      try {
        writeFileSync(old.lock, text);
        hoursAgo(old.lock, 3.5);
        assert.equal(await run(['--platform', platform], old.opts), 0, JSON.stringify(text));
        assert.equal(existsSync(old.lock), false);
      } finally { old.done(); }
    }
  });

  test(`${platform}: a run that was taken over leaves its successor's lock alone`, async () => {
    const w = lockWorld(platform);
    try {
      const successor = ownerLock(5555, 'Sat Dec 5 12:00:00 2026', { tag: 'v2026.12.01.2' });
      const cmd = w.opts.cmd;
      // While this run builds, another run takes the lock over (as if this one had looked dead).
      const opts = { ...w.opts, cmd: (program, args, o) => { if (program === 'npm') writeFileSync(w.lock, successor); return cmd(program, args, o); } };
      assert.equal(await run(['--platform', platform], opts), 0);
      assert.equal(readFileSync(w.lock, 'utf8'), successor);
    } finally { w.done(); }
  });

  test(`${platform}: a successor lock written while the owner is checked survives, and this run refuses with exit 4`, async () => {
    const w = lockWorld(platform, { 5555: 'Sat Dec 5 12:00:00 2026' });
    try {
      writeFileSync(w.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026')); // its owner is gone
      const successor = ownerLock(5555, 'Sat Dec 5 12:00:00 2026', { tag: 'v2026.12.01.2' });
      const alive = w.opts.owner.alive;
      // Between this run's look at the lock and its takeover, another run takes the lock over.
      const owner = { ...w.opts.owner, alive: (pid) => { if (pid === 4242) { rmSync(w.lock); writeFileSync(w.lock, successor); } return alive(pid); } };
      assert.equal(await run(['--platform', platform], { ...w.opts, owner }), 4);
      assert.equal(readFileSync(w.lock, 'utf8'), successor);
      assert.equal(w.lines.at(-1), `RESULT: another ${platform} release run holds ${w.lock} (since ${statSync(w.lock).mtime.toISOString()}): nothing was changed`);
      assert.ok(!w.lines.some((l) => l.startsWith('> taking over')), w.lines.join('\n'));
      assert.ok(!built(w));
      assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')), [`${platform}.lock`]); // no guard, no temp file
    } finally { w.done(); }
  });

  test(`${platform}: a successor rewritten at every owner check is never replaced: refused after two more looks`, async () => {
    const w = lockWorld(platform);
    try {
      writeFileSync(w.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026'));
      const successor = ownerLock(5555, 'Sat Dec 5 12:00:00 2026');
      // The same text each time, but a new file: still not the lock that was inspected.
      const owner = { ...w.opts.owner, alive: () => { rmSync(w.lock); writeFileSync(w.lock, successor); return false; } };
      assert.equal(await run(['--platform', platform], { ...w.opts, owner }), 4);
      assert.equal(readFileSync(w.lock, 'utf8'), successor);
      assert.equal(w.lines.at(-1), `RESULT: another ${platform} release run keeps taking ${w.lock}: nothing was changed`);
      assert.ok(!built(w));
    } finally { w.done(); }
  });

  test(`${platform}: a takeover guard whose owner runs refuses; one whose owner is gone is left untouched and refused with exit 4, naming the file`, async () => {
    const guardLine = (pid, start) => `${JSON.stringify({ pid, start, time: '2026-12-05T09:59:59.000Z' })}\n`;
    const deadLock = ownerLock(4242, 'Sat Dec 5 09:00:00 2026');
    // Live guard (same start, spaced differently), and an unreadable young one: refused, nothing changed.
    for (const guardText of [guardLine(6000, 'Sat Dec  5 10:30:00 2026'), '{"pid":60']) {
      const w = lockWorld(platform, { 6000: 'Sat Dec 5 10:30:00 2026' });
      try {
        writeFileSync(w.lock, deadLock);
        writeFileSync(`${w.lock}.takeover`, guardText);
        assert.equal(await run(['--platform', platform], w.opts), 4, guardText);
        assert.match(w.lines.at(-1), /^RESULT: another .* release run holds .*: nothing was changed$/);
        assert.equal(readFileSync(w.lock, 'utf8'), deadLock);
        assert.equal(readFileSync(`${w.lock}.takeover`, 'utf8'), guardText);
        assert.ok(!built(w));
      } finally { w.done(); }
    }
    // Dead owner, a pid now another process, or unreadable and over 60 s old: left as it is, the lock too; exit 4 with a
    // RESULT that names the guard file and says when it is safe to delete, and one log line with its pid, start and time.
    const cases = [
      [guardLine(6001, 'Sat Dec 5 10:30:00 2026'), 0, '(pid 6001, started Sat Dec 5 10:30:00 2026, since 2026-12-05T09:59:59.000Z)'],
      [guardLine(6000, 'Sat Dec 5 08:00:00 2026'), 0, '(pid 6000, started Sat Dec 5 08:00:00 2026, since 2026-12-05T09:59:59.000Z)'],
      ['{"pid":60', 61_000, '(pid unknown, started unknown, since '],
    ];
    for (const [guardText, age, shownOwner] of cases) {
      const w = lockWorld(platform, { 6000: 'Sat Dec 5 10:30:00 2026' });
      try {
        writeFileSync(w.lock, deadLock);
        const guard = `${w.lock}.takeover`;
        writeFileSync(guard, guardText);
        if (age) { const t = new Date(Date.now() - age); utimesSync(guard, t, t); }
        const before = statSync(guard);
        assert.equal(await run(['--platform', platform], w.opts), 4, guardText);
        assert.equal(w.lines.at(-1), `RESULT: another release run ended during a takeover and left ${guard}, which is safe to delete once no release is running on this machine: nothing was changed`);
        const said = w.lines.filter((l) => l.startsWith(`> ${guard} was left by a run that ended during a takeover `));
        assert.equal(said.length, 1, w.lines.join('\n'));
        assert.ok(said[0].includes(shownOwner), said[0]);
        assert.ok(!w.lines.some((l) => l.includes('taking over') || l.includes('removing')), w.lines.join('\n'));
        assert.equal(readFileSync(guard, 'utf8'), guardText);
        assert.equal(statSync(guard).ino, before.ino);
        assert.equal(statSync(guard).mtimeMs, before.mtimeMs);
        assert.equal(readFileSync(w.lock, 'utf8'), deadLock);
        assert.ok(!built(w));
        assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')).sort(), [`${platform}.lock`, `${platform}.lock.takeover`]);
      } finally { w.done(); }
    }
    // Once a person has deleted the guard, the dead-owner lock is taken over again at once.
    const w = lockWorld(platform);
    try {
      writeFileSync(w.lock, deadLock);
      writeFileSync(`${w.lock}.takeover`, guardLine(6001, 'Sat Dec 5 10:30:00 2026'));
      assert.equal(await run(['--platform', platform], w.opts), 4);
      rmSync(`${w.lock}.takeover`);
      w.lines.length = 0;
      assert.equal(await run(['--platform', platform], w.opts), 0);
      assert.ok(w.lines.some((l) => l.startsWith(`> taking over ${w.lock}`)), w.lines.join('\n'));
      assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')), []);
    } finally { w.done(); }
  });

  test(`${platform}: the takeover guard is gone after a takeover`, async () => {
    const w = lockWorld(platform);
    try {
      writeFileSync(w.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026'));
      let guardDuring = null;
      const cmd = w.opts.cmd;
      const opts = { ...w.opts, cmd: (program, args, o) => { if (program === 'npm' && guardDuring === null) guardDuring = existsSync(`${w.lock}.takeover`); return cmd(program, args, o); } };
      assert.equal(await run(['--platform', platform], opts), 0);
      assert.equal(guardDuring, false);
      assert.equal(existsSync(`${w.lock}.takeover`), false);
      assert.deepEqual(readdirSync(w.config).filter((n) => n.includes('.lock')), []);
    } finally { w.done(); }
  });

  test(`${platform}: the same start time spaced differently is the same live owner: exit 4`, async () => {
    for (const [stored, now] of [['Thu Dec  5 09:00:00 2026', 'Thu Dec 5 09:00:00 2026'], [' Thu Dec 5 09:00:00 2026 ', 'Thu Dec 5 09:00:00 2026'], ['Thu Dec 5 09:00:00 2026', 'Thu  Dec 5  09:00:00 2026']]) {
      const w = lockWorld(platform, { 4242: now });
      try {
        const text = ownerLock(4242, stored);
        writeFileSync(w.lock, text);
        assert.equal(await run(['--platform', platform], w.opts), 4, stored);
        assert.ok(!w.lines.some((l) => l.includes('taking over')));
        assert.equal(readFileSync(w.lock, 'utf8'), text);
      } finally { w.done(); }
    }
  });
}

test('releaseLock removes only its own lock, and leaves it while another run holds the takeover guard', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'release-lock-'));
  try {
    const lock = path.join(dir, 'linux.lock');
    const me = { pid: OwnPid, alive: () => true, startOf: () => OwnStart };
    writeFileSync(lock, ownerLock(OwnPid, OwnStart));
    writeFileSync(`${lock}.takeover`, `${JSON.stringify({ pid: 6000, start: 'x', time: 'y' })}\n`);
    releaseLock(lock, me);
    assert.equal(existsSync(lock), true);
    assert.equal(existsSync(`${lock}.takeover`), true); // not this run's guard: left alone
    rmSync(`${lock}.takeover`);
    releaseLock(lock, me);
    assert.deepEqual(readdirSync(dir), []);
    writeFileSync(lock, ownerLock(5555, 'x'));
    releaseLock(lock, me);
    assert.deepEqual(readdirSync(dir), ['linux.lock']);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('a live owner whose start time cannot be compared is taken as running; a live-owner lock over 3 h old is taken over, as before', async () => {
  const unknown = lockWorld('linux', { 4242: 'Sat Dec 5 09:00:00 2026' });
  try {
    writeFileSync(unknown.lock, ownerLock(4242, null));
    assert.equal(await run(['--platform', 'linux'], unknown.opts), 4);
    assert.match(unknown.lines.at(-2), /the start time of pid 4242, which holds .* cannot be compared: it is taken as still running/);
  } finally { unknown.done(); }
  const unreadable = lockWorld('linux', { 4242: null });
  try {
    writeFileSync(unreadable.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026'));
    assert.equal(await run(['--platform', 'linux'], unreadable.opts), 4); // ps could not say: not taken from a run that may be live
  } finally { unreadable.done(); }
  const stale = lockWorld('linux', { 4242: 'Sat Dec 5 09:00:00 2026' });
  try {
    writeFileSync(stale.lock, ownerLock(4242, 'Sat Dec 5 09:00:00 2026'));
    hoursAgo(stale.lock, 3.5);
    assert.equal(await run(['--platform', 'linux'], stale.opts), 0);
    assert.ok(stale.lines.some((l) => l.endsWith('still runs, but the lock is over 3 h old')));
  } finally { stale.done(); }
});

test('values read from a lock are printed on one line', async () => {
  const w = lockWorld('linux');
  try {
    writeFileSync(w.lock, ownerLock(4242, 'x\nRESULT: fake', { time: 'y\r\nRESULT: fake' }));
    assert.equal(await run(['--platform', 'linux'], w.opts), 0);
    assert.ok(!w.lines.some((l) => /^RESULT: fake/m.test(l)));
    assert.ok(w.lines.some((l) => l.includes('started x RESULT: fake, since y  RESULT: fake')));
  } finally { w.done(); }
});

test('parseLock: the owner from a JSON line, else null', () => {
  assert.deepEqual(parseLock(ownerLock(12, 'Sat Dec 5 09:00:00 2026')), { pid: 12, start: 'Sat Dec 5 09:00:00 2026', tag: 'v2026.12.01.1', time: '2026-12-05T09:00:00.000Z' });
  assert.deepEqual(parseLock('{"pid":12}'), { pid: 12, start: null, tag: null, time: null });
  for (const t of ['', 'v2026.12.01.2 2026-12-05T09:00:00Z', '{"pid":0}', '{"pid":-5}', '{"pid":1e300}', '{"pid":"12"}', 'null', '7', '{"pid":12']) assert.equal(parseLock(t), null, t);
});

// ---- waiting out a connection failure: one gh call per file, 15 minutes of waiting in all, exit 6 ----

const DownMsg = 'Post "https://uploads.github.com/x": dial tcp: lookup uploads.github.com: no such host';
const down = (extra = {}) => ({ status: 1, stdout: '', stderr: DownMsg, ...extra });
const linuxFiles = (w) => [`yawble-${w.v}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'];
const sum = (xs) => xs.reduce((a, b) => a + b, 0);
/** A Linux run's result: { code, error }. */
async function linuxRun(w, extra = []) {
  w.key('release-signing.pem');
  try { return { code: await run(['--platform', 'linux', ...extra], w.opts), error: null }; } catch (e) { return { code: null, error: e.message }; }
}
const uploadCalls = (w) => w.state.calls.filter((c) => c.startsWith('gh release upload'));
const viewCalls = (w) => w.state.calls.filter((c) => c.startsWith('gh api'));
/** Lets the fake's upload through (what the fake gh does itself) by returning nothing from the hook. */

test('which gh and git failures are connection failures: from the masked output', () => {
  for (const said of [DownMsg, 'dial tcp 140.82.1.1:443: connect: connection refused', 'read: connection reset by peer', 'ECONNRESET', 'context deadline exceeded', 'i/o timeout',
    'HTTP 500: Server Error', 'HTTP 502: Bad Gateway (https://api.github.com/x)', 'HTTP 503', 'HTTP 504: Gateway Timeout', 'fatal: unable to access: Could not resolve host: github.com']) {
    assert.equal(ghFailureIsConnection(said), true, said);
  }
  assert.equal(ghFailureIsConnection('', { timedOut: true }), true);
  for (const said of ['HTTP 401: Bad credentials', 'To get started with GitHub CLI, please run:  gh auth login', 'HTTP 404: Not Found', 'HTTP 422: Validation Failed (already_exists)', 'HTTP 403: Forbidden', 'HTTP 429: rate limited', 'some new error nobody has seen', '']) {
    assert.equal(ghFailureIsConnection(said), false, said);
  }
});

test('the upload limit of one file: 5 minutes and 1 more per 25 MB, at most an hour', () => {
  assert.equal(uploadLimitMs(1000), 6 * 60_000);
  assert.equal(uploadLimitMs(150 * 1024 * 1024), 11 * 60_000); // the .dmg
  assert.equal(uploadLimitMs(10 * 1024 ** 3), 60 * 60_000);
});

test('one gh call per file, each with its own time limit, and the release read before each try', async () => {
  const w = world();
  try {
    const limits = [];
    const cmd = w.opts.cmd;
    w.opts.cmd = (p, args, opts) => { if (p === 'gh' && args[1] === 'upload') limits.push(opts.timeoutMs); return cmd(p, args, opts); };
    assert.equal((await linuxRun(w)).code, 0);
    assert.equal(uploadCalls(w).length, 3);
    for (const c of uploadCalls(w)) assert.equal(c.split(' ').filter((a) => /\.(gz|sig)$|SHA256SUMS-linux$/.test(a)).length, 1, c);
    assert.ok(limits.length === 3 && limits.every((l) => l >= 5 * 60_000), limits.join());
    const order = w.state.calls.filter((c) => c.startsWith('gh release upload') || c.startsWith('gh api'));
    for (let i = 0; i < order.length; i++) if (order[i].startsWith('gh release upload')) assert.ok(order[i - 1].startsWith('gh api'), 'a read before each upload');
    assert.ok(order.at(-1).startsWith('gh api'), 'a read after the last upload');
    assert.deepEqual(w.state.waits, []);
  } finally { w.done(); }
});

test('the first read of the run fails with no such host, then works: it waits, the run goes on', async () => {
  let n = 0;
  const w = world({ ghHook: (args) => (args[1] === 'list' && n++ < 2 ? down() : undefined) });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.deepEqual(w.state.waits, [5_000, 10_000]);
    assert.deepEqual(w.state.uploads.sort(), linuxFiles(w).sort());
  } finally { w.done(); }
});

test('an outage before the first file: the read of the release is retried, then the files go', async () => {
  let n = 0;
  const w = world({ ghHook: (args, state) => (args[0] === 'api' && state.calls.filter((c) => c.startsWith('gh api')).length >= 3 && n++ < 3 ? down() : undefined) });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.deepEqual(w.state.waits, [5_000, 10_000, 20_000]);
    assert.deepEqual(w.state.uploads.sort(), linuxFiles(w).sort());
  } finally { w.done(); }
});

test('an outage between two files: the second waits, nothing is sent twice', async () => {
  let n = 0;
  const w = world({ ghHook: (args) => (args[1] === 'upload' && args[3].endsWith('.sig') && n++ < 2 ? down() : undefined) });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.equal(w.state.waits.length, 2);
    assert.equal(w.state.uploads.length, 3);
    assert.equal(new Set(w.state.uploads).size, 3);
  } finally { w.done(); }
});

test('an outage that does not end: the budget is about 15 minutes in all, not per file; exit 6, nothing deleted', async () => {
  let up = 0;
  const w = world({ ghHook: (args) => (args[1] === 'upload' && up++ > 0 ? down() : undefined) });
  try {
    const r = await linuxRun(w);
    assert.equal(r.code, 6);
    assert.equal(sum(w.state.waits), 15 * 60_000);
    assert.deepEqual(w.state.waits.slice(0, 4), [5_000, 10_000, 20_000, 40_000]);
    assert.match(w.lines.at(-1), /^RESULT: the connection failed until the 15 minutes of waiting were up while uploading .* trying again later may work/);
    assert.equal(w.state.uploads.length, 1);
    assert.ok(!w.state.calls.some((c) => /delete|--clobber/.test(c)));
    assert.equal(existsSync(path.join(w.config, 'linux.lock')), false);
  } finally { w.done(); }
});

test('an outage on the very first read of the run that does not end: exit 6 before anything is built', async () => {
  const w = world({ ghHook: (args) => (args[1] === 'list' ? down() : undefined) });
  try {
    assert.equal((await linuxRun(w)).code, 6);
    assert.equal(sum(w.state.waits), 15 * 60_000);
    assert.ok(!w.state.calls.some((c) => c.startsWith('git ') || c.startsWith('node ')));
    assert.match(w.lines.at(-1), /^RESULT: reading the release list: the connection failed until the 15 minutes/);
  } finally { w.done(); }
});

test('an upload gh reports as failed although the file arrived complete: it is not sent again', async () => {
  let dropped = false;
  const w = world({
    ghHook: (args, state) => {
      if (args[1] !== 'upload' || dropped) return undefined;
      dropped = true;
      const f = args[3];
      state.uploads.push(path.basename(f));
      state.assets.push({ name: path.basename(f), size: readFileSync(f).length, state: 'uploaded', digest: digestOf(f) });
      return down({ stderr: 'read: connection reset by peer' }); // the answer was lost, the file is there
    },
  });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.equal(w.state.uploads.length, 3);
    assert.equal(new Set(w.state.uploads).size, 3);
    assert.equal(uploadCalls(w).length, 3);
  } finally { w.done(); }
});

test('an upload that times out and leaves a half-sent file: the others go first, the half-sent one is waited for and completes', async () => {
  let views = 0;
  let stuck = null;
  const w = world({
    ghHook: (args, state) => {
      if (args[1] === 'upload' && args[3].endsWith('.tar.gz') && !stuck) {
        stuck = args[3];
        state.assets.push({ name: path.basename(stuck), size: 3, state: 'starter' });
        return { status: 124, stdout: '', stderr: '', timedOut: true };
      }
      if (args[0] === 'api' && stuck && ++views === 5) {
        const a = state.assets.find((x) => x.name === path.basename(stuck));
        a.state = 'uploaded'; a.size = readFileSync(stuck).length; a.digest = digestOf(stuck); // it completed, as the .dmg did
      }
      return undefined;
    },
  });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.equal(uploadCalls(w).filter((c) => c.includes('.tar.gz')).length, 1, 'the half-sent name is never sent again');
    assert.ok(w.state.uploads.includes('SHA256SUMS-linux') && w.state.uploads.includes('SHA256SUMS-linux.sig'), 'the others carried on');
    assert.ok(w.state.waits.length >= 1);
    assert.match(w.lines.at(-1), /^RESULT: uploaded /);
  } finally { w.done(); }
});

test('a half-sent file that never completes: exit 6 naming it, nothing deleted, never sent again', async () => {
  let stuck = null;
  const w = world({
    ghHook: (args, state) => {
      if (args[1] === 'upload' && args[3].endsWith('.tar.gz') && !stuck) {
        stuck = args[3];
        state.assets.push({ name: path.basename(stuck), size: 3, state: 'starter' });
        return { status: 124, stdout: '', stderr: '', timedOut: true };
      }
      return undefined;
    },
  });
  try {
    assert.equal((await linuxRun(w)).code, 6);
    assert.ok(w.lines.at(-1).startsWith(`RESULT: yawble-${w.v}-linux-x64.tar.gz on v${w.v} is still not complete`) && w.lines.at(-1).includes('a person can delete that one unfinished file on the release page'), w.lines.at(-1));
    assert.equal(uploadCalls(w).filter((c) => c.includes('.tar.gz')).length, 1);
    assert.equal(sum(w.state.waits), 15 * 60_000);
    assert.ok(!w.state.calls.some((c) => /delete|--clobber/.test(c)));
  } finally { w.done(); }
});

test('sign-in failure, 404 and 422 are not retried; 502 is', async () => {
  for (const [said, retried] of [['HTTP 401: Bad credentials', false], ['To get started with GitHub CLI, please run:  gh auth login', false], ['HTTP 404: Not Found', false], ['HTTP 422: Validation Failed', false], ['an error nobody has seen', false], ['HTTP 502: Bad Gateway', true]]) {
    let n = 0;
    const w = world({ ghHook: (args) => (args[1] === 'upload' && n++ === 0 ? { status: 1, stdout: said, stderr: '' } : undefined) });
    try {
      const r = await linuxRun(w);
      if (retried) { assert.equal(r.code, 0, said); assert.equal(w.state.waits.length, 1, said); }
      else { assert.match(r.error, /^gh release upload failed \(exit 1\)/, said); assert.deepEqual(w.state.waits, [], said); }
    } finally { w.done(); }
  }
});

test('a token in the output of a retried gh call stays masked in every line and in the final error', async () => {
  const token = b64(60);
  const w = world({ env: { GH_TOKEN: token }, ghHook: (args) => (args[1] === 'upload' ? { status: 1, stdout: `HTTP 502: Bad Gateway for token ${token}`, stderr: `lookup: no such host (${token})` } : undefined) });
  try {
    const r = await linuxRun(w);
    assert.equal(r.code, 6);
    assertNoSecretRun(w.lines.join('\n'), [token]);
    assert.ok(w.lines.join('\n').includes('***'));
  } finally { w.done(); }
});

test('git clone and git fetch: a connection failure waits like gh; at the end exit 6, and an ordinary git failure is not retried', async () => {
  let n = 0;
  const flaky = world({ gitHook: (args) => (args[0] === 'fetch' && n++ < 1 ? { status: 128, stdout: '', stderr: 'fatal: unable to access: Could not resolve host: github.com' } : undefined) });
  try {
    assert.equal((await linuxRun(flaky)).code, 0);
    assert.deepEqual(flaky.state.waits, [5_000]);
  } finally { flaky.done(); }
  const dead = world({ gitHook: (args) => (args[0] === 'clone' ? { status: 128, stdout: '', stderr: 'fatal: unable to access: Failed to connect: connection timed out' } : undefined) });
  try {
    assert.equal((await linuxRun(dead)).code, 6);
    assert.equal(sum(dead.state.waits), 15 * 60_000);
    assert.deepEqual(dead.state.uploads, []);
  } finally { dead.done(); }
  const broken = world({ gitHook: (args) => (args[0] === 'fetch' ? { status: 128, stdout: '', stderr: "fatal: couldn't find remote ref" } : undefined) });
  try {
    const r = await linuxRun(broken);
    assert.match(r.error, /^git fetch failed \(exit 128\)/);
    assert.deepEqual(broken.state.waits, []);
  } finally { broken.done(); }
});

// ---- finishing a partial release, and using a build on disk ----

const Tar = (w) => `yawble-${w.v}-linux-x64.tar.gz`;
/** A full run first: the build (with its record) is on disk and the release has all of it. Returns the output folder. */
async function fullRun(w) {
  assert.equal((await linuxRun(w)).code, 0);
  return w.state.out;
}
/** The release loses these files (as if they never arrived); the counters start again. */
function dropAssets(w, ...names) {
  w.state.assets = w.state.assets.filter((a) => !names.includes(a.name));
  w.state.calls.length = 0; w.state.uploads.length = 0; w.state.waits.length = 0; w.lines.length = 0;
}
const assetOf = (w, name) => w.state.assets.find((a) => a.name === name);
const wiped = (w) => w.state.calls.some((c) => /^git (checkout|clean)|^node |^npm |^codesign|^xcrun/.test(c));
/** Every file of the build folder with its bytes, to see that nothing on disk changed. */
const snap = (out) => (existsSync(out) ? readdirSync(out).sort().filter((n) => statSync(path.join(out, n)).isFile()).map((n) => `${n}:${readFileSync(path.join(out, n)).toString('base64')}`).join('|') : 'none');

test('a partial release that matches the build on disk: only the missing files are sent; no clean, build or signing', async () => {
  const w = world();
  try {
    const out = await fullRun(w);
    assert.ok(existsSync(path.join(out, 'release-record.json')));
    const before = snap(out);
    dropAssets(w, 'SHA256SUMS-linux.sig');
    assert.equal((await linuxRun(w)).code, 0);
    assert.deepEqual(w.state.uploads, ['SHA256SUMS-linux.sig']);
    assert.ok(!wiped(w), w.state.calls.join('\n'));
    assert.equal(snap(out), before, 'the same .sig bytes: it was not signed again');
    assert.match(w.lines.at(-1), /^RESULT: finished v2026\.12\.01\.2: uploaded SHA256SUMS-linux\.sig/);
    assert.equal(existsSync(path.join(w.config, 'linux.lock')), false);
  } finally { w.done(); }
});

test('a partial release the build on disk cannot finish: exit 3, nothing uploaded, nothing on disk changed', async () => {
  const stranger = generateKeyPairSync('ec', { namedCurve: 'prime256v1' }).privateKey;
  const cases = [
    ['a different hash', (w) => { assetOf(w, Tar(w)).digest = `sha256:${'0'.repeat(64)}`; }, /SHA-256 is sha256:0+/],
    ['a different size', (w) => { assetOf(w, Tar(w)).size += 1; }, /bytes, the build has/],
    ['no digest', (w) => { delete assetOf(w, Tar(w)).digest; }, /gives no digest/],
    ['an unexpected extra name', (w) => { w.state.assets.push({ name: `yawble-${w.v}-linux-arm64.tar.gz`, size: 1, state: 'uploaded', digest: `sha256:${'1'.repeat(64)}` }); }, /not one of this build's files/],
    ['no build on disk', (w, out) => { rmSync(out, { recursive: true, force: true }); }, /there is no build on disk/],
    ['no record', (w, out) => { rmSync(path.join(out, 'release-record.json')); }, /no readable build record/],
    ['a record for another tag', (w, out) => { const f = path.join(out, 'release-record.json'); writeFileSync(f, JSON.stringify({ ...JSON.parse(readFileSync(f, 'utf8')), tag: 'v2026.12.01.1' })); }, /build record is for v2026\.12\.01\.1/],
    ['a record for another commit', (w, out) => { const f = path.join(out, 'release-record.json'); writeFileSync(f, JSON.stringify({ ...JSON.parse(readFileSync(f, 'utf8')), commit: OtherCommit })); }, /the tag is at c0ffee0+1 on origin/],
    ['a local file changed', (w, out) => { writeFileSync(path.join(out, Tar(w)), 'changed after the build'); }, /the list says/],
    ['a .sig that does not verify', (w, out) => { writeFileSync(path.join(out, 'SHA256SUMS-linux.sig'), signSums(readFileSync(path.join(out, 'SHA256SUMS-linux')), stranger.export({ format: 'pem', type: 'pkcs8' })) + '\n'); }, /\.sig does not verify with the key the app pins/],
  ];
  for (const [what, change, why] of cases) {
    const w = world();
    try {
      const out = await fullRun(w);
      dropAssets(w, 'SHA256SUMS-linux.sig');
      change(w, out);
      const before = snap(out);
      const r = await linuxRun(w);
      assert.equal(r.code, 3, `${what}: ${r.error ?? w.lines.at(-1)}`);
      assert.match(w.lines.at(-1), why, what);
      assert.match(w.lines.at(-1), /a person must look; nothing was uploaded and nothing on disk was changed/, what);
      assert.deepEqual(w.state.uploads, [], what);
      assert.ok(!wiped(w), `${what}: ${w.state.calls.join('\n')}`);
      assert.equal(snap(out), before, what);
      assert.equal(existsSync(path.join(w.config, 'linux.lock')), false, what);
    } finally { w.done(); }
  }
});

test('none of the files on the release and a good build on disk: that build is uploaded, nothing is rebuilt', async () => {
  const w = world();
  try {
    const out = await fullRun(w);
    const before = snap(out);
    dropAssets(w, Tar(w), 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig');
    assert.equal((await linuxRun(w)).code, 0);
    assert.deepEqual(w.state.uploads.sort(), linuxFiles(w).sort());
    assert.ok(!wiped(w), w.state.calls.join('\n'));
    assert.equal(snap(out), before);
    assert.match(w.lines.at(-1), /^RESULT: uploaded /);
  } finally { w.done(); }
});

test('none of the files, and no record, a record of another tag or a failed check on disk: it builds as before', async () => {
  for (const spoil of [(w, out) => rmSync(path.join(out, 'release-record.json')), (w, out) => { const f = path.join(out, 'release-record.json'); writeFileSync(f, JSON.stringify({ ...JSON.parse(readFileSync(f, 'utf8')), tag: 'v2026.12.01.1' })); }, (w, out) => writeFileSync(path.join(out, Tar(w)), 'changed')]) {
    const w = world();
    try {
      const out = await fullRun(w);
      dropAssets(w, Tar(w), 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig');
      spoil(w, out);
      assert.equal((await linuxRun(w)).code, 0);
      assert.ok(w.state.calls.some((c) => c.startsWith('node packaging/build.mjs')), 'built again');
      assert.deepEqual(w.state.uploads.sort(), linuxFiles(w).sort());
    } finally { w.done(); }
  }
});

test('all names are listed but one is not "uploaded": never "nothing to do", never exit 0', async () => {
  // No build on disk: a person must look.
  const fresh = world({ assets: ['SHA256SUMS', `yawble-2026.12.01.2-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'] });
  try {
    assetOf(fresh, 'SHA256SUMS-linux.sig').state = 'starter';
    const r = await linuxRun(fresh);
    assert.equal(r.code, 3);
    assert.match(fresh.lines.at(-1), /only some linux files .*SHA256SUMS-linux\.sig not complete on GitHub/);
    assert.deepEqual(fresh.state.uploads, []);
  } finally { fresh.done(); }
  // A build on disk that matches: the half-sent file is waited for, and while it stays so the run ends with exit 6.
  const w = world();
  try {
    await fullRun(w);
    dropAssets(w);
    assetOf(w, 'SHA256SUMS-linux.sig').state = 'starter';
    assert.equal((await linuxRun(w)).code, 6);
    assert.match(w.lines.at(-1), /SHA256SUMS-linux\.sig on v2026\.12\.01\.2 is still not complete/);
    assert.deepEqual(w.state.uploads, []);
    assert.equal(sum(w.state.waits), 15 * 60_000);
  } finally { w.done(); }
  // The same, and it completes: finished, exit 0.
  const c = world();
  try {
    await fullRun(c);
    dropAssets(c);
    const sig = assetOf(c, 'SHA256SUMS-linux.sig');
    sig.state = 'starter';
    let reads = 0;
    const cmd = c.opts.cmd;
    c.opts.cmd = (p, args, o) => { if (p === 'gh' && args[0] === 'api' && ++reads === 4) Object.assign(sig, { state: 'uploaded' }); return cmd(p, args, o); };
    assert.equal((await linuxRun(c)).code, 0);
    assert.deepEqual(c.state.uploads, []);
    assert.ok(c.state.waits.length >= 1);
  } finally { c.done(); }
});

test('a platform file that GitHub lists with no state cannot be checked: exit 3, not half-sent', async () => {
  const w = world({ assets: ['SHA256SUMS', 'yawble-2026.12.01.2-linux-x64.tar.gz'] });
  try {
    for (const a of w.state.assets) delete a.state;
    assert.equal((await linuxRun(w)).code, 3);
    assert.match(w.lines.at(-1), /GitHub gives no state for yawble-2026\.12\.01\.2-linux-x64\.tar\.gz .* cannot be checked/);
    assert.ok(!w.state.calls.some((c) => c.startsWith('git ')));
  } finally { w.done(); }
});

test('every read of the release is gh api repos/<repo>/releases/tags/<tag>', async () => {
  const w = world();
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.ok(w.state.calls.filter((c) => c.startsWith('gh api')).every((c) => c === 'gh api repos/djlsystems/Yawble/releases/tags/v2026.12.01.2'));
    assert.ok(!w.state.calls.some((c) => c.startsWith('gh release view')));
  } finally { w.done(); }
});

test('a connection failure while checking a partial release is exit 6, not 3; nothing is changed', async () => {
  let off = false;
  const w = world({ gitHook: (args) => (off && args[0] === 'ls-remote' ? { status: 128, stdout: '', stderr: 'fatal: unable to access: Could not resolve host: github.com' } : undefined) });
  try {
    const out = await fullRun(w);
    dropAssets(w, 'SHA256SUMS-linux.sig');
    off = true;
    const before = snap(out);
    assert.equal((await linuxRun(w)).code, 6);
    assert.equal(sum(w.state.waits), 15 * 60_000);
    assert.deepEqual(w.state.uploads, []);
    assert.ok(!wiped(w));
    assert.equal(snap(out), before);
  } finally { w.done(); }
});

test('--dry-run on a partial release says what it would do and changes nothing', async () => {
  const w = world();
  try {
    const out = await fullRun(w);
    dropAssets(w, 'SHA256SUMS-linux.sig');
    const before = snap(out);
    assert.equal((await linuxRun(w, ['--dry-run'])).code, 0);
    assert.match(w.lines.at(-1), /^RESULT: dry run: .*only some linux files .*would .*upload only the missing files/);
    assert.ok(w.state.calls.every((c) => c.startsWith('gh ')));
    assert.deepEqual(w.state.uploads, []);
    assert.equal(snap(out), before);
    assert.equal(existsSync(path.join(w.config, 'linux.lock')), false);
  } finally { w.done(); }
});

test('files that arrive during the build get the same check: matching ones are finished, others stop with exit 3', async () => {
  for (const [what, make, code] of [
    ['a matching file', (w, out) => [{ name: Tar(w), size: readFileSync(path.join(out, Tar(w))).length, state: 'uploaded', digest: digestOf(path.join(out, Tar(w))) }], 0],
    ['a file with another hash', (w, out) => [{ name: Tar(w), size: readFileSync(path.join(out, Tar(w))).length, state: 'uploaded', digest: `sha256:${'2'.repeat(64)}` }], 3],
  ]) {
    let w;
    w = world({ onSmoke: (out) => { if (!w.state.arrived) { w.state.arrived = true; w.state.assets.push(...make(w, out)); } } });
    try {
      const r = await linuxRun(w);
      assert.equal(r.code, code, `${what}: ${r.error ?? w.lines.at(-1)}`);
      if (code === 0) { assert.deepEqual(w.state.uploads.sort(), ['SHA256SUMS-linux', 'SHA256SUMS-linux.sig']); assert.match(w.lines.at(-1), /^RESULT: finished /); }
      else { assert.deepEqual(w.state.uploads, []); assert.match(w.lines.at(-1), /got linux files while this built .* do not match this build/); }
    } finally { w.done(); }
  }
});

test('an upload gh reports as fine that the next read does not list: it waits in the budget and does not send again', async () => {
  for (const arrives of [true, false]) {
    let ghost = null;
    let reads = 0;
    const w = world({
      ghHook: (args, state) => {
        if (args[1] === 'upload' && args[3].endsWith('.tar.gz') && !ghost) { ghost = args[3]; return { status: 0, stdout: '', stderr: '' }; }
        if (args[0] === 'api' && ghost && ++reads === 4 && arrives) state.assets.push({ name: path.basename(ghost), size: readFileSync(ghost).length, state: 'uploaded', digest: digestOf(ghost) });
        return undefined;
      },
    });
    try {
      const r = await linuxRun(w);
      assert.equal(uploadCalls(w).filter((c) => c.includes('.tar.gz')).length, 1, 'never sent again');
      if (arrives) { assert.equal(r.code, 0); assert.ok(w.state.waits.length >= 1); }
      else {
        assert.equal(r.code, 6);
        assert.equal(sum(w.state.waits), 15 * 60_000);
        assert.match(w.lines.at(-1), /was sent to v2026\.12\.01\.2 but the release still does not list it after 15 minutes of waiting/);
      }
    } finally { w.done(); }
  }
});

test('"already exists" (422) for a file the read did not list: not sent again, the release is read again; else exit 6', async () => {
  for (const arrives of [true, false]) {
    let seen = null;
    let reads = 0;
    const w = world({
      ghHook: (args, state) => {
        if (args[1] === 'upload' && args[3].endsWith('.tar.gz') && !seen) { seen = args[3]; return { status: 1, stdout: 'HTTP 422: Validation Failed (already_exists)', stderr: '' }; }
        if (args[0] === 'api' && seen && ++reads === 3 && arrives) state.assets.push({ name: path.basename(seen), size: readFileSync(seen).length, state: 'uploaded', digest: digestOf(seen) });
        return undefined;
      },
    });
    try {
      const r = await linuxRun(w);
      assert.equal(uploadCalls(w).filter((c) => c.includes('.tar.gz')).length, 1, 'never sent a second time');
      if (arrives) assert.equal(r.code, 0, r.error);
      else { assert.equal(r.code, 6); assert.equal(sum(w.state.waits), 15 * 60_000); }
      assert.ok(!w.state.calls.some((c) => /delete|--clobber/.test(c)));
    } finally { w.done(); }
  }
});

test('macOS: a partial release is finished from the build on disk without a notary key, codesign or a build', async () => {
  const w = macWorld();
  try {
    w.key('release-signing.pem');
    assert.equal(await run(['--platform', 'mac'], w.opts), 0);
    const out = w.state.out;
    const before = snap(out);
    dropAssets(w, `Yawble-${w.v}-mac-arm64.zip`);
    rmSync(path.join(w.config, 'notary.json'));
    rmSync(path.join(w.config, 'release-signing.pem'));
    assert.equal(await run(['--platform', 'mac'], w.opts), 0);
    assert.deepEqual(w.state.uploads, [`Yawble-${w.v}-mac-arm64.zip`]);
    assert.ok(!wiped(w), w.state.calls.join('\n'));
    assert.equal(snap(out), before);
  } finally { w.done(); }
});
// ---- the state and digest of a file GitHub lists, after our own upload ----

/** A gh hook that answers every read after the run's first upload with the assets as `change` makes them. */
const readsAfterUpload = (change) => (args, state) => (args[0] === 'api' && state.uploads.length > 0 ? { status: 0, stdout: JSON.stringify({ assets: change(state.assets.map((a) => ({ ...a })), state) }) } : undefined);

test('a file with no state on a read AFTER an upload: exit 3, and no claim that nothing was changed', async () => {
  const w = world({ ghHook: readsAfterUpload((assets) => assets.map((a) => { delete a.state; return a; })) });
  try {
    assert.equal((await linuxRun(w)).code, 3);
    const last = w.lines.at(-1);
    assert.match(last, /GitHub gives no state for .* cannot be checked/);
    assert.ok(!/nothing was changed/.test(last), last);
    assert.match(last, /this run had already sent /);
    assert.equal(uploadCalls(w).length, 1, 'nothing more was sent');
  } finally { w.done(); }
});

test('a file uploaded at the right size with no digest on the first read after our upload: the digest comes later, exit 0', async () => {
  let late = 0;
  const w = world({ ghHook: readsAfterUpload((assets, state) => (state.uploads.length === 3 && ++late <= 2 ? assets.map((a) => { delete a.digest; return a; }) : assets)) });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.ok(w.state.waits.length >= 2, 'it waited for the digest');
    assert.equal(uploadCalls(w).length, 3, 'nothing sent twice');
    assert.match(w.lines.at(-1), /^RESULT: uploaded /);
  } finally { w.done(); }
});

test('a digest that never comes after our upload: exit 3 after the whole budget, naming the file', async () => {
  const w = world({ ghHook: readsAfterUpload((assets) => assets.map((a) => { delete a.digest; return a; })) });
  try {
    assert.equal((await linuxRun(w)).code, 3);
    assert.equal(sum(w.state.waits), 15 * 60_000);
    assert.match(w.lines.at(-1), /after the upload .* gives no digest, so it cannot be checked .*15 minutes of waiting: a person must look/);
    assert.equal(uploadCalls(w).length, 3);
  } finally { w.done(); }
});

test('a digest that differs after our upload is exit 3 at once, with no waiting', async () => {
  const w = world({ ghHook: readsAfterUpload((assets, state) => (state.uploads.length === 3 ? assets.map((a) => ({ ...a, digest: `sha256:${'3'.repeat(64)}` })) : assets)) });
  try {
    assert.equal((await linuxRun(w)).code, 3);
    assert.deepEqual(w.state.waits, []);
    assert.match(w.lines.at(-1), /after the upload .* SHA-256 is sha256:3+/);
  } finally { w.done(); }
});

test('GitHub\'s own 422 text and gh\'s check before sending both count as "already exists" after masking and the 400-character cut', async () => {
  const token = b64(60);
  const longUrl = `https://uploads.github.com/repos/djlsystems/Yawble/releases/123456789/assets?label=&name=${'x'.repeat(300)}`;
  for (const said of [
    `HTTP 422: Validation Failed (${longUrl})\nReleaseAsset.name already exists`,
    `asset under the same name already exists: [yawble-2026.12.01.2-linux-x64.tar.gz]`,
  ]) {
    let seen = null;
    const w = world({
      env: { GH_TOKEN: token },
      ghHook: (args) => {
        if (args[1] === 'upload' && args[3].endsWith('.tar.gz') && !seen) { seen = args[3]; return { status: 1, stdout: '', stderr: `${'noise '.repeat(80)}token ${token}\n${said}` }; }
        return undefined;
      },
    });
    try {
      const r = await linuxRun(w);
      assert.equal(r.code, 6, r.error ?? said);
      assert.equal(uploadCalls(w).filter((c) => c.includes('.tar.gz')).length, 1, 'not sent again');
      assert.equal(sum(w.state.waits), 15 * 60_000);
      assertNoSecretRun(w.lines.join('\n'), [token]);
    } finally { w.done(); }
  }
});

test('a first try that left a half-sent file, then a later try refused as "already exists": the file is waited for, not sent again, and completes', async () => {
  let n = 0;
  let reads = 0;
  let name = null;
  const w = world({
    ghHook: (args, state) => {
      if (args[1] === 'upload' && args[3].endsWith('.tar.gz')) {
        name = args[3];
        if (n++ === 0) { state.assets.push({ name: path.basename(name), size: 3, state: 'open' }); return down({ stderr: 'HTTP 502: Bad Gateway' }); }
        return { status: 1, stdout: '', stderr: 'HTTP 422: Validation Failed (https://uploads.github.com/x)\nReleaseAsset.name already exists' };
      }
      if (args[0] === 'api' && name && ++reads === 6) { const a = state.assets.find((x) => x.name === path.basename(name)); Object.assign(a, { state: 'uploaded', size: readFileSync(name).length, digest: digestOf(name) }); }
      return undefined;
    },
  });
  try {
    assert.equal((await linuxRun(w)).code, 0);
    assert.ok(n <= 2, 'at most one more try after the refusal came, then it only waited');
    assert.ok(!w.state.calls.some((c) => /delete|--clobber/.test(c)));
  } finally { w.done(); }
});
