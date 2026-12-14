// scripts/agent-checksums-sign.mjs: the pure parts (which drafts, the sealed hash, the sums, gpg's status) and whole
// runs against FAKES: a fake gh holding drafts and their files, a fake gpg. Nothing real runs: no gh, no gpg, no network.
// Run: node --test scripts/tests/agent-checksums-sign.test.mjs
import assert from 'node:assert/strict';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { test } from 'node:test';
import {
  buildNames, checkBuilds, draftState, Fingerprint, inputsKey, KeyUid, neededNames, parseSealed, parseSums, run, takeLock, titleVersion, verifyStatus,
} from '../agent-checksums-sign.mjs';

const V = '2026.12.13.2';
const sha = (b) => createHash('sha256').update(b).digest('hex');
const asset = (name, size = 10, id = name.length) => ({ id, name, size, updated_at: '2026-12-13T20:00:00Z' });
const draft = (names, extra = {}) => ({ id: 7, draft: true, name: `staging ${V} (not a release)`, tag_name: `stage-${V}`, created_at: '2026-12-13T20:00:00Z', assets: names.map((n) => asset(n)), ...extra });

test('only drafts titled "staging <v> (not a release)" are looked at', () => {
  assert.equal(titleVersion(`staging ${V} (not a release)`), V);
  assert.equal(titleVersion(`staging ${V}`), null);
  assert.equal(titleVersion(`v${V}`), null);
  assert.equal(draftState(draft(neededNames(V), { draft: false })), null); // published: never touched
  assert.equal(draftState(draft(neededNames(V), { name: 'something else' })), null);
});

test('a draft needs work only with <v>.sealed, SHA256SUMS and the three builds, and no SHA256SUMS.asc', () => {
  assert.deepEqual(draftState(draft(neededNames(V))), { version: V, state: 'work' });
  assert.deepEqual(draftState(draft([...neededNames(V), 'SHA256SUMS.asc'])).state, 'signed');
  const w = draftState(draft(['SHA256SUMS', ...buildNames(V)]));
  assert.equal(w.state, 'waiting');
  assert.deepEqual(w.missing, [`${V}.sealed`]);
});

test('a new upload of any needed file changes the inputs key', () => {
  const a = draft(neededNames(V));
  const b = structuredClone(a);
  b.assets[1].updated_at = '2026-12-13T21:00:00Z';
  assert.notEqual(inputsKey(a, V), inputsKey(b, V));
});

test('<v>.sealed is one line holding a sha256', () => {
  const h = 'a'.repeat(64);
  assert.equal(parseSealed(`${h}\n`), h);
  assert.equal(parseSealed(h.toUpperCase()), h);
  assert.equal(parseSealed(`${h}  SHA256SUMS\n`), null);
  assert.equal(parseSealed(`${h}\n${h}\n`), null);
  assert.equal(parseSealed(''), null);
});

test('SHA256SUMS must list exactly the three builds', () => {
  const lines = buildNames(V).map((n, i) => `${String(i).repeat(64)}  ${n}`);
  assert.equal(parseSums(lines.join('\n') + '\n', V).sums.size, 3);
  assert.equal(parseSums(lines.slice(0, 2).join('\n'), V).problem.includes('does not list'), true);
  assert.match(parseSums([...lines, `${'f'.repeat(64)}  ../evil`].join('\n'), V).problem, /not one of the three builds/);
  assert.match(parseSums([...lines, lines[0]].join('\n'), V).problem, /twice/);
  assert.match(parseSums('not a sums line', V).problem, /not "<sha256>  <file>"/);
});

test('gpg status: a good signature by exactly the release key', () => {
  const good = `[GNUPG:] GOODSIG 6E1BD9854D1BD0C3 ${KeyUid}\n[GNUPG:] VALIDSIG ${Fingerprint} 2026-12-13 1797 0 4 0 22 10 00 ${Fingerprint}\n`;
  assert.equal(verifyStatus(good).ok, true);
  assert.equal(verifyStatus(good.replaceAll(Fingerprint, 'F'.repeat(40))).ok, false);
  assert.equal(verifyStatus(`[GNUPG:] VALIDSIG ${Fingerprint} x\n`).ok, false); // no GOODSIG
  assert.equal(verifyStatus(`${good}[GNUPG:] EXPKEYSIG 6E1BD9854D1BD0C3 ${KeyUid}\n`).ok, false);
  assert.equal(verifyStatus(`[GNUPG:] BADSIG 6E1BD9854D1BD0C3 ${KeyUid}\n`).ok, false);
});

test('the lock: one run at a time, a dead holder is taken over', () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'agent-sign-lock-'));
  try {
    const f = path.join(dir, 'lock');
    assert.equal(takeLock(f, 100, () => true), null);
    assert.match(takeLock(f, 200, () => true), /process 100/);
    assert.equal(takeLock(f, 200, () => false), null);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

// ---- whole runs against a fake gh and gpg

function world({ tamperBuild = false, sealedOverride = null, extraDrafts = [] } = {}) {
  const root = mkdtempSync(path.join(os.tmpdir(), 'agent-sign-run-'));
  const home = path.join(root, 'home');
  const tmp = path.join(root, 'tmp');
  mkdirSync(home, { recursive: true });
  mkdirSync(tmp, { recursive: true });
  const files = new Map(buildNames(V).map((n) => [n, Buffer.from(`build ${n}`)]));
  const sums = Buffer.from(buildNames(V).map((n) => `${sha(files.get(n))}  ${n}`).join('\n') + '\n');
  files.set('SHA256SUMS', sums);
  files.set(`${V}.sealed`, Buffer.from(`${sealedOverride ?? sha(sums)}\n`));
  if (tamperBuild) files.set(buildNames(V)[1], Buffer.from('tampered'));
  const rel = { id: 7, draft: true, name: `staging ${V} (not a release)`, tag_name: `stage-${V}`, created_at: '2026-12-13T20:00:00Z', assets: [...files].map(([n, b], i) => ({ id: i + 1, name: n, size: b.length, updated_at: 't' })) };
  const published = { id: 3, draft: false, name: `staging ${V} (not a release)`, tag_name: `v${V}`, assets: [] };
  const calls = [];
  const cmd = (program, args) => {
    calls.push([program, ...args]);
    if (program === 'gh' && args[0] === 'api') {
      if (/releases\?per_page/.test(args[1])) return { status: 0, stdout: JSON.stringify([published, rel, ...extraDrafts]), stderr: '' };
      return { status: 0, stdout: JSON.stringify(rel), stderr: '' };
    }
    if (program === 'gh' && args[0] === 'release' && args[1] === 'download') {
      const dir = args[args.indexOf('--dir') + 1];
      for (let i = 0; i < args.length; i++) if (args[i] === '--pattern') writeFileSync(path.join(dir, args[i + 1]), files.get(args[i + 1]));
      return { status: 0, stdout: '', stderr: '' };
    }
    if (program === 'gh' && args[0] === 'release' && args[1] === 'upload') {
      const b = readFileSync(args.at(-1));
      rel.assets.push({ id: 99, name: 'SHA256SUMS.asc', size: b.length, updated_at: 't' });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (program === 'gpg' && args.includes('--detach-sign')) {
      writeFileSync(args[args.indexOf('--output') + 1], '-----BEGIN PGP SIGNATURE-----\nfake\n-----END PGP SIGNATURE-----\n');
      return { status: 0, stdout: '', stderr: '' };
    }
    if (program === 'gpg' && args.includes('--verify')) {
      return { status: 0, stdout: `[GNUPG:] GOODSIG 6E1BD9854D1BD0C3 ${KeyUid}\n[GNUPG:] VALIDSIG ${Fingerprint} d t 0 4 0 22 10 00 ${Fingerprint}\n`, stderr: `gpg: Good signature from "${KeyUid}" [ultimate]\n` };
    }
    throw new Error(`unexpected ${program} ${args.join(' ')}`);
  };
  const out = [];
  const go = (argv = []) => run(argv, { cmd, home, tmp, env: {}, log: (l) => out.push(l), proc: null });
  return { root, home, tmp, rel, calls, out, go, done: () => rmSync(root, { recursive: true, force: true }) };
}

test('a sealed draft is checked, signed, verified and its SHA256SUMS.asc uploaded; the temp folder goes', async () => {
  const w = world();
  try {
    assert.equal(await w.go(), 0);
    assert.ok(w.out.includes(`REPORT: ${V}: signed`), w.out.join('\n'));
    assert.match(w.out.at(-1), /^RESULT: signed /);
    const up = w.calls.find((c) => c[0] === 'gh' && c[2] === 'upload');
    assert.ok(up && !up.includes('--clobber'));
    assert.deepEqual(readdirSync(w.tmp), []);
    // Signed now: the next run has nothing to do and reports nothing.
    w.out.length = 0;
    assert.equal(await w.go(), 0);
    assert.deepEqual(w.out, ['RESULT: nothing to do']);
  } finally { w.done(); }
});

test('SHA256SUMS that is not the sealed one: nothing signed or uploaded, reported once', async () => {
  const w = world({ sealedOverride: 'b'.repeat(64) });
  try {
    assert.equal(await w.go(), 0);
    assert.ok(w.out.some((l) => l.startsWith(`REPORT: ${V}: not signed: SHA256SUMS (sha256`)), w.out.join('\n'));
    assert.ok(!w.calls.some((c) => c[0] === 'gpg' || c[2] === 'upload'));
    assert.deepEqual(readdirSync(w.tmp), []);
    w.out.length = 0;
    assert.equal(await w.go(), 0);
    assert.deepEqual(w.out, ['RESULT: nothing to do']); // the same files are not tried again
  } finally { w.done(); }
});

test('a build that does not match SHA256SUMS: nothing signed or uploaded', async () => {
  const w = world({ tamperBuild: true });
  try {
    assert.equal(await w.go(), 0);
    assert.ok(w.out.some((l) => l.startsWith(`REPORT: ${V}: not signed: sha256sum -c:`)), w.out.join('\n'));
    assert.ok(!w.calls.some((c) => c[0] === 'gpg' || c[2] === 'upload'));
  } finally { w.done(); }
});

test('--dry-run lists what it would do and downloads, signs and uploads nothing', async () => {
  const w = world();
  try {
    assert.equal(await w.go(['--dry-run']), 0);
    assert.ok(w.out.some((l) => l.startsWith(`DRY-RUN: ${V}: would download, check, sign and upload`)), w.out.join('\n'));
    assert.deepEqual(w.calls.map((c) => c.slice(0, 2).join(' ')), ['gh api']);
    assert.ok(!existsSync(path.join(w.home, '.config', 'yawble-release', 'agent-sign.lock')));
  } finally { w.done(); }
});
