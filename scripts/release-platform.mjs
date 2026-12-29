#!/usr/bin/env node
// One platform's part of a desktop release, unattended: the macOS or the Linux files of the newest Yawble release.
//
//   node scripts/release-platform.mjs --platform mac|linux [--tag v<yyyy.mm.dd.N>] [--dry-run] [--build-dir <folder>]
//   node scripts/release-platform.mjs --platform mac|linux --check-setup
//
// --check-setup checks this computer is ready, without a release and without building or uploading anything: gh signed
// in, git, npm and dotnet found, Node 22 or later; macOS: notary.json, notarytool signs in with it, and codesign signs a
// scratch file with the Developer ID key without a keychain prompt (run it once while someone is at the Mac, to answer
// Always Allow); Linux: the release key signs and its signature verifies with the key the app pins, and xvfb-run is there.
//
// scripts/release.ps1 (Windows) publishes the release with the Windows installer. Each other computer runs this, from a
// Yawble team's host task (the "MacOS Deploy" and "Linux Deploy" teams' release watcher script runs it when the newest
// release lacks its files), or by hand. It:
//   1. picks the newest published release (not a draft, not a prerelease) named v<yyyy.mm.dd.N>, or --tag;
//   2. stops with "nothing to do" when the release already has this platform's files (each in state "uploaded"; every
//      read of the release is `gh api repos/<repo>/releases/tags/<tag>`, so state, size and digest come from one
//      answer; a platform file with no state cannot be judged: exit 3). When it has only some of them it takes the lock
//      and, BEFORE any checkout or clean (they would wipe the only build that can finish it), checks all of: the build
//      record beside the built files (written after the smoke checks passed: tag, commit, SHA-256 of the checksum list)
//      names this tag and the commit the tag has on origin now; the checksum list's .sig verifies with the key pinned in
//      ReleaseSignature.cs at that commit (git show); every platform file is on disk and matches the list; every
//      platform file on GitHub is an expected name and, when complete, has the same size and SHA-256 as the local one
//      (no digest: cannot be checked). All true: only the missing files are uploaded, with the .sig on disk (never signed
//      again; no key, notary, codesign, npm or build is needed). Any difference or anything unchecked: exit 3, nothing
//      uploaded, nothing on disk changed. A release with NONE of the files but a build on disk that passes the same
//      checks gets that build uploaded instead of a new one (a new build has other hashes); no record or a failed check
//      builds as below. --dry-run on a partial release says what it would do and changes nothing;
//   3. builds at that tag in its own clone (--build-dir, default ~/yawble-release/<platform>-build), never in the
//      checkout it was started from, after checking the tag is on origin/main;
//   4. macOS: node packaging/build.mjs --rid osx-arm64 --sign, signed with the keychain's Developer ID identity and
//      notarized with the App Store Connect API key in ~/.config/yawble-release/notary.json
//      ({ "key": "<path to AuthKey_XXXX.p8>", "keyId": "...", "issuer": "..." }, or { "profile": "<keychain profile>" }).
//      Linux: node packaging/build.mjs --rid linux-x64. Then, on both, the checksum list (SHA256SUMS-mac or
//      SHA256SUMS-linux) signed with the release key (~/.config/yawble-release/release-signing.pem, or its first name
//      linux-signing.pem) into <list>.sig, and that file checked against the key the app pins
//      (core/src/Yawble.Core/Updates/ReleaseSignature.cs) before anything is uploaded: a .sig that does not verify, or
//      any of the platform's files missing, uploads nothing;
//   5. checks every file against its checksum list, then starts the built app the way a person would get it (Linux:
//      unpacked from the tarball; macOS: the signed Yawble.app): packaging/smoke-installed.mjs must see its window
//      with the bundled core (a display is needed: on Linux without one it runs under xvfb-run, and with neither it
//      stops before uploading), and ELECTRON_RUN_AS_NODE=1 must not make it act as Node;
//   6. uploads with gh release upload (never --clobber), ONE gh call per file, each with its own time limit (5 minutes
//      and 1 more per 25 MB). Before each try it reads the release again and sends only the files the release does not
//      list; the read after the last upload checks every file is listed as "uploaded" at its size and with its SHA-256.
//      A file GitHub lists in another state (half-sent: the REST docs name the states "uploaded" and "open", and say a
//      502 may leave an empty "starter" one) is never counted as there and never deleted: it is waited for, and the
//      others go on. A second upload of its name is refused ("asset under the same name already exists" from gh, or
//      HTTP 422 "ReleaseAsset.name already exists"): that is not sent again but waited for the same way. A file that is
//      "uploaded" at the right size with no digest YET (the docs allow null) is waited for in the same budget, then exit
//      3; a digest that differs is exit 3 at once, and so is a missing digest BEFORE anything is uploaded. A stop for a
//      file with no state says "nothing was changed" only on the reads where that holds (before any upload).
// A connection failure (no such host, connection refused or reset, a timeout, HTTP 5xx, also a proxy's 502; decided from
// gh's output AFTER masking) of any gh call, and of git clone and git fetch, waits and tries again: 5 s, doubling up to
// 5 minutes, about 15 minutes in all for the whole run (not per file). Sign-in trouble, not found, any other HTTP 4xx
// and anything not recognised fail at once. Waiting is injected into run() (`wait`), so tests wait for nothing.
// npm, the build and notarization are not retried (exit 1).
// macOS also signs a scratch file first, with a time limit, so a keychain prompt for the Developer ID key fails the run
// at once instead of hanging the build (answer it with Always Allow once, at the Mac).
// One run at a time per platform (a lock in ~/.config/yawble-release naming its owner process; a lock whose owner is
// gone, as after a run killed mid-build, is taken over at once). Nothing prompts: gh must already be signed in.
// The last line is "RESULT: ..." (the release watcher shows it). Exit codes: 0 uploaded, or nothing to do; 1 failed;
// 3 a person must look; 4 another run holds the lock; 5 the tag is not on origin/main; 6 the connection failed until the
// time was up, or a half-sent file did not complete: trying again later may work; 7 --check-setup found problems.
//
// The secrets come first from environment variables (a host task binds each to a field of a Connection), then from the
// files above; when both are there the variable wins: APPLE_NOTARY_KEY (the .p8's contents), APPLE_NOTARY_KEY_ID and
// APPLE_NOTARY_ISSUER; LINUX_RELEASE_SIGNING_KEY (the release key's PEM, for both platforms); GH_TOKEN (for gh, ahead of
// gh's own sign-in). notarytool needs the .p8 as a file: it goes into a user-only temp folder (0700, the file 0600) that
// is deleted when the run ends, also on a failure, a time-out or SIGINT/SIGTERM/SIGHUP (a run killed outright leaves
// it to the next run, which deletes it). The PEM is only ever read by this process and is never written. The values
// are kept from every program that does not need them, and masked in everything this prints.
import { spawn, spawnSync } from 'node:child_process';
import { createHash, createPrivateKey, createPublicKey, sign as cryptoSign, verify as cryptoVerify } from 'node:crypto';
import { chmodSync, closeSync, existsSync, fstatSync, mkdirSync, mkdtempSync, openSync, readFileSync, readdirSync, renameSync, rmSync, statSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

/**
 * The smoke checks' scratch folder. macOS keeps a Unix socket's path under 104 bytes, and a host task's os.tmpdir() there
 * is /var/folders/<..>/T/ (49 characters): the started app's core socket under TMPDIR would pass the limit, and the app
 * then shows no window. So on macOS the folder is short and in /tmp (`shortTmp`); elsewhere it is in the system's temp
 * folder. `platform` is the OS the release is built and checked on (run()'s `platform`), never assumed from the host.
 */
export function checksScratch(platform, tmpdir, pid, shortTmp = '/tmp') {
  return platform === 'darwin' ? path.posix.join(shortTmp, `yawble-rc-${pid}`) : path.join(tmpdir, `yawble-release-checks-${pid}`);
}

export const Repo = 'djlsystems/Yawble';
export const TagPattern = /^v\d{4}\.\d{2}\.\d{2}\.\d+$/;

/** Each platform: the OS it builds on, build.mjs's RID and flags, where the files land, and which release files are its. */
export const Platforms = {
  mac: {
    os: 'darwin', rid: 'osx-arm64', sign: true,
    files: (v) => [`Yawble-${v}-mac-arm64.dmg`, `Yawble-${v}-mac-arm64.zip`, 'SHA256SUMS-mac', 'SHA256SUMS-mac.sig'],
    sums: 'SHA256SUMS-mac',
    owns: (name) => name === 'SHA256SUMS-mac' || name === 'SHA256SUMS-mac.sig' || /-mac-[a-z0-9]+\.(dmg|zip)$/.test(name),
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

/** The build record, beside the built files: { tag, commit, sumsSha256 }. Written once the build has passed its checks. */
export const RecordName = 'release-record.json';

/**
 * assetState on the release's assets ({ name, state, size, digest }): only a file in state "uploaded" counts as there for
 * 'done'. Listed in any other state it is half-sent: it still makes the release 'partial' (never 'none', never 'done'),
 * and `half` names it.
 */
export function releaseState(platform, version, assets) {
  const s = assetState(platform, version, assets.map((a) => a.name));
  const half = s.present.filter((n) => assets.find((a) => a.name === n)?.state !== 'uploaded');
  return { ...s, state: s.state === 'done' && half.length ? 'partial' : s.state, half };
}

/**
 * What differs between the release's files of this platform and the build in `files`: a name that is not one of the
 * build's, and for each complete ("uploaded") file another size or SHA-256, or no digest (then it cannot be checked).
 * A half-sent file is not judged here: it is waited for. Returns the problems. With `late` (a Set), a complete file of
 * the right size with no digest is not a problem: its name goes into `late` (GitHub may give the digest a little later).
 */
export function githubProblems(assets, files, p, late = null) {
  const byName = new Map(files.map((f) => [path.basename(f), f]));
  const problems = [];
  for (const a of assets) {
    if (!p.owns(a.name) && !byName.has(a.name)) continue;
    const f = byName.get(a.name);
    if (!f) { problems.push(`${a.name} is on the release but is not one of this build's files`); continue; }
    if (a.state !== 'uploaded' || !existsSync(f)) continue;
    const bytes = readFileSync(f);
    if (a.size !== bytes.length) { problems.push(`${a.name}: GitHub has ${a.size} bytes, the build has ${bytes.length}`); continue; }
    if (typeof a.digest !== 'string' || !a.digest) { if (late) late.add(a.name); else problems.push(`${a.name}: GitHub gives no digest, so it cannot be checked`); continue; }
    const sha = createHash('sha256').update(bytes).digest('hex');
    if (a.digest.toLowerCase() !== `sha256:${sha}`) problems.push(`${a.name}: GitHub's SHA-256 is ${a.digest}, the build's is sha256:${sha}`);
  }
  return problems;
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

/** The release signature (SHA256SUMS-linux and SHA256SUMS-mac): ECDSA P-256 with SHA-256 over the checksum file's bytes, DER, one line of base64. */
export function signSums(sumsBytes, privateKeyPem) {
  const key = createPrivateKey(privateKeyPem);
  if (key.asymmetricKeyType !== 'ec' || key.asymmetricKeyDetails?.namedCurve !== 'prime256v1') throw new Error('the release key must be an EC P-256 private key');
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

/**
 * The PATH the build's programs get (a host task gets a small one): first the folder of the node running this, so npm
 * and build.mjs use the same Node, and the person's own .NET in ~/.dotnet (the SDK releases are built with, ahead of a
 * system one); then the given PATH; then the usual places.
 */
export function buildPath(givenPath, home, platform, nodeDir, delimiter = path.delimiter) {
  const join = platform === 'win32' ? path.win32.join : path.posix.join;
  const front = [nodeDir, join(home, '.dotnet')];
  const back = platform === 'darwin'
    ? ['/opt/homebrew/bin', '/usr/local/bin', '/usr/local/share/dotnet']
    : ['/usr/local/bin', '/usr/bin', join(home, '.local', 'bin')];
  const seen = new Set();
  return [...front, ...(givenPath ?? '').split(delimiter), ...back].filter((d) => d && !seen.has(d) && seen.add(d)).join(delimiter);
}

// ---- secrets: variables first, then files ----

/** The variables the secrets come from (each bound to a Connection's field by the host task). None is reserved for the app. */
export const SecretVars = {
  notaryKey: 'APPLE_NOTARY_KEY', notaryKeyId: 'APPLE_NOTARY_KEY_ID', notaryIssuer: 'APPLE_NOTARY_ISSUER',
  releaseKey: 'LINUX_RELEASE_SIGNING_KEY', ghToken: 'GH_TOKEN',
};

/** What a person does to give this computer its secrets: the Connection the host task binds the variables to. */
export const SetupConnection = {
  mac: 'Add the Connection Release keys (Mac) with fields key, keyId, issuer, signingKey, githubToken',
  linux: 'Add the Connection Release keys (Linux) with fields signingKey, githubToken',
};

/** How a source is said in --check-setup: "Connection variable <NAME>" or the file's path. Never a value. */
export const fromVariable = (name) => `Connection variable ${name}`;

/** A variable's value, or null when it is not set or blank. */
function varOf(env, name) {
  const v = env[name];
  return typeof v === 'string' && v.trim() ? v : null;
}

/**
 * The notarization sign-in: the variables when any is set (all three then needed), else notary.json. Returns
 * { source, keyText | key (a .p8 path) | profile, keyId, issuer }; throws, saying what to do, when there is none.
 */
export function notarySecret(env, config) {
  const names = [SecretVars.notaryKey, SecretVars.notaryKeyId, SecretVars.notaryIssuer];
  if (names.some((n) => varOf(env, n))) {
    const lacking = names.filter((n) => !varOf(env, n));
    if (lacking.length) throw new Error(`${lacking.join(' and ')} not set (the notary key needs ${names.join(', ')}): ${SetupConnection.mac}`);
    return { source: fromVariable(SecretVars.notaryKey), keyText: env[SecretVars.notaryKey], keyId: env[SecretVars.notaryKeyId].trim(), issuer: env[SecretVars.notaryIssuer].trim() };
  }
  const file = path.join(config, 'notary.json');
  if (!existsSync(file)) throw new Error(`missing: ${SetupConnection.mac} (or put ${file}: { "key": "<.p8 path>", "keyId": "...", "issuer": "..." })`);
  return { source: file, ...readNotary(config) };
}

/** The release key's PEM: LINUX_RELEASE_SIGNING_KEY, else the file. Returns { source, pem }. */
export function releaseKeySecret(env, config, platform) {
  const v = varOf(env, SecretVars.releaseKey);
  if (v) return { source: fromVariable(SecretVars.releaseKey), pem: v };
  const file = releaseKeyFile(config);
  if (!existsSync(file)) {
    throw new Error(`missing: set ${SecretVars.releaseKey} from a field of the Connection (${SetupConnection[platform] ?? SetupConnection.linux}, and a field for the release key's PEM), or put ${file} (or linux-signing.pem); the release key signs SHA256SUMS-linux and SHA256SUMS-mac`);
  }
  return { source: file, pem: readFileSync(file, 'utf8') };
}

/**
 * Every secret value in the environment, and each line of 8 or more characters of a multi-line one (a PEM, with LF
 * or CRLF line ends: a child that prints it with other line ends still has each line masked), for masking.
 */
export function secretValues(env) {
  const out = new Set();
  for (const name of Object.values(SecretVars)) {
    const v = varOf(env, name);
    if (!v) continue;
    out.add(v.trim());
    for (const line of v.split(/\r?\n|\r/)) if (line.trim().length >= 8 && !line.trim().startsWith('-----')) out.add(line.trim());
  }
  return [...out].filter((v) => v.length >= 4).sort((a, b) => b.length - a.length);
}

/** `text` with each of `values` replaced by ***, the longest first (so one inside another is masked whole). */
export function maskSecrets(text, values) {
  let s = String(text);
  for (const v of values) s = s.split(v).join('***');
  return s;
}

/**
 * What a child printed (stdout, then stderr), for a message: masked WHOLE first, then trimmed and cut to its last
 * `max` characters. Every place that puts child output into a message goes through this, so a cut never splits a
 * secret before it is masked (a split one would no longer match and its fragment would be printed).
 */
export function childOutput(r, values, max) {
  const s = maskSecrets(`${r?.stdout ?? ''}${r?.stderr ? `\n${r.stderr}` : ''}`, values).trim();
  return s.length > max ? s.slice(-max) : s;
}

/** The environment without the secret variables: what every program but the one that needs a secret gets. */
export function withoutSecrets(env) {
  const out = { ...env };
  for (const name of Object.values(SecretVars)) delete out[name];
  return out;
}

const SecretDirPrefix = 'yawble-release-secrets-';
const ExitSignals = ['SIGINT', 'SIGTERM', 'SIGHUP'];

function pidAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

/**
 * A user-only temp folder for the secrets a program needs as a file (0700; each file 0600 where the OS has modes; on
 * Windows the user's own temp folder). Made on the first write; deleted by close(), on process exit and on SIGINT,
 * SIGTERM and SIGHUP (then the process exits 128+signal). A folder an earlier run left (it was killed outright) is
 * deleted when the next one starts. `proc` and `alive` are for tests.
 */
export function secretDir({ tmp = os.tmpdir(), proc = process, alive = pidAlive } = {}) {
  let dir = null;
  const remove = () => { if (dir) rmSync(dir, { recursive: true, force: true }); };
  const onSignal = (signal) => { remove(); proc.exit(128 + (os.constants.signals[signal] ?? 1)); };
  const listen = () => { for (const s of ExitSignals) proc.on(s, onSignal); proc.on('exit', remove); };
  const unlisten = () => { for (const s of ExitSignals) proc.off(s, onSignal); proc.off('exit', remove); };
  // Left over by an earlier run that was killed (its process is gone): deleted now.
  try {
    for (const name of readdirSync(tmp)) {
      const m = new RegExp(`^${SecretDirPrefix}(\\d+)-`).exec(name);
      if (m && Number(m[1]) !== proc.pid && !alive(Number(m[1]))) {
        try { rmSync(path.join(tmp, name), { recursive: true, force: true }); } catch { /* another user's: not ours to delete */ }
      }
    }
  } catch { /* no temp folder to look in */ }
  return {
    get dir() { return dir; },
    /** Writes `text` to a user-only file `name` in the folder and returns its path. */
    write(name, text) {
      if (!dir) {
        dir = mkdtempSync(path.join(tmp, `${SecretDirPrefix}${proc.pid}-`));
        listen();
        chmodSync(dir, 0o700);
      }
      const file = path.join(dir, name);
      writeFileSync(file, text, { mode: 0o600 });
      chmodSync(file, 0o600);
      return file;
    },
    close() { remove(); if (dir) unlisten(); dir = null; },
  };
}

// ---- waiting out a connection failure ----

/** All the waiting one run may do for the connection, in all, whatever file or call: about 15 minutes. */
export const RetryBudgetMs = 15 * 60_000;
/** The first wait; each next one doubles, up to RetryMaxWaitMs (5, 10, 20, 40, 80, 160, 300, 285 s: the budget). */
export const RetryFirstWaitMs = 5_000;
export const RetryMaxWaitMs = 300_000;
/** A read of the release (list, view) that has not answered by then counts as a timeout. */
export const ReadLimitMs = 120_000;

/**
 * The time limit of ONE file's upload, so a stuck connection counts as a timeout: 5 minutes, and 1 more minute for each
 * 25 MB (a floor of about 0.4 MB/s, slower than a bad home line), at most an hour. The .dmg is over 100 MB: about 10
 * minutes. A limit too short would kill a slow but working upload and leave a half-sent file; one too long only
 * delays noticing a stuck connection, and the next read of the release then finds out what arrived.
 */
export function uploadLimitMs(bytes) {
  return Math.min(60 * 60_000, 5 * 60_000 + Math.ceil(bytes / (25 * 1024 * 1024)) * 60_000);
}

/** Waits `ms` (real); tests give `wait` to run() so nothing really waits. */
const realWait = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

/** A gh call that failed; `connection` is whether it is a connection failure (worth waiting for) or not. */
export class GhFailure extends Error {
  constructor(message, connection) { super(message); this.connection = connection; }
}

/** An end of the run that is a result, not an error: the exit code and the RESULT text. */
class Stop extends Error {
  constructor(code, text) { super(text); this.code = code; }
}

/**
 * Whether a failed gh call (or git call) is a connection failure, from its output (already masked) and the result:
 * no such host, connection refused or reset, a timeout, HTTP 5xx (a proxy's 502 too). Not one: sign-in trouble, not
 * found, any other HTTP 4xx, and anything not recognised.
 */
export function ghFailureIsConnection(text, r = {}) {
  if (/\bHTTP\s*5\d\d\b/i.test(text) || /\b(bad gateway|service unavailable|gateway time-?out)\b/i.test(text)) return true;
  if (/\bHTTP\s*4\d\d\b/i.test(text) || /gh auth login|not logged in|bad credentials|requires authentication|authentication failed|\bnot found\b|already.?exists|validation failed/i.test(text)) return false;
  if (r.timedOut) return true;
  return /no such host|could not resolve host|name or service not known|temporary failure in name resolution|getaddrinfo|ENOTFOUND|EAI_AGAIN|connection refused|ECONNREFUSED|connection reset|ECONNRESET|reset by peer|broken pipe|timed? ?out|timeout|deadline exceeded|tls handshake|unexpected eof|network is unreachable|no route to host|dial tcp|proxyconnect|unable to connect|early eof|remote end hung up|RPC failed/i.test(text);
}

function parseArgs(argv) {
  const o = { platform: null, tag: null, dryRun: false, buildDir: null, checkSetup: false };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--platform') o.platform = argv[++i];
    else if (a === '--tag') o.tag = argv[++i];
    else if (a === '--dry-run') o.dryRun = true;
    else if (a === '--build-dir') o.buildDir = argv[++i];
    else if (a === '--check-setup') o.checkSetup = true;
    else throw new Error(`unknown argument ${a}`);
  }
  if (!Platforms[o.platform]) throw new Error('--platform mac or --platform linux');
  if (o.tag && !TagPattern.test(o.tag)) throw new Error(`--tag must look like v2026.12.01.2, not ${o.tag}`);
  return o;
}

/**
 * The run. `cmd(program, args, { cwd, env, capture })` runs a program and returns { status, stdout }: the real one
 * spawns it; tests give a fake. `home` is where ~/.config/yawble-release and the default build folder are. `owner`
 * ({ pid, alive(pid), startOf(pid) }) is this process and how the lock's owner is checked: tests give a fake.
 * The smoke checks' scratch folder (checksScratch) is in `tmp`, or for macOS in `shortTmp` (/tmp; tests give their own).
 */
export async function run(argv, { cmd = spawnCmd, home = os.homedir(), platform = process.platform, env = process.env, log = console.log, nodeDir = path.dirname(process.execPath), exists = existsSync, pinned = null, tmp = os.tmpdir(), shortTmp = '/tmp', proc = process, owner = realOwner, wait = realWait } = {}) {
  const o = parseArgs(argv);
  const p = Platforms[o.platform];
  if (platform !== p.os) throw new Error(`the ${o.platform} files are built on ${p.os}; this is ${platform}`);
  const config = path.join(home, '.config', 'yawble-release');
  // The secret variables reach only gh (GH_TOKEN); the keys go by file (the .p8) or stay in this process (the PEM).
  const childEnv = { ...withoutSecrets(env), PATH: buildPath(env.PATH, home, platform, nodeDir) };
  if (exists(path.join(home, '.dotnet', 'dotnet'))) childEnv.DOTNET_ROOT = path.join(home, '.dotnet');
  for (const k of Object.keys(childEnv)) if (/^YAWBLE_BUILD_/.test(k)) delete childEnv[k]; // the version comes from the tag
  const ghEnv = varOf(env, SecretVars.ghToken) ? { ...childEnv, [SecretVars.ghToken]: env[SecretVars.ghToken] } : childEnv;
  const masked = secretValues(env);
  const mask = (text) => maskSecrets(text, masked);
  const say = (line) => log(mask(line));
  // gh gets GH_TOKEN, so its output is ALWAYS captured and masked (never inherited: a gh that echoed the token would
  // print it straight to the terminal). `capture` comes last so no caller can turn it off.
  const gh = (args, opts = {}) => {
    const r = cmd('gh', args, { env: ghEnv, ...opts, capture: true });
    if (r.status !== 0) throw new Error(`gh ${args.slice(0, 2).join(' ')} failed (exit ${r.status}): ${childOutput(r, masked, 400)}`);
    if (r.stderr?.trim()) say(r.stderr.trimEnd()); // gh's warnings: still shown, masked
    return r.stdout ?? '';
  };
  // One gh call that may need to be tried again: awaits cmd (a call with a time limit returns a promise), and on a
  // failure throws a GhFailure that says, from the MASKED output, whether it is a connection failure.
  const ghOnce = async (args, opts = {}) => {
    const r = await cmd('gh', args, { env: ghEnv, ...opts, capture: true });
    if (r.status !== 0 || r.timedOut) {
      const said = childOutput(r, masked, 400);
      const full = maskSecrets(`${r?.stdout ?? ''}\n${r?.stderr ?? ''}`, masked);
      throw new GhFailure(`gh ${args.slice(0, 2).join(' ')} failed (exit ${r.status}${r.timedOut ? ', timed out' : ''}): ${said}`, ghFailureIsConnection(full, r));
    }
    if (r.stderr?.trim()) say(r.stderr.trimEnd());
    return r.stdout ?? '';
  };
  // All waiting of one run comes out of one budget, whatever file or call needs it.
  const budget = { left: RetryBudgetMs };
  const pause = async (n) => {
    const ms = Math.min(RetryFirstWaitMs * 2 ** n, RetryMaxWaitMs, budget.left);
    budget.left -= ms;
    say(`> connection trouble: waiting ${Math.round(ms / 1000)} s (${Math.round(budget.left / 1000)} s of the waiting budget left)`);
    await wait(ms);
  };
  /** Runs `fn` until it works; a connection failure waits and tries again, until the budget is spent (then Stop 6). */
  const retry = async (what, fn) => {
    for (let n = 0; ; n++) {
      try { return await fn(); } catch (e) {
        if (!(e instanceof GhFailure) || !e.connection) throw e;
        if (budget.left <= 0) throw new Stop(6, `${what}: the connection failed until the ${RetryBudgetMs / 60_000} minutes of waiting were up (${e.message}); trying again later may work`);
        await pause(n);
      }
    }
  };
  const secrets = secretDir({ tmp, proc });
  try {
    const ctx = { o, p, cmd, home, config, env, childEnv, platform, exists, log: say, gh, ghOnce, retry, pause, budget, pinned, secrets, masked, owner, tmp, shortTmp };
    return o.checkSetup ? await checkSetup(ctx) : await release(ctx);
  } catch (e) {
    if (e instanceof Error) e.message = mask(e.message);
    throw e;
  } finally {
    secrets.close();
  }
}

/** A release run (not --check-setup): see the top of this file. */
async function release(ctx) {
  try { return await releaseRun(ctx); } catch (e) {
    if (e instanceof Stop) return result(ctx.log, e.code, e.message);
    throw e;
  }
}

async function releaseRun({ o, p, cmd, home, config, env, childEnv, platform, exists, log, ghOnce, retry, pause, budget, secrets, masked, owner, tmp, shortTmp }) {
  // 1-2. Which release, and what it already has. Every read is tried again on a connection failure (retry).
  let target;
  if (o.tag) target = { tag: o.tag, version: o.tag.slice(1) };
  else {
    const list = JSON.parse(await retry('reading the release list', () => ghOnce(['release', 'list', '--repo', Repo, '--limit', '10', '--json', 'tagName,isDraft,isPrerelease,publishedAt'], { timeoutMs: ReadLimitMs })));
    target = pickRelease(list);
    if (!target) return result(log, 0, `nothing to do: ${Repo} has no published release`);
  }
  // The one reader of the release's files: state, size and digest of every asset come from the same answer. A platform
  // file with no state cannot be judged (it is not taken for half-sent): a person must look.
  // `after` ends the stop message with what is true at that read ('; nothing was changed' only before anything is done).
  const assetsOf = async (after = '') => {
    const assets = await retry(`reading ${target.tag}`, async () => JSON.parse(await ghOnce(['api', `repos/${Repo}/releases/tags/${target.tag}`], { timeoutMs: ReadLimitMs })).assets ?? []);
    const wantAll = p.files(target.version);
    const stateless = assets.filter((a) => (p.owns(a.name) || wantAll.includes(a.name)) && typeof a.state !== 'string').map((a) => a.name);
    if (stateless.length) throw new Stop(3, `GitHub gives no state for ${stateless.join(', ')} on ${target.tag}, so it cannot be checked whether they are complete: a person must look${after}`);
    return assets;
  };
  const Untouched = '; nothing was changed';
  const before = releaseState(o.platform, target.version, await assetsOf(Untouched));
  if (before.state === 'done') return result(log, 0, `nothing to do: ${target.tag} already has its ${o.platform} files`);
  const partialText = `${target.tag} has only some ${o.platform} files (${before.present.join(', ')}; missing ${before.missing.join(', ') || 'none'}${before.half.length ? `; ${before.half.join(', ')} not complete on GitHub` : ''})`;
  if (before.state === 'partial') {
    if (o.dryRun) return result(log, 0, `dry run: ${partialText}: would take the lock, check the build on disk (its record, the signature, every file's size and SHA-256 against GitHub) and upload only the missing files if all of it matches, else exit 3; nothing was changed`);
  } else {
    log(`> ${target.tag}: no ${o.platform} files yet; will build ${p.files(target.version).join(', ')}`);
    if (o.dryRun) return result(log, 0, `dry run: would build and upload the ${o.platform} files of ${target.tag}`);
  }

  // One run at a time per platform. The lock comes first, before anything on disk is looked at or changed.
  mkdirSync(config, { recursive: true });
  const lock = path.join(config, `${o.platform}.lock`);
  const refused = takeLock(lock, o.platform, target.tag, owner, log);
  if (refused) return result(log, 4, refused);
  try {
    const dir = o.buildDir ?? path.join(home, 'yawble-release', `${o.platform}-build`);
    const out = path.join(dir, 'artifacts', 'installers', p.rid);
    const want = p.files(target.version);
    const files = want.map((n) => path.join(out, n));
    const git = (args, opts = {}) => {
      const r = cmd('git', args, { cwd: dir, env: childEnv, ...opts });
      if (r.status !== 0) throw new Error(`git ${args[0]} failed (exit ${r.status})`);
      return r.stdout ?? '';
    };
    // clone, fetch and ls-remote use the network: captured (and masked), and a connection failure waits like gh's (exit 6 at the end).
    const gitNet = (args, opts = {}) => retry(`git ${args[0]}`, async () => {
      const r = await cmd('git', args, { cwd: dir, env: childEnv, ...opts, capture: true });
      const said = childOutput(r, masked, 400);
      if (r.status !== 0) throw new GhFailure(`git ${args[0]} failed (exit ${r.status})${said ? `: ${said}` : ''}`, ghFailureIsConnection(maskSecrets(`${r.stdout ?? ''}\n${r.stderr ?? ''}`, masked), r));
      if (said && args[0] !== 'ls-remote') log(said);
      return r.stdout ?? '';
    });

    // 2b. A build already on disk, judged BEFORE any checkout or clean (they would wipe the only build that can finish
    // the release). Changes nothing: reads the record, the files, the tag's commit on origin, and the pinned keys at that commit.
    const recordFile = path.join(out, RecordName);
    const checkDisk = async () => {
      const problems = [];
      let keys = null;
      if (!existsSync(path.join(dir, '.git')) || !existsSync(out)) return { problems: ['there is no build on disk'], keys };
      let rec = null;
      try { rec = JSON.parse(readFileSync(recordFile, 'utf8')); } catch { return { problems: ['there is no readable build record next to the built files (it is written when a build has passed its checks)'], keys }; }
      if (rec?.tag !== target.tag) problems.push(`the build record is for ${rec?.tag ?? 'no tag'}, not ${target.tag}`);
      const remote = await gitNet(['ls-remote', 'origin', `refs/tags/${target.tag}`, `refs/tags/${target.tag}^{}`]);
      const refs = remote.split('\n').map((l) => l.trim().split(/\s+/)).filter((x) => x.length === 2);
      const originCommit = (refs.find((x) => x[1].endsWith('^{}')) ?? refs[0])?.[0] ?? null;
      if (!originCommit) problems.push(`origin has no tag ${target.tag}`);
      else if (rec?.commit !== originCommit) problems.push(`the build record is for commit ${rec?.commit ?? 'none'}, the tag is at ${originCommit} on origin`);
      try { keys = pinnedKeysFrom(git(['show', `${rec?.commit}:core/src/Yawble.Core/Updates/ReleaseSignature.cs`])); } catch (e) { problems.push(`the pinned keys at the build's commit cannot be read (${e.message})`); }
      const sumsFile = path.join(out, p.sums);
      const missingFiles = files.filter((f) => !existsSync(f)).map((f) => path.basename(f));
      if (missingFiles.length) problems.push(`not on disk: ${missingFiles.join(', ')}`);
      if (!missingFiles.length) {
        const sumsBytes = readFileSync(sumsFile);
        if (rec?.sumsSha256 !== createHash('sha256').update(sumsBytes).digest('hex')) problems.push(`${p.sums} is not the one the build record was written for`);
        if (keys) { const bad = sumsSignatureProblem(out, p.sums, keys); if (bad) problems.push(bad); }
        const listText = sumsBytes.toString('utf8');
        problems.push(...checkSums(listText, out));
        const unlisted = want.filter((n) => n !== p.sums && n !== `${p.sums}.sig` && !listText.split('\n').some((l) => l.trim().endsWith(` ${n}`)));
        if (unlisted.length) problems.push(`${p.sums} does not list ${unlisted.join(', ')}`);
      }
      return { problems, keys };
    };
    // The files on GitHub against this build: every one expected and complete ones the same size and SHA-256.
    const finishWithDiskBuild = async (disk) => {
      const problems = githubProblems(await assetsOf(Untouched), files, p);
      if (problems.length) throw new Stop(3, `${partialText}; the build on disk does not match what GitHub has: ${problems.join('; ')}: a person must look; nothing was uploaded and nothing on disk was changed`);
      const sent = await uploadFiles({ files, out, keys: disk.keys, target, p, assetsOf, ghOnce, retry, pause, budget, log });
      return result(log, 0, before.state === 'partial'
        ? `finished ${target.tag}: ${sent.length ? `uploaded ${sent.join(', ')}` : 'nothing more was missing'}; every ${o.platform} file is listed as uploaded with the size and SHA-256 of the build on disk`
        : `uploaded ${want.join(', ')} to ${target.tag}`);
    };
    const disk = await checkDisk();
    if (before.state === 'partial') {
      if (disk.problems.length) throw new Stop(3, `${partialText} and it cannot be finished from this computer: ${disk.problems.join('; ')}: a person must look; nothing was uploaded and nothing on disk was changed`);
      return await finishWithDiskBuild(disk);
    }
    // None of the files on the release and a build on disk that passed its checks: upload that build, never build again
    // (a new build would have other hashes than a file that may still arrive from this one).
    if (!disk.problems.length) {
      log(`> ${target.tag}: using the build on disk (its record and every check hold)`);
      return await finishWithDiskBuild(disk);
    }
    if (existsSync(recordFile)) log(`> the build on disk is not used: ${disk.problems.join('; ')}`);

    // Settings this platform needs, checked before the long build.
    const buildEnv = { ...childEnv };
    if (o.platform === 'mac') Object.assign(buildEnv, notaryEnv(notaryFor(notarySecret(env, config), secrets)));
    const releaseKeyFrom = releaseKeySecret(env, config, o.platform);
    const releaseKey = releaseKeyFrom.pem;

    // macOS: the Developer ID key must sign without a prompt (nobody may be at the Mac).
    if (o.platform === 'mac') await checkCodesign(cmd, childEnv, masked);

    // 3. Its own clone, at the tag, clean; the tag must be on origin/main.
    if (!existsSync(path.join(dir, '.git'))) {
      mkdirSync(path.dirname(dir), { recursive: true });
      await gitNet(['clone', `https://github.com/${Repo}.git`, dir], { cwd: path.dirname(dir) });
    }
    await gitNet(['fetch', '--force', '--tags', 'origin', '+refs/heads/main:refs/remotes/origin/main']);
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
    // The checksum list's signature (both platforms, the same release key): checked against the key the app pins at
    // this tag before it is written, and the written file read back and checked again before anything is uploaded.
    const sumsFile = path.join(out, p.sums);
    if (!existsSync(sumsFile)) throw new Error(`the build did not make ${p.sums} (it made ${readdirSync(out).join(', ')})`);
    const sums = readFileSync(sumsFile);
    const keys = pinnedKeysFrom(readFileSync(path.join(dir, 'core', 'src', 'Yawble.Core', 'Updates', 'ReleaseSignature.cs'), 'utf8'));
    const sig = signSums(sums, releaseKey);
    if (!signatureValid(sums, sig, keys)) {
      throw new Error(`the signature of ${p.sums} does not verify with the key the app pins: wrong ${varOf(env, SecretVars.releaseKey) ? SecretVars.releaseKey : path.basename(releaseKeyFrom.source)}?`);
    }
    writeFileSync(path.join(out, `${p.sums}.sig`), sig + '\n');
    const missing = files.filter((f) => !existsSync(f));
    if (missing.length) throw new Error(`the build did not make ${missing.map((f) => path.basename(f)).join(', ')} (it made ${readdirSync(out).join(', ')})`);
    const problems = checkSums(readFileSync(path.join(out, p.sums), 'utf8'), out);
    if (problems.length) throw new Error(`${p.sums} does not match the files: ${problems.join('; ')}`);

    // 5. The built app starts as a person would get it, and does not act as Node.
    await smokeChecks({ cmd, dir, out, o, target, childEnv, platform, exists, log, tmp, shortTmp });

    // The build passed its checks: its record is written now (and only now), beside the files, so that `git clean` removes
    // it together with them and a record never describes another build.
    writeFileSync(recordFile, JSON.stringify({ tag: target.tag, commit: git(['rev-parse', 'HEAD']).trim(), sumsSha256: createHash('sha256').update(sums).digest('hex') }) + '\n');

    // 6. Upload. Files that arrived meanwhile get the same check as a finishing run: complete ones that match this build
    // are finished, anything else stops with exit 3. Then the upload, and the check of what the release lists.
    const now = releaseState(o.platform, target.version, await assetsOf());
    if (now.state !== 'none') {
      const problems = githubProblems(await assetsOf(), files, p);
      if (problems.length) throw new Stop(3, `${target.tag} got ${o.platform} files while this built (${now.present.join(', ')}) and they do not match this build: ${problems.join('; ')}: a person must look; nothing was uploaded`);
      log(`> ${target.tag} got ${o.platform} files while this built: they match this build; finishing`);
    }
    const sent = await uploadFiles({ files, out, keys, target, p, assetsOf, ghOnce, retry, pause, budget, log });
    return result(log, 0, now.state === 'none' ? `uploaded ${want.join(', ')} to ${target.tag}` : `finished ${target.tag}: ${sent.length ? `uploaded ${sent.join(', ')}` : 'nothing more was missing'}`);
  } finally {
    releaseLock(lock, owner);
  }
}

/**
 * Uploads `files` one gh call each, never --clobber, until the release lists every one as complete (state "uploaded",
 * the local size). Before EACH try the release is read again and only the files it does not list are sent, so a file
 * that arrived although gh reported a failure (a dropped answer, a timeout) is never sent twice; after the last one
 * the same read is the check. Before each upload the files are checked as they are now: all there, and the .sig a
 * signature of the list by the pinned key. A connection failure of an upload or a read waits (the shared budget) and
 * goes round again; any other failure throws. A file the release lists in another state is half-sent: it is never
 * counted as there, never deleted and never sent again under its name (GitHub would refuse it); the others go first,
 * then it is waited for, in the same budget, because it may still complete. When the budget is spent: Stop 6.
 */
async function uploadFiles({ files, out, keys, target, p, assetsOf, ghOnce, retry, pause, budget, log }) {
  let failures = 0;
  const sent = [];
  // Names gh sent (it said so, or answered "already exists") that the release did not list yet: never sent again blindly.
  const awaiting = new Set();
  for (;;) {
    const all = await assetsOf(sent.length ? `; this run had already sent ${sent.join(', ')}` : '');
    const listed = new Map(all.map((a) => [a.name, a]));
    const pending = [];
    const half = new Set();
    const unlisted = new Set();
    for (const f of files) {
      const name = path.basename(f);
      const a = listed.get(name);
      if (!a) { if (awaiting.has(name)) unlisted.add(name); else pending.push(f); }
      else {
        awaiting.delete(name);
        if (a.state !== 'uploaded') half.add(name);
        else if (a.size !== statSync(f).size) throw new Stop(3, `${target.tag} lists ${name} at ${a.size} bytes, the build's is ${statSync(f).size}: a person must look; nothing was replaced or deleted`);
      }
    }
    if (!pending.length && !half.size && !unlisted.size) {
      const late = new Set();
      const problems = githubProblems(all, files, p, late);
      if (problems.length) throw new Stop(3, `after the upload ${target.tag} does not match this build: ${problems.join('; ')}: a person must look`);
      if (!late.size) return sent;
      // Complete, at the right size, but no digest yet: it may come a little later, so it is waited for in the same budget.
      if (budget.left <= 0) throw new Stop(3, `after the upload ${target.tag} does not match this build: ${githubProblems(all, files, p).join('; ')} after ${RetryBudgetMs / 60_000} minutes of waiting: a person must look`);
      log(`> waiting for GitHub to give the digest of ${[...late].join(', ')}`);
      await pause(failures++);
      continue;
    }
    if (pending.length) {
      // Last, on the files as they are now: every one there, and the .sig a signature of the list by the pinned key.
      const gone = files.filter((f) => !existsSync(f));
      if (gone.length) throw new Error(`${gone.map((f) => path.basename(f)).join(', ')} went missing: nothing uploaded`);
      const sigProblem = sumsSignatureProblem(out, p.sums, keys);
      if (sigProblem) throw new Error(`${sigProblem}: nothing uploaded`);
      const file = pending[0];
      try {
        // Captured like every gh call: its stderr is shown masked by ghOnce(), its stdout here, masked by log.
        const uploaded = await ghOnce(['release', 'upload', target.tag, file, '--repo', Repo], { timeoutMs: uploadLimitMs(statSync(file).size) });
        if (uploaded.trim()) log(uploaded.trimEnd());
        failures = 0;
        sent.push(path.basename(file));
        awaiting.add(path.basename(file)); // until a read lists it
      } catch (e) {
        if (e instanceof GhFailure && !e.connection && /already.?exists/i.test(e.message)) {
          // The read just before did not list it, yet GitHub has it (a cut-off upload): not sent again; the next read
          // judges what the release lists, and if it still does not, it is waited for in the same budget.
          log(`> ${path.basename(file)}: GitHub says it already exists, but the release did not list it: not sending it again; reading the release again`);
          awaiting.add(path.basename(file));
          continue;
        }
        if (!(e instanceof GhFailure) || !e.connection) throw e;
        if (budget.left <= 0) throw new Stop(6, `the connection failed until the ${RetryBudgetMs / 60_000} minutes of waiting were up while uploading ${path.basename(file)} to ${target.tag} (${e.message}); ${halfText(half)}trying again later may work`);
        log(`> ${path.basename(file)}: ${e.message}`);
        await pause(failures++);
      }
      continue;
    }
    // Only half-sent files, or files sent but not listed yet, are left: wait for them (they may still complete or show up).
    if (budget.left <= 0) {
      const parts = [];
      if (half.size) parts.push(`${[...half].join(', ')} on ${target.tag} is still not complete (GitHub lists it as half-sent)`);
      if (unlisted.size) parts.push(`${[...unlisted].join(', ')} was sent to ${target.tag} but the release still does not list it`);
      throw new Stop(6, `${parts.join('; ')} after ${RetryBudgetMs / 60_000} minutes of waiting; trying again later may work${half.size ? ', or a person can delete that one unfinished file on the release page' : ''}`);
    }
    log(`> waiting for ${[...half, ...unlisted].join(', ')} to complete or be listed`);
    await pause(failures++);
  }
}

/** For a message: "<names> is half-sent; " or nothing. */
const halfText = (half) => (half.size ? `${[...half].join(', ')} is half-sent; ` : '');

// ---- the per-platform lock ----

/** A lock younger than this is kept when its owner cannot be checked (no pid in it, or a start time that cannot be read). */
const LockMaxAgeMs = 3 * 3600_000;

/**
 * A lock file's owner: { pid, start, tag, time } from its JSON line, or null when it names none (the older
 * "<tag> <time>" line, an empty or half-written file, garbage, or a pid that is not a positive whole number).
 */
export function parseLock(text) {
  let j;
  try { j = JSON.parse(text); } catch { return null; }
  if (!j || typeof j !== 'object' || !Number.isSafeInteger(j.pid) || j.pid <= 0) return null;
  const str = (v) => (typeof v === 'string' && v.trim() ? v : null);
  return { pid: j.pid, start: str(j.start), tag: str(j.tag), time: str(j.time) };
}

/** When a process started, as `ps -o lstart=` says it (the same on Linux and macOS), or null when it cannot be read. */
export function processStart(pid) {
  const env = { ...process.env, LC_ALL: 'C', PATH: [process.env.PATH, '/bin', '/usr/bin'].filter(Boolean).join(path.delimiter) };
  const r = spawnSync('ps', ['-o', 'lstart=', '-p', String(pid)], { encoding: 'utf8', env, stdio: ['ignore', 'pipe', 'ignore'], timeout: 10_000 });
  const s = (r.stdout ?? '').trim().replace(/\s+/g, ' ');
  return r.status === 0 && s ? s : null;
}

/** This process, and how another one is checked: the real ones. Tests pass their own to run() as `owner`. */
export const realOwner = { pid: process.pid, alive: pidAlive, startOf: processStart };

/** A value read from a lock file, safe to print on one line. */
const shown = (v) => String(v ?? 'unknown').replace(/[\x00-\x1f\x7f]/g, ' ').slice(0, 80);

/** A takeover guard younger than this is kept when its owner cannot be checked. A guard is held for milliseconds. */
const GuardMaxAgeMs = 60_000;

/** A start time as compared: runs of white space as one space, none at the ends ("Thu Dec  5" is "Thu Dec 5"). */
const normalStart = (s) => s.replace(/\s+/g, ' ').trim();

/**
 * A lock (or guard) file as read now, through one open file: its text, its mtime, and which file it is. A file that was
 * replaced, even by one with the same text, has another `id`.
 */
function readHeld(file) {
  const fd = openSync(file, 'r');
  try {
    const st = fstatSync(fd, { bigint: true });
    return { text: readFileSync(fd, 'utf8'), mtime: fstatSync(fd).mtime, id: `${st.dev}:${st.ino}:${st.size}:${st.mtimeNs}:${st.ctimeNs}` };
  } finally { closeSync(fd); }
}

/** Whether a guard file's owner is gone: its pid is not running or is now another process, or it is unreadable and old. */
function guardStale(g, owner) {
  const held = parseLock(g.text);
  const young = Date.now() - g.mtime.getTime() < GuardMaxAgeMs;
  if (!held) return !young;
  if (!owner.alive(held.pid)) return true;
  const start = owner.startOf(held.pid);
  if (held.start && start) return normalStart(start) !== normalStart(held.start);
  return !young;
}

/**
 * Takes `<lock>.takeover`, the guard only whose holder may replace an existing lock: null when it is ours, else the
 * refusal. `busy` is the refusal while another run holds the guard. A guard is never removed here: no check made before
 * removing a file by its name can stop another run from putting its own live guard there in between. A guard whose owner
 * is gone (a run that ended inside a takeover, which lasts milliseconds) is left for a person to delete, and this run
 * refuses. A guard that vanished while it was read is tried once more.
 */
function takeGuard(guard, owner, log, busy) {
  const line = JSON.stringify({ pid: owner.pid, start: owner.startOf(owner.pid), time: new Date().toISOString() }) + '\n';
  for (let attempt = 0; attempt < 2; attempt++) {
    try { writeFileSync(guard, line, { flag: 'wx' }); return null; } catch (e) { if (e.code !== 'EEXIST') throw e; }
    let g;
    try { g = readHeld(guard); } catch (e) { if (e.code === 'ENOENT') continue; throw e; }
    if (!guardStale(g, owner)) {
      log(`> another run is taking over the lock right now (${guard}, ${shown(g.text.trim())})`);
      return busy;
    }
    const held = parseLock(g.text);
    log(`> ${guard} was left by a run that ended during a takeover (pid ${shown(held?.pid)}, started ${shown(held?.start)}, since ${shown(held?.time ?? g.mtime.toISOString())})`);
    return `another release run ended during a takeover and left ${guard}, which is safe to delete once no release is running on this machine: nothing was changed`;
  }
  return busy;
}

/** Removes `guard` only while it is still this run's. */
function releaseGuard(guard, owner) {
  let held;
  try { held = parseLock(readFileSync(guard, 'utf8')); } catch { return; }
  if (held?.pid === owner.pid) rmSync(guard, { force: true });
}

/**
 * Takes `lock` for this run: null when it is ours, else the refusal (the RESULT text). The lock is one short JSON line
 * { pid, start, tag, time }: a new lock is created exclusively ('wx') with the whole line in one write. A lock that
 * cannot be read as an owner (empty, cut short) only ever counts as naming no owner, never as a live one. A lock that is
 * there is kept when its owner still runs: its pid is alive and that process started when the lock says (the same pid
 * used by a later process does not count). A lock whose owner is gone is taken over at once. A lock naming no owner (the
 * older format, or unreadable), or whose owner's start time cannot be compared, is kept until it is 3 h old.
 * A takeover replaces the lock only under the guard `<lock>.takeover` (created 'wx'), and only when the lock is still
 * the very file, with the very text, that was inspected: a lock another run took or made meanwhile is inspected again
 * (its owner normally runs, so this run refuses). After two such rounds it refuses. A guard left by a run that ended
 * inside a takeover is never removed by this run: it refuses and names the file for a person to delete. The new line goes to a temp file
 * that is renamed into place. Each take-over says so in one line.
 */
export function takeLock(lock, platform, tag, owner, log) {
  const line = JSON.stringify({ pid: owner.pid, start: owner.startOf(owner.pid), tag, time: new Date().toISOString() }) + '\n';
  const tmpFile = `${lock}.${owner.pid}.tmp`;
  const guard = `${lock}.takeover`;
  try {
    for (let attempt = 0; attempt < 3; attempt++) {
      try { writeFileSync(lock, line, { flag: 'wx' }); return null; } catch (e) { if (e.code !== 'EEXIST') throw e; }
      let seen;
      try { seen = readHeld(lock); } catch (e) { if (e.code === 'ENOENT') continue; throw e; }
      const { text, mtime } = seen;
      const refusal = `another ${platform} release run holds ${lock} (since ${mtime.toISOString()}): nothing was changed`;
      const old = Date.now() - mtime.getTime() >= LockMaxAgeMs;
      const held = parseLock(text);
      let takeOver;
      if (!held) {
        if (!old) { log(`> ${lock} names no owner process (an older run's format, or unreadable): kept until it is 3 h old`); return refusal; }
        takeOver = `it names no owner process (an older run's format, or unreadable) and is from ${mtime.toISOString()}, over 3 h ago`;
      } else {
        const who = `pid ${held.pid}, started ${shown(held.start)}, since ${shown(held.time ?? mtime.toISOString())}`;
        const alive = owner.alive(held.pid);
        const start = alive ? owner.startOf(held.pid) : null;
        if (!alive) takeOver = `its owner (${who}) is no longer running`;
        else if (held.start && start && normalStart(start) !== normalStart(held.start)) takeOver = `its owner (${who}) is gone; pid ${held.pid} is now another process (started ${shown(start)})`;
        else if (!old) {
          if (!held.start || !start) log(`> the start time of pid ${held.pid}, which holds ${lock}, cannot be compared: it is taken as still running`);
          return refusal;
        } else takeOver = `its owner (${who}) still runs, but the lock is over 3 h old`;
      }
      const guardRefusal = takeGuard(guard, owner, log, refusal);
      if (guardRefusal) return guardRefusal;
      try {
        let now = null;
        try { now = readHeld(lock); } catch (e) { if (e.code !== 'ENOENT') throw e; }
        if (!now || now.id !== seen.id || now.text !== seen.text) {
          log(`> ${lock} changed while its owner was checked: looking at it again`);
          continue;
        }
        log(`> taking over ${lock}: ${takeOver}`);
        writeFileSync(tmpFile, line);
        renameSync(tmpFile, lock);
        return null;
      } finally {
        releaseGuard(guard, owner);
      }
    }
    return `another ${platform} release run keeps taking ${lock}: nothing was changed`;
  } finally {
    rmSync(tmpFile, { force: true });
  }
}

/**
 * Removes `lock` only while it is still this run's: a run that was taken over leaves its successor's lock alone. It
 * does so under the takeover guard, so a takeover between its read and its removal cannot be undone. When another run
 * holds the guard the lock is left: once this process has ended, its lock names a dead owner and is taken over at once.
 */
export function releaseLock(lock, owner) {
  const guard = `${lock}.takeover`;
  try { writeFileSync(guard, JSON.stringify({ pid: owner.pid, start: owner.startOf(owner.pid), time: new Date().toISOString() }) + '\n', { flag: 'wx' }); }
  catch { return; }
  try {
    let held;
    try { held = parseLock(readFileSync(lock, 'utf8')); } catch { return; }
    if (held?.pid === owner.pid) rmSync(lock, { force: true });
  } finally {
    releaseGuard(guard, owner);
  }
}

/** notary.json: { key, keyId, issuer } (an App Store Connect API key) or { profile } (a notarytool keychain profile). */
function readNotary(config) {
  const file = path.join(config, 'notary.json');
  if (!existsSync(file)) throw new Error(`no ${file}: put the App Store Connect API key there ({ "key": "<.p8 path>", "keyId": "...", "issuer": "..." })`);
  const n = JSON.parse(readFileSync(file, 'utf8'));
  if (n.key) {
    if (!n.keyId || !n.issuer) throw new Error(`${file}: an API key needs keyId and issuer too`);
    if (!existsSync(n.key)) throw new Error(`${file}: no key file at ${n.key}`);
    return n;
  }
  if (n.profile) return n;
  throw new Error(`${file} names neither an API key nor a profile`);
}

/** The environment build.mjs reads the notarization sign-in from (a path to the .p8, never its contents). */
function notaryEnv(n) {
  return n.key ? { YAWBLE_NOTARY_KEY: n.key, YAWBLE_NOTARY_KEY_ID: n.keyId, YAWBLE_NOTARY_ISSUER: n.issuer } : { YAWBLE_NOTARY_PROFILE: n.profile };
}

/** The sign-in with a .p8 path: a key from the variable is written to the run's user-only temp folder. */
function notaryFor(n, secrets) {
  return n.keyText ? { key: secrets.write('AuthKey.p8', n.keyText), keyId: n.keyId, issuer: n.issuer } : n;
}

/**
 * The release key's file: release-signing.pem, or linux-signing.pem (its first name, when only Linux was signed). The
 * same EC P-256 key signs SHA256SUMS-linux and SHA256SUMS-mac; the app pins its public key (ReleaseSignature.cs).
 */
export function releaseKeyFile(config, exists = existsSync) {
  const preferred = path.join(config, 'release-signing.pem');
  const legacy = path.join(config, 'linux-signing.pem');
  return exists(preferred) || !exists(legacy) ? preferred : legacy;
}

/**
 * Why `<sums>.sig` in `dir` is not a valid signature of `<sums>` by a pinned key, or null: either file missing, or a
 * signature that does not verify. Checked on the files as written, just before the upload.
 */
export function sumsSignatureProblem(dir, sumsName, pinnedKeys) {
  const sumsFile = path.join(dir, sumsName);
  const sigFile = `${sumsFile}.sig`;
  if (!existsSync(sumsFile)) return `there is no ${sumsName}`;
  if (!existsSync(sigFile)) return `there is no ${sumsName}.sig`;
  if (!signatureValid(readFileSync(sumsFile), readFileSync(sigFile, 'utf8'), pinnedKeys)) return `${sumsName}.sig does not verify with the key the app pins`;
  return null;
}

/** Signs a scratch file with the Developer ID identity within a minute; a keychain prompt or no identity throws. */
async function checkCodesign(cmd, env, masked) {
  const scratch = path.join(os.tmpdir(), `yawble-sign-check-${process.pid}`);
  writeFileSync(scratch, '#!/bin/sh\nexit 0\n');
  try {
    const r = await cmd('codesign', ['--force', '--sign', 'Developer ID Application', '--timestamp=none', scratch], { env, capture: true, timeoutMs: 60_000 });
    if (r.timedOut) throw new Error('codesign waited over a minute: the keychain is asking to use the Developer ID key. At the Mac: run this once and answer Always Allow on the keychain prompt for codesign');
    if (r.status !== 0) {
      throw new Error(`codesign cannot sign with the Developer ID Application identity (exit ${r.status}): ${childOutput(r, masked, 300)}. At the Mac: import the Developer ID Application certificate and its key into the login keychain`);
    }
  } finally { rmSync(scratch, { force: true }); }
}

/**
 * --check-setup: every check of this computer's setup, one line each, nothing built or uploaded. The line format is
 * read by the app (the release setup checklist): keep it exactly `ok    <what>: <said>` or `FAIL  <what>: <message>`,
 * the message saying what a person does about it. Each secret says where it was found ("Connection variable <NAME>" or
 * the file's path), never its value.
 */
async function checkSetup({ o, cmd, config, env, childEnv, platform, log, gh, pinned, secrets, masked }) {
  const problems = [];
  const check = async (what, fn) => {
    try { const said = await fn(); log(`ok    ${what}${said ? `: ${said}` : ''}`); }
    catch (e) { problems.push(what); log(`FAIL  ${what}: ${e.message}`); }
  };
  const connection = SetupConnection[o.platform];
  const version = async (program, args = ['--version'], install = `install ${program}`) => {
    const r = await cmd(program, args, { env: childEnv, capture: true, timeoutMs: 60_000 });
    if (r.status !== 0) throw new Error(`${program} not found or failed (exit ${r.status}) on PATH ${childEnv.PATH}: ${install}, or put it on that PATH`);
    return (r.stdout ?? '').trim().split('\n')[0];
  };
  await check('GitHub token', () => {
    if (varOf(env, SecretVars.ghToken)) return fromVariable(SecretVars.ghToken);
    try { gh(['auth', 'status']); } catch { throw new Error(`missing: no ${SecretVars.ghToken} and gh is not signed in. ${connection}`); }
    return "gh's own sign-in";
  });
  await check(`gh can read ${Repo}'s releases`, () => {
    let listed;
    try { listed = gh(['release', 'list', '--repo', Repo, '--limit', '10', '--json', 'tagName,isDraft,isPrerelease,publishedAt']); }
    catch (e) { throw new Error(`${e.message}. Give the GitHub token (githubToken) read and write access to ${Repo}'s releases (Contents: read and write)`); }
    return `newest ${pickRelease(JSON.parse(listed))?.tag ?? 'none'}`;
  });
  await check('git', () => version('git'));
  await check('Node.js 22 or later', async () => {
    const v = await version('node', undefined, 'install Node.js 22 or later');
    if (Number(/^v(\d+)/.exec(v)?.[1] ?? 0) < 22) throw new Error(`${v} is older than 22: install Node.js 22 or later`);
    return v;
  });
  await check('npm', () => version('npm', undefined, 'install npm (it comes with Node.js)'));
  await check('.NET SDK', () => version('dotnet', undefined, 'install the .NET SDK into ~/.dotnet'));
  if (o.platform === 'mac') {
    let notary = null;
    await check('notary key', () => { notary = notarySecret(env, config); return notary.source; });
    await check('notarytool signs in', async () => {
      if (!notary) throw new Error(`no notary key (see "notary key"): ${connection}`);
      const n = notaryFor(notary, secrets);
      const signIn = n.key ? ['--key', n.key, '--key-id', n.keyId, '--issuer', n.issuer] : ['--keychain-profile', n.profile];
      const r = await cmd('xcrun', ['notarytool', 'history', ...signIn, '--output-format', 'json'], { env: childEnv, capture: true, timeoutMs: 120_000 });
      if (r.status !== 0) {
        const said = childOutput(r, masked, 300);
        throw new Error(`notarytool history failed (exit ${r.status}${r.timedOut ? ', timed out' : ''})${said ? ` (${said})` : ''}: check that the key, its key ID and issuer are the App Store Connect API key's (${connection})`);
      }
      return 'yes';
    });
    await check('codesign uses the Developer ID key without a prompt', async () => { await checkCodesign(cmd, childEnv, masked); return 'yes'; });
  }
  let releaseKey = null;
  await check('release key', () => { releaseKey = releaseKeySecret(env, config, o.platform); return releaseKey.source; });
  await check('the release key signs, verified with the key the app pins', () => {
    if (!releaseKey) throw new Error('no release key (see "release key")');
    const bytes = Buffer.from(`check ${new Date().toISOString()}\n`);
    const cs = fileURLToPath(new URL('../core/src/Yawble.Core/Updates/ReleaseSignature.cs', import.meta.url));
    let ok;
    try { ok = signatureValid(bytes, signSums(bytes, releaseKey.pem), pinned ?? pinnedKeysFrom(readFileSync(cs, 'utf8'))); }
    catch (e) { throw new Error(`${e.message}: put the release key's PEM (EC P-256) in ${SecretVars.releaseKey}`); }
    if (!ok) throw new Error(`its signature does not verify with the key the app pins: put the release key the app pins in ${SecretVars.releaseKey}`);
    return 'yes';
  });
  if (o.platform === 'linux') {
    await check('a display for the smoke check (xvfb-run)', async () => {
      if ((await cmd('xvfb-run', ['--help'], { env: childEnv, capture: true, timeoutMs: 20_000 })).status === 0) return 'xvfb-run';
      if (childEnv.DISPLAY || childEnv.WAYLAND_DISPLAY) return 'a display, but a host task gets none: install xvfb-run';
      throw new Error('no xvfb-run. Install Xvfb: sudo dnf install xorg-x11-server-Xvfb');
    });
  }
  return result(log, problems.length ? 7 : 0, problems.length ? `setup has ${problems.length} problem(s): ${problems.join('; ')}` : `setup ok for ${o.platform} releases`);
}

/**
 * The built app, started: Linux from the tarball unpacked into a temp folder, macOS the signed Yawble.app. Throws (so
 * nothing is uploaded) when a check fails or cannot run.
 */
async function smokeChecks({ cmd, dir, out, o, target, childEnv, platform, exists, log, tmp, shortTmp }) {
  const cleanup = [];
  let exe;
  let unpacked = null;
  if (o.platform === 'linux') {
    unpacked = path.join(os.tmpdir(), `yawble-release-smoke-${process.pid}`);
    rmSync(unpacked, { recursive: true, force: true });
    mkdirSync(unpacked, { recursive: true });
    if (cmd('tar', ['-xzf', path.join(out, `yawble-${target.version}-linux-x64.tar.gz`), '-C', unpacked], { env: childEnv }).status !== 0) throw new Error('the tarball did not unpack');
    const top = readdirSync(unpacked);
    exe = top.length === 1 ? path.join(unpacked, top[0], 'yawble') : path.join(unpacked, 'yawble');
  } else {
    exe = path.join(out, 'mac-arm64', 'Yawble.app', 'Contents', 'MacOS', 'Yawble');
  }
  try {
    if (!exists(exe)) throw new Error(`the built app has no executable at ${exe}`);
    // A display: macOS has the person's session. Linux uses xvfb-run when it is there (a host task gets no DISPLAY),
    // else a display the environment names, else the checks cannot run and nothing is uploaded.
    let wrap = [];
    if (platform === 'linux') {
      // A full-HD screen: at xvfb-run's default 640x480 the window's System entry is out of reach and the smoke check fails.
      if ((await cmd('xvfb-run', ['--help'], { env: childEnv, capture: true, timeoutMs: 20_000 })).status === 0) wrap = ['xvfb-run', '-a', '-s', '-screen 0 1920x1080x24'];
      else if (!childEnv.DISPLAY && !childEnv.WAYLAND_DISPLAY) {
        throw new Error('no display for the smoke check (install xvfb-run: sudo dnf install xorg-x11-server-Xvfb): nothing uploaded');
      }
    }
    // The started apps get a scratch companion home (YAWBLE_HOME: their core never replaces the person's control.json)
    // and a scratch TMPDIR (xvfb-run's own folder and the smoke check's go there), all deleted after the checks.
    const scratch = checksScratch(platform, tmp, process.pid, shortTmp);
    rmSync(scratch, { recursive: true, force: true });
    for (const d of ['companion', 'tmp', 'data']) mkdirSync(path.join(scratch, d), { recursive: true });
    const checkEnv = { ...childEnv, YAWBLE_HOME: path.join(scratch, 'companion'), TMPDIR: path.join(scratch, 'tmp') };
    cleanup.push(() => rmSync(scratch, { recursive: true, force: true }));
    const runIt = (program, args, opts) => (wrap.length ? cmd(wrap[0], [...wrap.slice(1), program, ...args], opts) : cmd(program, args, opts));
    log(`> smoke check: ${exe}`);
    const smoke = await runIt('node', [path.join(dir, 'packaging', 'smoke-installed.mjs'), exe], { cwd: dir, env: checkEnv, timeoutMs: 300_000 });
    if (smoke.status !== 0) throw new Error(`the smoke check failed${smoke.timedOut ? ' (timed out)' : ''} (exit ${smoke.status}): the built app did not show its window with the bundled core`);
    // ELECTRON_RUN_AS_NODE=1 must not turn the app into Node (its RunAsNode fuse is off): it starts the app (or exits)
    // instead of running the script, so the marker never prints. It is stopped after 20 seconds either way.
    const marker = 'YAWBLE_RUN_AS_NODE_ACTIVE';
    // Its own profile and data folder, as the smoke check's: never the person's (the app may start for real here).
    const asNode = await runIt(exe, [`--user-data-dir=${path.join(scratch, 'userdata')}`, '-e', `process.stdout.write('${marker}')`], {
      env: { ...checkEnv, ELECTRON_RUN_AS_NODE: '1', YAWBLE_DATA_DIR: path.join(scratch, 'data') }, capture: 'all', timeoutMs: 20_000,
    });
    // As Node it would print the marker, or refuse the Chromium switch ("bad option: --user-data-dir=...").
    if ((asNode.stdout ?? '').includes(marker) || /bad option/i.test(asNode.stdout ?? '')) throw new Error('with ELECTRON_RUN_AS_NODE=1 the built app ran as Node: its RunAsNode fuse is not off; nothing uploaded');
    log('> smoke check passed; ELECTRON_RUN_AS_NODE=1 does not make it Node');
  } finally {
    for (const f of cleanup) f();
    if (unpacked) rmSync(unpacked, { recursive: true, force: true });
  }
}

function result(log, code, text) {
  log(`RESULT: ${text}`);
  return code;
}

/**
 * Runs a program. Without a time limit: synchronously, and its result. With one (`timeoutMs`): a promise. The program
 * then starts in a process group of its own (POSIX), and at the limit the WHOLE group is killed, so nothing it started
 * survives it: xvfb-run's Xvfb, an app's helpers and its core. Before the promise settles the group is gone, so the
 * caller may delete what they were using. `capture: true` returns stdout and stderr apart (stderr is never printed
 * straight to the terminal, so the caller masks it); `capture: 'all'` returns both in stdout.
 */
export function spawnCmd(program, args, { cwd, env, capture, timeoutMs } = {}) {
  const stdio = capture ? ['ignore', 'pipe', 'pipe'] : ['ignore', 'inherit', 'inherit'];
  const done = (status, out, err, extra = {}) => (capture === 'all' ? { status, stdout: `${out}${err}`, ...extra } : { status, stdout: out, stderr: err, ...extra });
  if (!timeoutMs) {
    const r = spawnSync(program, args, { cwd, env, encoding: 'utf8', stdio });
    if (r.error) return { status: 127, stdout: String(r.error.message) };
    return done(r.status ?? 1, r.stdout ?? '', r.stderr ?? '');
  }
  return new Promise((resolve) => {
    const posix = process.platform !== 'win32';
    let child;
    try { child = spawn(program, args, { cwd, env, stdio, detached: posix }); }
    catch (e) { resolve({ status: 127, stdout: String(e.message) }); return; }
    let out = '';
    let err = '';
    child.stdout?.setEncoding('utf8').on('data', (d) => { out += d; });
    child.stderr?.setEncoding('utf8').on('data', (d) => { if (capture === 'all') out += d; else err += d; });
    let timedOut = false;
    const killGroup = () => {
      try { if (posix) process.kill(-child.pid, 'SIGKILL'); else child.kill('SIGKILL'); } catch { /* already gone */ }
    };
    const timer = setTimeout(() => { timedOut = true; killGroup(); }, timeoutMs);
    child.on('error', (e) => { clearTimeout(timer); resolve({ status: 127, stdout: String(e.message) }); });
    child.on('close', (code) => {
      clearTimeout(timer);
      // The group leader can end before what it started (a launcher that hands off): whatever is left goes too.
      killGroup();
      resolve(done(timedOut ? 124 : code ?? 1, out, err, { timedOut }));
    });
  });
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  try {
    process.exitCode = await run(process.argv.slice(2));
  } catch (e) {
    console.log(`RESULT: failed: ${e.message}`);
    process.exitCode = 1;
  }
}
