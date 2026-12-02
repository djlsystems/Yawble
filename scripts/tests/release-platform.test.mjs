// scripts/release-platform.mjs: the pure parts (which release, what it already has, checksums, the Linux signature)
// and whole runs against FAKES: a fake gh holding a release's files, fake git, npm and build.mjs that write files into
// a temp folder. Nothing real runs: no gh, no git, no network, no build.
// Run: node --test scripts/tests/release-platform.test.mjs
import assert from 'node:assert/strict';
import { generateKeyPairSync } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import {
  assetState, buildPath, checkSums, compareTags, pickRelease, pinnedKeysFrom, releaseKeyFile, run, signatureValid, signSums, spawnCmd, sumsSignatureProblem, sumsText,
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

/** A fake world: a release with files, and fake gh / git / npm / node (build.mjs) that act on temp folders. */
function world({ platform = 'linux', assets = ['SHA256SUMS', 'Yawble-Setup-2026.12.01.2-x64.exe'], onMain = true, buildMakes = null,
  smokeOk = true, xvfb = true, asNode = 'app', codesign = 'ok', nodeVersion = 'v22.22.0', onSmoke = null } = {}) {
  const home = mkdtempSync(path.join(os.tmpdir(), 'rp-home-'));
  const config = path.join(home, '.config', 'yawble-release');
  mkdirSync(config, { recursive: true });
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const spki = publicKey.export({ format: 'der', type: 'spki' }).toString('base64');
  const state = { assets: assets.map((name) => ({ name, size: 10 })), uploads: [], calls: [] };
  const v = '2026.12.01.2';
  const cmd = (program, args, opts = {}) => {
    const { cwd } = opts;
    state.calls.push([program, ...args].join(' '));
    if (program === 'xvfb-run') {
      if (args[0] === '--help') return { status: xvfb ? 0 : 127, stdout: '' };
      let i = 0; // -a, -s '<server args>', then the program under the virtual display
      while (args[i]?.startsWith('-')) i += args[i] === '-s' ? 2 : 1;
      return cmd(args[i], args.slice(i + 1), opts);
    }
    if (args[0] === '--version') return { status: 0, stdout: program === 'node' ? nodeVersion : `${program} 1.0` };
    if (program === 'xcrun') return { status: 0, stdout: '{"history":[]}' };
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
      if (args[0] === 'auth') return { status: 0, stdout: 'Logged in' };
      if (args[1] === 'list') return { status: 0, stdout: JSON.stringify([rel(`v${v}`, '2026-12-01T04:29:41Z'), rel('v2026.12.01.1', '2026-12-01T00:36:12Z')]) };
      if (args[1] === 'view') return { status: 0, stdout: JSON.stringify({ assets: state.assets }) };
      if (args[1] === 'upload') {
        for (const f of args.slice(3).filter((a) => !a.startsWith('--') && a !== 'djlsystems/Yawble')) {
          state.uploads.push(path.basename(f));
          state.assets.push({ name: path.basename(f), size: readFileSync(f).length });
        }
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
      if (args[0] === 'merge-base') return { status: onMain ? 0 : 1, stdout: '' };
      return { status: 0, stdout: '' };
    }
    if (program === 'npm') return { status: 0, stdout: '' };
    if (program === 'node') {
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
  const opts = { cmd, home, platform: platform === 'linux' ? 'linux' : 'darwin', env: { PATH: '/usr/bin', YAWBLE_BUILD_VERSION: '9.9.9.9' }, log: (l) => lines.push(l), nodeDir: '/opt/node/bin', pinned: [spki] };
  const done = () => rmSync(home, { recursive: true, force: true });
  const key = (name = 'linux-signing.pem') => writeFileSync(path.join(config, name), privateKey.export({ format: 'pem', type: 'pkcs8' }));
  return { home, config, privateKey, spki, state, opts, lines, done, v, key };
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
    assert.ok(!dry.state.calls.some((c) => !c.startsWith('gh release ')));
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
    assert.ok(mac.lines.includes('ok    notary.json: API key KEYID'));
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

test('a timed run that hits its limit takes everything it started with it (POSIX)', { skip: process.platform === 'win32' && 'process groups are POSIX' }, async () => {
  // sh starts a background sleep (as xvfb-run starts Xvfb, or the app its core), prints its pid, and waits.
  const r = await spawnCmd('sh', ['-c', 'sleep 30 & echo $!; wait'], { capture: 'all', timeoutMs: 1500 });
  assert.equal(r.timedOut, true);
  const pid = Number(r.stdout.trim().split(/\s+/)[0]);
  assert.ok(pid > 0, r.stdout);
  assert.throws(() => process.kill(pid, 0), { code: 'ESRCH' }); // the background child is gone too
});
