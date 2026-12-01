#!/usr/bin/env node
// One platform's part of a desktop release, unattended: the macOS or the Linux files of the newest Yawble release.
//
//   node scripts/release-platform.mjs --platform mac|linux [--tag v<yyyy.mm.dd.N>] [--dry-run] [--build-dir <folder>]
//
// scripts/release.ps1 (Windows) publishes the release with the Windows installer. Each other computer runs this, from a
// Yawble team's host task (the "MacOS Deploy" and "Linux Deploy" teams' release watcher script runs it when the newest
// release lacks its files), or by hand. It:
//   1. picks the newest published release (not a draft, not a prerelease) named v<yyyy.mm.dd.N>, or --tag;
//   2. stops with "nothing to do" when the release already has this platform's files, and refuses when it has only
//      some of them (that needs a person: nothing is overwritten);
//   3. builds at that tag in its own clone (--build-dir, default ~/yawble-release/<platform>-build), never in the
//      checkout it was started from, after checking the tag is on origin/main;
//   4. macOS: node packaging/build.mjs --rid osx-arm64 --sign, signed with the keychain's Developer ID identity and
//      notarized with the App Store Connect API key in ~/.config/yawble-release/notary.json
//      ({ "key": "<path to AuthKey_XXXX.p8>", "keyId": "...", "issuer": "..." }, or { "profile": "<keychain profile>" }).
//      Linux: node packaging/build.mjs --rid linux-x64, then SHA256SUMS-linux signed with the Linux release key
//      (~/.config/yawble-release/linux-signing.pem) and the signature checked against the key the app pins
//      (core/src/Yawble.Core/Updates/ReleaseSignature.cs) before anything is uploaded;
//   5. checks every file against its checksum list, uploads with gh release upload (never --clobber), and checks the
//      release then lists each file at its size.
// One run at a time per platform (a lock in ~/.config/yawble-release). Nothing prompts: gh must already be signed in.
// The last line is "RESULT: ..." (the release watcher shows it). Exit 0: uploaded, or nothing to do. Else it failed.
import { spawnSync } from 'node:child_process';
import { createHash, createPrivateKey, createPublicKey, sign as cryptoSign, verify as cryptoVerify } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const Repo = 'djlsystems/Yawble';
export const TagPattern = /^v\d{4}\.\d{2}\.\d{2}\.\d+$/;

/** Each platform: the OS it builds on, build.mjs's RID and flags, where the files land, and which release files are its. */
export const Platforms = {
  mac: {
    os: 'darwin', rid: 'osx-arm64', sign: true,
    files: (v) => [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac'],
    sums: 'SHA256SUMS-mac',
    owns: (name) => name === 'SHA256SUMS-mac' || /-mac-[a-z0-9]+\.(dmg|zip)$/.test(name),
  },
  linux: {
    os: 'linux', rid: 'linux-x64', sign: false,
    files: (v) => [`yawble-${v}-linux-x64.tar.gz`, 'SHA256SUMS-linux', 'SHA256SUMS-linux.sig'],
    sums: 'SHA256SUMS-linux',
    owns: (name) => name === 'SHA256SUMS-linux' || name === 'SHA256SUMS-linux.sig' || /-linux-[a-z0-9]+\.tar\.gz$/.test(name),
  },
};

/** The newest published release named like a release tag: { tag, version } or null. `releases` is gh release list's JSON. */
export function pickRelease(releases) {
  const ok = releases.filter((r) => !r.isDraft && !r.isPrerelease && TagPattern.test(r.tagName ?? ''));
  ok.sort((a, b) => Date.parse(b.publishedAt ?? 0) - Date.parse(a.publishedAt ?? 0) || compareTags(b.tagName, a.tagName));
  return ok.length ? { tag: ok[0].tagName, version: ok[0].tagName.slice(1) } : null;
}

/** Orders v<yyyy.mm.dd.N> tags by their numbers. */
export function compareTags(a, b) {
  const n = (t) => t.slice(1).split('.').map(Number);
  const [x, y] = [n(a), n(b)];
  for (let i = 0; i < 4; i++) if (x[i] !== y[i]) return x[i] - y[i];
  return 0;
}

/**
 * Where the release stands for a platform: 'done' (every file it needs is there), 'none' (none of its files) or
 * 'partial' (some of its files, or a file of its kind under another name): `present` and `missing` name them.
 */
export function assetState(platform, version, assetNames) {
  const p = Platforms[platform];
  const want = p.files(version);
  const present = assetNames.filter((n) => p.owns(n));
  const missing = want.filter((n) => !assetNames.includes(n));
  const state = missing.length === 0 && present.every((n) => want.includes(n)) ? 'done' : present.length === 0 ? 'none' : 'partial';
  return { state, present, missing, want };
}

/** SHA256SUMS text for files (two spaces between hash and name, as sha256sum writes it). */
export function sumsText(files) {
  return files.map((f) => `${createHash('sha256').update(readFileSync(f)).digest('hex')}  ${path.basename(f)}`).join('\n') + '\n';
}

/** Checks a checksum list against the files in `dir`: every line's file exists and has that hash. Returns the problems. */
export function checkSums(text, dir) {
  const problems = [];
  const lines = text.split('\n').filter((l) => l.trim());
  if (lines.length === 0) problems.push('the checksum list is empty');
  for (const line of lines) {
    const m = /^([0-9a-f]{64}) [ *](.+)$/.exec(line.trim());
    if (!m) { problems.push(`not a checksum line: ${line}`); continue; }
    const file = path.join(dir, m[2]);
    if (!existsSync(file)) { problems.push(`listed but missing: ${m[2]}`); continue; }
    const actual = createHash('sha256').update(readFileSync(file)).digest('hex');
    if (actual !== m[1]) problems.push(`${m[2]}: SHA-256 ${actual}, the list says ${m[1]}`);
  }
  return problems;
}

/** The Linux release signature: ECDSA P-256 with SHA-256 over the checksum file's bytes, DER, one line of base64. */
export function signSums(sumsBytes, privateKeyPem) {
  const key = createPrivateKey(privateKeyPem);
  if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') throw new Error('the Linux release key must be an EC P-256 private key');
  return cryptoSign('sha256', sumsBytes, { key, dsaEncoding: 'der' }).toString('base64');
}

/** Whether `signature` (base64) is a signature of `sumsBytes` by one of the pinned keys (base64 SubjectPublicKeyInfo). */
export function signatureValid(sumsBytes, signature, pinnedKeys) {
  const der = Buffer.from(signature.trim(), 'base64');
  return pinnedKeys.some((k) => {
    try {
      const key = createPublicKey({ key: Buffer.from(k, 'base64'), format: 'der', type: 'spki' });
      return cryptoVerify('sha256', sumsBytes, { key, dsaEncoding: 'der' }, der);
    } catch { return false; }
  });
}

/** The public keys the app pins, read from ReleaseSignature.cs at the tag being released. */
export function pinnedKeysFrom(csText) {
  const block = /PinnedKeys\s*=\s*\[([\s\S]*?)\];/.exec(csText);
  if (!block) throw new Error('ReleaseSignature.cs has no PinnedKeys list');
  return [...block[1].matchAll(/"([A-Za-z0-9+/=]{60,})"/g)].map((m) => m[1]);
}

/** Directories the programs this needs are usually in, added after PATH (a host task gets a small PATH). */
export function extraPath(home, platform) {
  const dirs = platform === 'darwin'
    ? ['/opt/homebrew/bin', '/usr/local/bin', '/usr/local/share/dotnet', path.join(home, '.dotnet')]
    : ['/usr/local/bin', '/usr/bin', path.join(home, '.dotnet'), path.join(home, '.local', 'bin')];
  return dirs;
}

function parseArgs(argv) {
  const o = { platform: null, tag: null, dryRun: false, buildDir: null };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--platform') o.platform = argv[++i];
    else if (a === '--tag') o.tag = argv[++i];
    else if (a === '--dry-run') o.dryRun = true;
    else if (a === '--build-dir') o.buildDir = argv[++i];
    else throw new Error(`unknown argument ${a}`);
  }
  if (!Platforms[o.platform]) throw new Error('--platform mac or --platform linux');
  if (o.tag && !TagPattern.test(o.tag)) throw new Error(`--tag must look like v2026.12.01.2, not ${o.tag}`);
  return o;
}

/**
 * The run. `cmd(program, args, { cwd, env, capture })` runs a program and returns { status, stdout }: the real one
 * spawns it; tests give a fake. `home` is where ~/.config/yawble-release and the default build folder are.
 */
export async function run(argv, { cmd = spawnCmd, home = os.homedir(), platform = process.platform, env = process.env, log = console.log } = {}) {
  const o = parseArgs(argv);
  const p = Platforms[o.platform];
  if (platform !== p.os) throw new Error(`the ${o.platform} files are built on ${p.os}; this is ${platform}`);
  const config = path.join(home, '.config', 'yawble-release');
  const childEnv = { ...env, PATH: [env.PATH ?? '', ...extraPath(home, platform)].filter(Boolean).join(path.delimiter) };
  for (const k of Object.keys(childEnv)) if (/^YAWBLE_BUILD_/.test(k)) delete childEnv[k]; // the version comes from the tag
  const gh = (args, opts = {}) => {
    const r = cmd('gh', args, { env: childEnv, capture: true, ...opts });
    if (r.status !== 0) throw new Error(`gh ${args.slice(0, 2).join(' ')} failed (exit ${r.status}): ${(r.stdout ?? '').trim().slice(-400)}`);
    return r.stdout ?? '';
  };

  // 1-2. Which release, and what it already has.
  let target;
  if (o.tag) target = { tag: o.tag, version: o.tag.slice(1) };
  else {
    const list = JSON.parse(gh(['release', 'list', '--repo', Repo, '--limit', '10', '--json', 'tagName,isDraft,isPrerelease,publishedAt']));
    target = pickRelease(list);
    if (!target) return result(log, 0, `nothing to do: ${Repo} has no published release`);
  }
  const assetsOf = () => JSON.parse(gh(['release', 'view', target.tag, '--repo', Repo, '--json', 'assets'])).assets ?? [];
  const before = assetState(o.platform, target.version, assetsOf().map((a) => a.name));
  if (before.state === 'done') return result(log, 0, `nothing to do: ${target.tag} already has its ${o.platform} files`);
  if (before.state === 'partial') {
    return result(log, 3, `${target.tag} has only some ${o.platform} files (${before.present.join(', ')}; missing ${before.missing.join(', ') || 'none'}): a person must look; nothing was changed`);
  }
  log(`> ${target.tag}: no ${o.platform} files yet; will build ${p.files(target.version).join(', ')}`);
  if (o.dryRun) return result(log, 0, `dry run: would build and upload the ${o.platform} files of ${target.tag}`);

  // Settings this platform needs, checked before the long build.
  const buildEnv = { ...childEnv };
  let linuxKey = null;
  if (o.platform === 'mac') {
    const file = path.join(config, 'notary.json');
    if (!existsSync(file)) throw new Error(`no ${file}: put the App Store Connect API key there ({ "key": "<.p8 path>", "keyId": "...", "issuer": "..." })`);
    const n = JSON.parse(readFileSync(file, 'utf8'));
    if (n.key) Object.assign(buildEnv, { YAWBLE_NOTARY_KEY: n.key, YAWBLE_NOTARY_KEY_ID: n.keyId ?? '', YAWBLE_NOTARY_ISSUER: n.issuer ?? '' });
    else if (n.profile) buildEnv.YAWBLE_NOTARY_PROFILE = n.profile;
    else throw new Error(`${file} names neither an API key nor a profile`);
  } else {
    const file = path.join(config, 'linux-signing.pem');
    if (!existsSync(file)) throw new Error(`no ${file}: the Linux release key signs SHA256SUMS-linux`);
    linuxKey = readFileSync(file, 'utf8');
  }

  // One run at a time per platform.
  mkdirSync(config, { recursive: true });
  const lock = path.join(config, `${o.platform}.lock`);
  if (existsSync(lock) && Date.now() - statSync(lock).mtimeMs < 3 * 3600_000) {
    return result(log, 4, `another ${o.platform} release run holds ${lock} (since ${statSync(lock).mtime.toISOString()}): nothing was changed`);
  }
  writeFileSync(lock, `${target.tag} ${new Date().toISOString()}\n`);
  try {
    // 3. Its own clone, at the tag, clean; the tag must be on origin/main.
    const dir = o.buildDir ?? path.join(home, 'yawble-release', `${o.platform}-build`);
    const git = (args, opts = {}) => {
      const r = cmd('git', args, { cwd: dir, env: childEnv, ...opts });
      if (r.status !== 0) throw new Error(`git ${args[0]} failed (exit ${r.status})`);
      return r.stdout ?? '';
    };
    if (!existsSync(path.join(dir, '.git'))) {
      mkdirSync(path.dirname(dir), { recursive: true });
      git(['clone', `https://github.com/${Repo}.git`, dir], { cwd: path.dirname(dir) });
    }
    git(['fetch', '--force', '--tags', 'origin', '+refs/heads/main:refs/remotes/origin/main']);
    git(['checkout', '--force', '--detach', target.tag]);
    git(['clean', '-ffdx']);
    if (cmd('git', ['merge-base', '--is-ancestor', target.tag, 'origin/main'], { cwd: dir, env: childEnv }).status !== 0) {
      return result(log, 5, `${target.tag} is not on origin/main: nothing was built`);
    }

    // 4. Build.
    for (const sub of ['shell', 'packaging']) {
      if (cmd('npm', ['ci'], { cwd: path.join(dir, sub), env: buildEnv }).status !== 0) throw new Error(`npm ci in ${sub} failed`);
    }
    const buildArgs = ['packaging/build.mjs', '--rid', p.rid, ...(p.sign ? ['--sign'] : [])];
    if (cmd('node', buildArgs, { cwd: dir, env: buildEnv }).status !== 0) throw new Error(`node ${buildArgs.join(' ')} failed`);
    const out = path.join(dir, 'artifacts', 'installers', p.rid);
    const want = p.files(target.version);
    if (o.platform === 'linux') {
      const sums = readFileSync(path.join(out, p.sums));
      const sig = signSums(sums, linuxKey);
      const keys = pinnedKeysFrom(readFileSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), 'utf8'));
      if (!signatureValid(sums, sig, keys)) throw new Error('the signature of SHA256SUMS-linux does not verify with the key the app pins: wrong linux-signing.pem?');
      writeFileSync(path.join(out, 'SHA256SUMS-linux.sig'), sig + '\n');
    }
    const files = want.map((n) => path.join(out, n));
    const missing = files.filter((f) => !existsSync(f));
    if (missing.length) throw new Error(`the build did not make ${missing.map((f) => path.basename(f)).join(', ')} (it made ${readdirSync(out).join(', ')})`);
    const problems = checkSums(readFileSync(path.join(out, p.sums), 'utf8'), out);
    if (problems.length) throw new Error(`${p.sums} does not match the files: ${problems.join('; ')}`);

    // 5. Upload, once more only if nothing of this platform arrived meanwhile, and check what the release lists.
    const now = assetState(o.platform, target.version, assetsOf().map((a) => a.name));
    if (now.state !== 'none') return result(log, now.state === 'done' ? 0 : 3, `${target.tag} got ${o.platform} files while this built (${now.present.join(', ')}): nothing uploaded`);
    gh(['release', 'upload', target.tag, ...files, '--repo', Repo], { capture: false });
    const listed = new Map(assetsOf().map((a) => [a.name, a.size]));
    const wrong = files.filter((f) => listed.get(path.basename(f)) !== statSync(f).size);
    if (wrong.length) throw new Error(`after the upload the release does not list ${wrong.map((f) => path.basename(f)).join(', ')} at its size`);
    return result(log, 0, `uploaded ${want.join(', ')} to ${target.tag}`);
  } finally {
    rmSync(lock, { force: true });
  }
}

function result(log, code, text) {
  log(`RESULT: ${text}`);
  return code;
}

function spawnCmd(program, args, { cwd, env, capture } = {}) {
  const r = spawnSync(program, args, { cwd, env, encoding: 'utf8', stdio: capture ? ['ignore', 'pipe', 'inherit'] : ['ignore', 'inherit', 'inherit'] });
  if (r.error) return { status: 127, stdout: String(r.error.message) };
  return { status: r.status ?? 1, stdout: r.stdout ?? '' };
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    process.exitCode = await run(process.argv.slice(2));
  } catch (e) {
    console.log(`RESULT: failed: ${e.message}`);
    process.exitCode = 1;
  }
}
