#!/usr/bin/env node
// yawble-agent release step 4, unattended: sign the SHA256SUMS of a sealed staging draft with the Yawble release key.
//
//   node scripts/agent-checksums-sign.mjs [--dry-run] [--repo <owner/name>]
//
// Runs on the Linux computer that holds the release key, as the "Linux Deploy" team's host task agent-checksums-sign, started every few minutes by
// the team's agent-signer script (Yawble-agent's docs/releasing.md has the release's other steps). It:
//   1. lists the DRAFT releases of djlsystems/Yawble-agent titled "staging <v> (not a release)" (published releases and
//      tags are never touched, and nothing is ever deleted);
//   2. takes the oldest draft that has <v>.sealed (one line: the sha256 of the sealed SHA256SUMS, uploaded by Windows
//      after its seal stage), SHA256SUMS and the three builds, and no SHA256SUMS.asc. A draft without them is waiting;
//      one with SHA256SUMS.asc is done. One draft per run;
//   3. downloads those files into a new temp folder that only this user can open (deleted at the end, also on a failure
//      or a signal), and checks: each file's size is the draft's; the sha256 of SHA256SUMS is the line in <v>.sealed;
//      SHA256SUMS lists exactly the three builds; every build matches it (as sha256sum -c);
//   4. signs it with gpg from GNUPGHOME=~/.config/yawble-release/gnupg as key AB950405E905E2EA5AC9D6846E1BD9854D1BD0C3
//      (--batch, --pinentry-mode error: it never prompts; the private key is only ever used by gpg, never exported or
//      printed), then verifies the signature and requires a VALIDSIG from exactly that fingerprint and a GOODSIG from
//      "Yawble Release <support@yawble.ai>";
//   5. only when every check passed, and the draft is still a draft with the same files and still no SHA256SUMS.asc:
//      gh release upload (never --clobber) of SHA256SUMS.asc, then checks the draft lists it at its size.
// A draft that failed a check is not tried again until its files change (a new upload), so a broken draft is reported
// once, not every few minutes; its record is in ~/.config/yawble-release/agent-sign-failed.json.
// One run at a time (~/.config/yawble-release/agent-sign.lock; a lock whose process is gone is taken over).
//
// Output: one "REPORT: <v>: signed" or "REPORT: <v>: not signed: <the failing check>" line per draft handled (none
// when there is nothing to do), and a last line "RESULT: ...". --dry-run downloads nothing and changes nothing: it says,
// per staging draft, what a run would do. Exit 0: signed, a check failed (reported), or nothing to do. Else it failed.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { closeSync, existsSync, mkdirSync, mkdtempSync, openSync, readFileSync, rmSync, statSync, writeFileSync, writeSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

export const DefaultRepo = 'djlsystems/Yawble-agent';
export const Fingerprint = 'AB950405E905E2EA5AC9D6846E1BD9854D1BD0C3';
export const KeyUid = 'Yawble Release <support@yawble.ai>';
const TitlePattern = /^staging (\d{4}\.\d{2}\.\d{2}\.\d+) \(not a release\)$/;
const MaxAssetBytes = 512 * 1024 * 1024;

/** The version a staging draft's title names, or null when the title is not "staging <v> (not a release)". */
export function titleVersion(title) {
  const m = TitlePattern.exec(String(title ?? ''));
  return m ? m[1] : null;
}

export function buildNames(v) {
  return [`yawble-agent-${v}-windows-amd64.exe`, `yawble-agent-${v}-linux-amd64`, `yawble-agent-${v}-darwin-arm64`];
}

/** The files a draft must hold before it is signed: <v>.sealed, SHA256SUMS and the three builds. */
export function neededNames(v) {
  return [`${v}.sealed`, 'SHA256SUMS', ...buildNames(v)];
}

/**
 * What a run does with one release (GitHub's REST shape: draft, name, assets[{id,name,size,updated_at}]): null for a
 * release that is not a staging draft (never looked at), else { version, state } with state 'signed' (has
 * SHA256SUMS.asc), 'waiting' (missing lists what it lacks) or 'work'.
 */
export function draftState(release) {
  if (!release || release.draft !== true) return null;
  const version = titleVersion(release.name);
  if (!version) return null;
  const names = (release.assets ?? []).map((a) => a.name);
  if (names.includes('SHA256SUMS.asc')) return { version, state: 'signed' };
  const missing = neededNames(version).filter((n) => !names.includes(n));
  if (missing.length > 0) return { version, state: 'waiting', missing };
  return { version, state: 'work' };
}

/** A key for "these exact files of this draft": a new upload of any of them changes it. */
export function inputsKey(release, version) {
  const byName = new Map((release.assets ?? []).map((a) => [a.name, a]));
  return [release.id, ...neededNames(version).map((n) => { const a = byName.get(n); return `${n}:${a?.id}:${a?.size}:${a?.updated_at}`; })].join('|');
}

/** <v>.sealed's sha256: exactly one line of 64 hex digits. Null when the file is not that. */
export function parseSealed(text) {
  const m = /^([0-9a-fA-F]{64})\r?\n?$/.exec(String(text));
  return m ? m[1].toLowerCase() : null;
}

/**
 * SHA256SUMS as sha256sum writes it ("<hash>  <name>", or " *<name>"), required to list exactly the three builds of v,
 * each once. Returns { sums: Map(name -> hash) } or { problem }.
 */
export function parseSums(text, v) {
  const want = buildNames(v);
  const sums = new Map();
  for (const raw of String(text).split('\n')) {
    const line = raw.replace(/\r$/, '');
    if (line.trim() === '') continue;
    const m = /^([0-9a-fA-F]{64}) [ *](.+)$/.exec(line);
    if (!m) return { problem: `SHA256SUMS has a line that is not "<sha256>  <file>": ${JSON.stringify(line.slice(0, 120))}` };
    const name = m[2];
    if (!want.includes(name)) return { problem: `SHA256SUMS lists ${JSON.stringify(name.slice(0, 120))}, which is not one of the three builds` };
    if (sums.has(name)) return { problem: `SHA256SUMS lists ${name} twice` };
    sums.set(name, m[1].toLowerCase());
  }
  const missing = want.filter((n) => !sums.has(n));
  if (missing.length > 0) return { problem: `SHA256SUMS does not list ${missing.join(', ')}` };
  return { sums };
}

export function sha256Of(file) {
  return createHash('sha256').update(readFileSync(file)).digest('hex');
}

/** sha256sum -c over dir: the lines it would print, and whether all said OK. */
export function checkBuilds(dir, sums) {
  const lines = [];
  let ok = true;
  for (const [name, hash] of sums) {
    const file = path.join(dir, name);
    const actual = existsSync(file) ? sha256Of(file) : null;
    const good = actual === hash;
    ok &&= good;
    lines.push(`${name}: ${good ? 'OK' : actual === null ? 'FAILED open or read' : 'FAILED'}`);
  }
  return { ok, lines };
}

/**
 * gpg --status-fd output of a --verify: good only with a GOODSIG by KeyUid, a VALIDSIG whose fingerprint (or primary
 * key fingerprint) is exactly `fingerprint`, and no BADSIG, ERRSIG, EXPSIG, EXPKEYSIG or REVKEYSIG.
 */
export function verifyStatus(statusText, fingerprint = Fingerprint) {
  const lines = String(statusText).split('\n').map((l) => l.trim()).filter((l) => l.startsWith('[GNUPG:] '));
  const bad = lines.find((l) => /^\[GNUPG:\] (BADSIG|ERRSIG|EXPSIG|EXPKEYSIG|REVKEYSIG)\b/.test(l));
  if (bad) return { ok: false, problem: `gpg --verify: ${bad.slice(9, 120)}` };
  const good = lines.find((l) => l.startsWith('[GNUPG:] GOODSIG '));
  if (!good || !good.endsWith(` ${KeyUid}`)) return { ok: false, problem: `gpg --verify gave no Good signature from "${KeyUid}"` };
  const valid = lines.find((l) => l.startsWith('[GNUPG:] VALIDSIG '));
  const f = valid ? valid.split(/\s+/) : [];
  // [GNUPG:] VALIDSIG <fpr> <date> <ts> <expire> <ver> <reserved> <pk-algo> <hash-algo> <class> [<primary-fpr>]
  if (!valid || (f[2] !== fingerprint && f[11] !== fingerprint)) return { ok: false, problem: `the signature is not by key ${fingerprint}` };
  return { ok: true };
}

function parseArgs(argv) {
  const o = { dryRun: false, repo: DefaultRepo };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--dry-run') o.dryRun = true;
    else if (a === '--repo' && argv[i + 1]) o.repo = argv[++i];
    else throw new Error(`unknown argument ${a} (use --dry-run or --repo <owner/name>)`);
  }
  if (!/^[\w.-]+\/[\w.-]+$/.test(o.repo)) throw new Error(`--repo must be owner/name, not ${o.repo}`);
  return o;
}

/** A program by name on env.PATH (spawnSync looks on this process's PATH, not the child's). */
function onPath(program, env) {
  if (program.includes('/')) return program;
  for (const d of String(env?.PATH ?? '').split(path.delimiter)) {
    const f = path.join(d, program);
    try { if (d && statSync(f).isFile()) return f; } catch { /* not here */ }
  }
  return program;
}

export function spawnCmd(program, args, { env, timeoutMs = 600_000 } = {}) {
  const r = spawnSync(onPath(program, env), args, { env, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'], timeout: timeoutMs, maxBuffer: 64 * 1024 * 1024 });
  return { status: r.error ? -1 : r.status, stdout: r.stdout ?? '', stderr: (r.stderr ?? '') + (r.error ? String(r.error.message) : '') };
}

function pidAlive(pid) {
  try { process.kill(pid, 0); return true; } catch (e) { return e.code === 'EPERM'; }
}

/** Takes the lock, or returns why not (another run holds it). A lock whose process is gone is taken over. */
export function takeLock(file, pid = process.pid, alive = pidAlive) {
  for (let i = 0; i < 2; i++) {
    try {
      const fd = openSync(file, 'wx', 0o600);
      writeSync(fd, String(pid));
      closeSync(fd);
      return null;
    } catch (e) {
      if (e.code !== 'EEXIST') throw e;
      const holder = Number(String(readFileSync(file, 'utf8')).trim());
      if (holder > 0 && holder !== pid && alive(holder)) return `another run (process ${holder}) is signing`;
      rmSync(file, { force: true });
    }
  }
  return 'could not take the lock';
}

function readFailed(file) {
  try { return JSON.parse(readFileSync(file, 'utf8')) ?? {}; } catch { return {}; }
}

export async function run(argv, { cmd = spawnCmd, home = os.homedir(), env = process.env, log = console.log, tmp = os.tmpdir(), proc = process } = {}) {
  let o;
  try { o = parseArgs(argv); } catch (e) { log(`RESULT: failed: ${e.message}`); return 2; }
  const config = path.join(home, '.config', 'yawble-release');
  const gnupg = path.join(config, 'gnupg');
  // A host task gets a small PATH: gh is often in ~/.local/bin, so the usual places are added after the given PATH.
  const seen = new Set();
  const childPath = [...String(env.PATH ?? '').split(path.delimiter), '/usr/local/bin', '/usr/bin', '/bin', path.join(home, '.local', 'bin')]
    .filter((d) => d && !seen.has(d) && seen.add(d)).join(path.delimiter);
  const childEnv = { ...env, PATH: childPath, GNUPGHOME: gnupg, GH_PROMPT_DISABLED: '1', NO_COLOR: '1' };
  const gh = (args, timeoutMs) => cmd('gh', args, { env: childEnv, timeoutMs });
  const result = (code, text) => { log(`RESULT: ${text}`); return code; };

  const listed = gh(['api', `repos/${o.repo}/releases?per_page=100`]);
  if (listed.status !== 0) return result(1, `failed: gh could not list ${o.repo}'s releases: ${listed.stderr.trim().slice(0, 300)}`);
  let releases;
  try { releases = JSON.parse(listed.stdout); } catch { return result(1, 'failed: gh gave releases that do not read as JSON'); }
  const drafts = releases
    .map((r) => ({ r, s: draftState(r) }))
    .filter((d) => d.s !== null)
    .sort((a, b) => Date.parse(a.r.created_at ?? 0) - Date.parse(b.r.created_at ?? 0));

  const failedFile = path.join(config, 'agent-sign-failed.json');
  const failed = readFailed(failedFile);
  const todo = drafts.filter((d) => d.s.state === 'work' && !failed[inputsKey(d.r, d.s.version)]);

  if (o.dryRun) {
    if (drafts.length === 0) return result(0, `dry run: no staging drafts on ${o.repo}; nothing to do`);
    for (const d of drafts) {
      const v = d.s.version;
      if (d.s.state === 'signed') log(`DRY-RUN: ${v}: skip, it already has SHA256SUMS.asc`);
      else if (d.s.state === 'waiting') log(`DRY-RUN: ${v}: skip, waiting for ${d.s.missing.join(', ')}`);
      else if (failed[inputsKey(d.r, v)]) log(`DRY-RUN: ${v}: skip, these files failed before: ${failed[inputsKey(d.r, v)]}`);
      else log(`DRY-RUN: ${v}: ${d === todo[0] ? 'would' : 'would (in a later run)'} download, check, sign and upload SHA256SUMS.asc to draft ${d.r.tag_name}`);
    }
    return result(0, `dry run: ${todo.length} draft(s) would be signed; nothing was downloaded or changed`);
  }
  if (todo.length === 0) return result(0, 'nothing to do');

  mkdirSync(config, { recursive: true, mode: 0o700 });
  const lock = path.join(config, 'agent-sign.lock');
  const busy = takeLock(lock);
  if (busy) return result(0, `nothing done: ${busy}`);

  const { r: release, s } = todo[0];
  const v = s.version;
  const key = inputsKey(release, v);
  const dir = mkdtempSync(path.join(tmp, 'yawble-agent-sign-'));
  const cleanup = () => { rmSync(dir, { recursive: true, force: true }); rmSync(lock, { force: true }); };
  const onSignal = (sig) => { cleanup(); proc?.exit?.(sig === 'SIGINT' ? 130 : 143); };
  for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) proc?.once?.(sig, onSignal);
  const notSigned = (problem) => {
    failed[key] = problem;
    writeFileSync(failedFile, JSON.stringify(failed, null, 2), { mode: 0o600 });
    log(`REPORT: ${v}: not signed: ${problem}`);
    return result(0, `${v} not signed: ${problem}`);
  };
  try {
    log(`${v}: draft ${release.tag_name} has its sealed files; downloading them`);
    const names = neededNames(v);
    const byName = new Map(release.assets.map((a) => [a.name, a]));
    for (const n of names) {
      if (!(byName.get(n).size > 0 && byName.get(n).size <= MaxAssetBytes)) return notSigned(`${n} has size ${byName.get(n).size}`);
    }
    const dl = gh(['release', 'download', release.tag_name, '--repo', o.repo, '--dir', dir, ...names.flatMap((n) => ['--pattern', n])], 1_200_000);
    if (dl.status !== 0) return result(1, `failed: gh could not download ${v}'s files: ${dl.stderr.trim().slice(0, 300)}`);
    for (const n of names) {
      const f = path.join(dir, n);
      if (!existsSync(f)) return notSigned(`${n} did not download`);
      if (statSync(f).size !== byName.get(n).size) return notSigned(`${n} downloaded at ${statSync(f).size} bytes, not ${byName.get(n).size}`);
    }

    const sealed = parseSealed(readFileSync(path.join(dir, `${v}.sealed`), 'utf8'));
    if (!sealed) return notSigned(`${v}.sealed is not one line holding a sha256`);
    const sumsFile = path.join(dir, 'SHA256SUMS');
    const sumsHash = sha256Of(sumsFile);
    if (sumsHash !== sealed) return notSigned(`SHA256SUMS (sha256 ${sumsHash}) is not the sealed one (${sealed})`);
    const parsed = parseSums(readFileSync(sumsFile, 'utf8'), v);
    if (parsed.problem) return notSigned(parsed.problem);
    const check = checkBuilds(dir, parsed.sums);
    for (const l of check.lines) log(`sha256sum -c: ${l}`);
    if (!check.ok) return notSigned(`sha256sum -c: ${check.lines.filter((l) => !l.endsWith(': OK')).join('; ')}`);

    const asc = path.join(dir, 'SHA256SUMS.asc');
    const signed = cmd('gpg', ['--batch', '--no-tty', '--pinentry-mode', 'error', '--local-user', Fingerprint, '--armor', '--detach-sign', '--output', asc, sumsFile], { env: childEnv, timeoutMs: 120_000 });
    if (signed.status !== 0 || !existsSync(asc)) return notSigned(`gpg could not sign: ${signed.stderr.trim().split('\n').at(-1)?.slice(0, 200) ?? `exit ${signed.status}`}`);
    const verified = cmd('gpg', ['--batch', '--no-tty', '--status-fd', '1', '--verify', asc, sumsFile], { env: childEnv, timeoutMs: 120_000 });
    const vs = verifyStatus(verified.stdout);
    if (verified.status !== 0 || !vs.ok) return notSigned(vs.problem ?? `gpg --verify exited ${verified.status}`);
    const goodLine = verified.stderr.split('\n').find((l) => l.includes('Good signature from'))?.trim();
    log(goodLine ?? `gpg --verify: Good signature from "${KeyUid}"`);

    // The draft as it is now: still a draft, the same files we checked, and still no signature.
    const now = gh(['api', `repos/${o.repo}/releases/${release.id}`]);
    if (now.status !== 0) return result(1, `failed: gh could not read draft ${release.tag_name} again: ${now.stderr.trim().slice(0, 300)}`);
    const current = JSON.parse(now.stdout);
    const cs = draftState(current);
    if (!cs || cs.version !== v) return notSigned(`draft ${release.tag_name} is no longer a staging draft of ${v}; nothing uploaded`);
    if (cs.state === 'signed') return result(0, `${v}: SHA256SUMS.asc appeared on the draft meanwhile; nothing uploaded`);
    if (inputsKey(current, v) !== key) return result(0, `${v}: the draft's files changed while they were checked; nothing uploaded (the next run checks the new ones)`);

    const up = gh(['release', 'upload', release.tag_name, '--repo', o.repo, asc], 300_000);
    if (up.status !== 0) return result(1, `failed: gh could not upload SHA256SUMS.asc for ${v}: ${up.stderr.trim().slice(0, 300)}`);
    const after = gh(['api', `repos/${o.repo}/releases/${release.id}`]);
    const ascAsset = after.status === 0 ? (JSON.parse(after.stdout).assets ?? []).find((a) => a.name === 'SHA256SUMS.asc') : null;
    if (!ascAsset || ascAsset.size !== statSync(asc).size) return result(1, `failed: uploaded SHA256SUMS.asc for ${v}, but the draft does not list it at its size`);
    log(`REPORT: ${v}: signed`);
    return result(0, `signed ${v}: SHA256SUMS.asc is on draft ${release.tag_name}`);
  } finally {
    for (const sig of ['SIGINT', 'SIGTERM', 'SIGHUP']) proc?.off?.(sig, onSignal);
    cleanup();
  }
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  run(process.argv.slice(2)).then((code) => { process.exitCode = code; }, (e) => {
    console.log(`RESULT: failed: ${e?.message ?? e}`);
    process.exitCode = 1;
  });
}
