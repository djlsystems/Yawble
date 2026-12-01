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
  assetState, checkSums, compareTags, pickRelease, pinnedKeysFrom, run, signatureValid, signSums, sumsText,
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
  assert.equal(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac']).state, 'done');
  assert.deepEqual(assetState('mac', v, [...win, `Yawble-${v}-mac-arm64.dmg`]).missing, [`Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac']);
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
function world({ platform = 'linux', assets = ['SHA256SUMS', 'Yawble-Setup-2026.12.01.2-x64.exe'], onMain = true, buildMakes = null } = {}) {
  const home = mkdtempSync(path.join(os.tmpdir(), 'rp-home-'));
  const config = path.join(home, '.config', 'yawble-release');
  mkdirSync(config, { recursive: true });
  const { privateKey, publicKey } = generateKeyPairSync('ec', { namedCurve: 'prime256v1' });
  const spki = publicKey.export({ format: 'der', type: 'spki' }).toString('base64');
  const state = { assets: assets.map((name) => ({ name, size: 10 })), uploads: [], calls: [] };
  const v = '2026.12.01.2';
  const cmd = (program, args, { cwd } = {}) => {
    state.calls.push([program, ...args].join(' '));
    if (program === 'gh') {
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
      const names = buildMakes ?? (platform === 'linux' ? [`yawble-${v}-linux-x64.tar.gz`] : [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`]);
      for (const n of names) writeFileSync(path.join(out, n), `built ${n}`);
      writeFileSync(path.join(out, platform === 'linux' ? 'SHA256SUMS-linux' : 'SHA256SUMS-mac'), sumsText(names.map((n) => path.join(out, n))));
      return { status: 0, stdout: '' };
    }
    throw new Error(`unexpected program ${program}`);
  };
  const lines = [];
  const opts = { cmd, home, platform: platform === 'linux' ? 'linux' : 'darwin', env: { PATH: '/usr/bin', YAWBLE_BUILD_VERSION: '9.9.9.9' }, log: (l) => lines.push(l) };
  const done = () => rmSync(home, { recursive: true, force: true });
  return { home, config, privateKey, state, opts, lines, done, v };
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

test('macOS: notarizes with the API key from notary.json, builds with --sign, uploads dmg, zip and SHA256SUMS-mac', async () => {
  const w = world({ platform: 'mac' });
  try {
    await assert.rejects(run(['--platform', 'mac'], w.opts), /notary\.json/); // no key set up yet: refused before any build
    assert.ok(!w.state.calls.some((c) => c.startsWith('node ')));
    const p8 = path.join(w.config, 'AuthKey_TEST.p8');
    writeFileSync(p8, 'fake key');
    writeFileSync(path.join(w.config, 'notary.json'), JSON.stringify({ key: p8, keyId: 'KEYID', issuer: 'ISSUER' }));
    let seenEnv = null;
    const cmd = w.opts.cmd;
    const opts = { ...w.opts, cmd: (program, args, o) => { if (program === 'node') seenEnv = o.env; return cmd(program, args, o); } };
    assert.equal(await run(['--platform', 'mac'], opts), 0);
    assert.deepEqual(w.state.uploads.sort(), ['SHA256SUMS-mac', `Yawble-${w.v}-mac-arm64.dmg`, `Yawble-${w.v}-mac-arm64.zip`]);
    assert.ok(w.state.calls.includes('node packaging/build.mjs --rid osx-arm64 --sign'));
    assert.equal(seenEnv.YAWBLE_NOTARY_KEY, p8);
    assert.equal(seenEnv.YAWBLE_NOTARY_KEY_ID, 'KEYID');
    assert.equal(seenEnv.YAWBLE_BUILD_VERSION, undefined); // the version comes from the tag, never from outside
    assert.match(seenEnv.PATH, /\/opt\/homebrew\/bin/);
  } finally { w.done(); }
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
