// What the Mac build does to the code signatures of the files it adds under Contents/Resources/core and bin
// (packaging/mac-signatures.cjs, mac-adhoc-sign.cjs): the old signature is removed first, then the files are signed,
// then each is verified by itself, on both paths (ad hoc, and Developer ID). A fake codesign with a signature per file
// stands in for the real tool: it refuses to re-sign a file that still carries a maker's signature, as codesign does.
// Nothing real is signed; this runs on any OS. Run: node --test packaging/tests/mac-signatures.test.mjs
import assert from 'node:assert/strict';
import { appendFileSync, linkSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const require = createRequire(import.meta.url);
const mac = require('../mac-signatures.cjs');
const { adhocSign } = require('../mac-adhoc-sign.cjs');
const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');

const TEAM = 'JJJWHP3F52';
const MACHO = Buffer.from([0xcf, 0xfa, 0xed, 0xfe, 0x0c, 0x00, 0x00, 0x01, 1, 2, 3, 4]);
const FAT = Buffer.from([0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 2, 1, 2, 3, 4]);
const JAVA_CLASS = Buffer.from([0xca, 0xfe, 0xba, 0xbe, 0, 0, 0, 0x34, 1, 2, 3, 4]);

let root;
let app;
const put = (rel, bytes = MACHO) => {
  const p = path.join(app, ...rel.split('/'));
  mkdirSync(path.dirname(p), { recursive: true });
  writeFileSync(p, bytes);
  return p;
};

beforeEach(() => {
  root = mkdtempSync(path.join(os.tmpdir(), 'yawble-macsig-test-'));
  app = path.join(root, 'Yawble.app');
});
afterEach(() => rmSync(root, { recursive: true, force: true }));

/**
 * A codesign with state per file: undefined = unsigned, otherwise { by, team, flags }. `calls` is the list of argument
 * lists in order. A re-sign of a file that is still signed by its maker fails as codesign does.
 */
function fakeCodesign(initial = {}, { failRemoval = {}, failSign = {} } = {}) {
  const state = new Map(Object.entries(initial));
  const calls = [];
  const codesign = (args) => {
    calls.push(args);
    const file = args[args.length - 1];
    const op = args[0];
    if (op === '--remove-signature') {
      if (failRemoval[file]) return { status: 1, stdout: '', stderr: `${file}: ${failRemoval[file]}` };
      if (!state.get(file)) return { status: 1, stdout: '', stderr: `${file}: code object is not signed at all` };
      state.delete(file);
      appendFileSync(file, 'x'); // codesign rewrites the file in place
      return { status: 0, stdout: '', stderr: '' };
    }
    if (op === '--force') {
      if (failSign[file]) return { status: 1, stdout: '', stderr: `${file}: ${failSign[file]}` };
      if (state.get(file)) return { status: 1, stdout: '', stderr: `${file}: replacing existing signature\n${file}: timestamps differ by 182 seconds - check your system clock` };
      state.set(file, { by: 'adhoc', team: 'not set', flags: '0x2(adhoc)' });
      return { status: 0, stdout: '', stderr: '' };
    }
    if (op === '--verify') {
      const verifiedFile = args[args.length - 1];
      if (!state.get(verifiedFile)) return { status: 1, stdout: '', stderr: `${verifiedFile}: code object is not signed at all` };
      return { status: 0, stdout: '', stderr: `${verifiedFile}: valid on disk` };
    }
    if (op === '--display') {
      const s = state.get(file);
      if (!s) return { status: 1, stdout: '', stderr: `${file}: code object is not signed at all` };
      return { status: 0, stdout: '', stderr: `Executable=${file}\nCodeDirectory v=20500 size=900 flags=${s.flags} hashes=3+2\nTeamIdentifier=${s.team}\n` };
    }
    return { status: 2, stdout: '', stderr: `unexpected ${args.join(' ')}` };
  };
  return { codesign, calls, state };
}

/** What electron-builder's signing leaves: every Mach-O file signed with the Developer ID and the hardened runtime. */
const developerIdSign = (state, files, over = {}) => {
  for (const f of files) state.set(f, { by: 'developer-id', team: TEAM, flags: '0x10000(runtime)', ...over[f] });
};

const bundle = () => ({
  libclrgc: put('Contents/Resources/core/libclrgc.dylib'),
  core: put('Contents/Resources/core/yawble-core'),
  bridge: put('Contents/Resources/bin/yawble-bridge'),
  shim: put('Contents/Resources/bin/dotnet-shim/dotnet'),
  fat: put('Contents/Resources/bin/universal', FAT),
});

const MS = { by: 'microsoft', team: 'UBF8T346G9', flags: '0x10000(runtime)' };

test('ad hoc: the signature is removed, then the files are signed, then each is verified', () => {
  const f = bundle();
  const fake = fakeCodesign({ [f.libclrgc]: MS, [f.core]: MS });
  adhocSign(app, { codesign: fake.codesign });
  const kinds = fake.calls.map((a) => (a[0] === '--remove-signature' ? 'remove' : a[0] === '--force' ? 'sign' : 'verify'));
  const firstSign = kinds.indexOf('sign');
  const firstVerify = kinds.indexOf('verify');
  assert.ok(kinds.lastIndexOf('remove') < firstSign, `removals first: ${kinds}`);
  assert.ok(kinds.lastIndexOf('sign') < firstVerify, `signing before verifying: ${kinds}`);
  assert.equal(kinds.filter((k) => k === 'remove').length, 5);
  // the app itself is signed last (--deep) and verified as a whole, then each file by itself
  assert.deepEqual(fake.calls[kinds.lastIndexOf('sign')], ['--force', '--sign', '-', '--deep', app]);
  assert.deepEqual(fake.calls[firstVerify], ['--verify', '--deep', '--strict', '--verbose=2', app]);
  for (const file of Object.values(f)) assert.ok(fake.calls.some((a) => a[0] === '--verify' && a.at(-1) === file && !a.includes('--deep')), `${file} verified by itself`);
});

test('without the removal, signing over a maker\'s signature fails: that is what the removal is for', () => {
  const f = bundle();
  const fake = fakeCodesign({ [f.libclrgc]: MS });
  assert.throws(() => mac.signAdhoc(app, { codesign: fake.codesign }), (e) => e.message.includes(f.libclrgc) && /timestamps differ by 182 seconds/.test(e.message));
});

test('Developer ID: removal, then electron-builder\'s signing, then per-file verify with Team ID and runtime', () => {
  const f = bundle();
  const fake = fakeCodesign({ [f.libclrgc]: MS, [f.bridge]: MS });
  const { removed, alreadyUnsigned, files } = mac.removeSignatures(app, { codesign: fake.codesign });
  assert.deepEqual([removed, alreadyUnsigned, files.length], [2, 3, 5]);
  developerIdSign(fake.state, files);
  const checked = mac.verifyFiles(app, { codesign: fake.codesign, teamId: TEAM });
  assert.equal(checked.length, 5);
  const kinds = fake.calls.map((a) => a[0]);
  assert.ok(kinds.lastIndexOf('--remove-signature') < kinds.indexOf('--verify'));
});

test('a file with no signature is not an error on removal', () => {
  const f = bundle();
  const fake = fakeCodesign({ [f.core]: MS });
  const r = mac.removeSignatures(app, { codesign: fake.codesign });
  assert.equal(r.removed, 1);
  assert.equal(r.alreadyUnsigned, 4);
});

test('a removal that fails for another reason stops the build and names the file with codesign\'s words', () => {
  const f = bundle();
  const fake = fakeCodesign({ [f.core]: MS, [f.bridge]: MS }, { failRemoval: { [f.bridge]: 'invalid or unsupported format for signature' } });
  assert.throws(
    () => mac.removeSignatures(app, { codesign: fake.codesign }),
    (e) => e.message.includes(f.bridge) && e.message.includes('invalid or unsupported format for signature') && e.message.includes('--remove-signature'),
  );
});

test('a codesign that cannot run is reported with the file', () => {
  const f = bundle();
  const codesign = () => ({ status: -1, stdout: '', stderr: 'codesign could not run: spawn codesign ENOENT' });
  assert.throws(() => mac.removeSignatures(app, { codesign }), (e) => e.message.includes('ENOENT') && Object.values(f).some((file) => e.message.includes(file)));
});

test('a failing signing names the file and shows codesign\'s words', () => {
  const f = bundle();
  const fake = fakeCodesign({}, { failSign: { [f.core]: 'resource fork, Finder information, or similar detritus not allowed' } });
  assert.throws(() => mac.signAdhoc(app, { codesign: fake.codesign }), (e) => e.message.includes(f.core) && e.message.includes('detritus not allowed'));
});

test('a file left unsigned after signing stops the build and is named, with codesign\'s words, on both paths', () => {
  const f = bundle();
  const fake = fakeCodesign();
  const all = mac.payloadFiles(app);
  developerIdSign(fake.state, all.filter((x) => x !== f.shim));
  for (const opts of [{}, { teamId: TEAM }]) {
    assert.throws(() => mac.verifyFiles(app, { codesign: fake.codesign, ...opts }), (e) => e.message.includes(f.shim) && e.message.includes('code object is not signed at all') && !e.message.includes(`${f.core}:`));
  }
});

test('Developer ID: a wrong Team ID, ad-hoc "not set" and a missing runtime flag are each named', () => {
  const f = bundle();
  const fake = fakeCodesign();
  developerIdSign(fake.state, mac.payloadFiles(app), {
    [f.core]: { team: 'ABCDE12345' },
    [f.bridge]: { team: 'not set', flags: '0x2(adhoc)' },
    [f.shim]: { flags: '0x0(none)' },
    [f.fat]: { flags: '0x10000(runtime)' },
  });
  let message = '';
  assert.throws(() => mac.verifyFiles(app, { codesign: fake.codesign, teamId: TEAM }), (e) => ((message = e.message), true));
  assert.match(message, new RegExp(`${f.core.replace(/[\\^$.*+?()[\]{}|]/g, '\\$&')}: Team ID is "ABCDE12345", expected ${TEAM}`));
  assert.match(message, /yawble-bridge: Team ID is "not set"/);
  assert.match(message, /yawble-bridge: the hardened runtime flag is not set/);
  assert.match(message, /dotnet: the hardened runtime flag is not set \(flags: none\)/);
  assert.doesNotMatch(message, /universal:/);
  assert.doesNotMatch(message, /libclrgc/);
});

test('a missing Team ID in codesign\'s output is a failure', () => {
  const f = bundle();
  const fake = fakeCodesign();
  developerIdSign(fake.state, mac.payloadFiles(app));
  const noTeam = (args) => {
    const r = fake.codesign(args);
    return args[0] === '--display' ? { ...r, stderr: r.stderr.replace(/TeamIdentifier=.*\n/, '') } : r;
  };
  assert.throws(() => mac.verifyFiles(app, { codesign: noTeam, teamId: TEAM }), (e) => e.message.includes(f.core) && e.message.includes('Team ID is "missing"'));
});

test('an expected Team ID that is not set or not a Team ID is a failure before any file is read', () => {
  bundle();
  const fake = fakeCodesign();
  for (const bad of ['', 'not set', 'abc']) {
    assert.throws(() => mac.verifyFiles(app, { codesign: fake.codesign, teamId: bad }), /not a Team ID/);
  }
  assert.equal(fake.calls.length, 0);
});

test('the expected Team ID is the signed app\'s, and the app\'s must be the publisher\'s constant in the core', () => {
  const fake = fakeCodesign({ [app]: { team: TEAM, flags: '0x10000(runtime)' } });
  assert.equal(mac.expectedTeamId(app, repo, { codesign: fake.codesign }), TEAM);
  const other = fakeCodesign({ [app]: { team: 'ABCDE12345', flags: '0x10000(runtime)' } });
  assert.throws(() => mac.expectedTeamId(app, repo, { codesign: other.codesign }), /ABCDE12345.*publisher's is JJJWHP3F52/);
  const adhoc = fakeCodesign({ [app]: { team: 'not set', flags: '0x2(adhoc)' } });
  assert.throws(() => mac.expectedTeamId(app, repo, { codesign: adhoc.codesign }), /has no Team ID/);
});

test('only core and bin are touched: Electron\'s frameworks and helpers are never named to codesign', () => {
  const f = bundle();
  const framework = put('Contents/Frameworks/Electron Framework.framework/Versions/A/Electron Framework');
  const helper = put('Contents/Frameworks/Yawble Helper.app/Contents/MacOS/Yawble Helper');
  const main = put('Contents/MacOS/Yawble');
  const resourcesLoose = put('Contents/Resources/other.dylib');
  const fake = fakeCodesign(Object.fromEntries([...Object.values(f), framework, helper, main, resourcesLoose].map((x) => [x, MS])));
  mac.removeSignatures(app, { codesign: fake.codesign });
  mac.signAdhoc(app, { codesign: fake.codesign });
  const named = new Set(fake.calls.map((a) => a.at(-1)));
  for (const untouched of [framework, helper, main, resourcesLoose]) assert.ok(!named.has(untouched), `${untouched} must not be named`);
  assert.ok(fake.state.get(framework), 'Electron\'s own signature stays');
});

test('the stage is untouched: a file hard-linked from it gets its own copy before codesign changes it', (t) => {
  const f = bundle();
  const stageFile = path.join(root, 'stage', 'osx-arm64', 'core', 'libclrgc.dylib');
  mkdirSync(path.dirname(stageFile), { recursive: true });
  rmSync(f.libclrgc);
  writeFileSync(stageFile, MACHO);
  try {
    linkSync(stageFile, f.libclrgc); // what electron-builder does with USE_HARD_LINKS=true
  } catch (e) {
    t.skip(`this machine does not allow hard links (${e.code})`);
    return;
  }
  const before = readFileSync(stageFile);
  const fake = fakeCodesign({ [f.libclrgc]: MS });
  mac.removeSignatures(app, { codesign: fake.codesign });
  assert.deepEqual(readFileSync(stageFile), before, 'the stage file is byte for byte as it was');
  assert.notDeepEqual(readFileSync(f.libclrgc), before, 'the app\'s file was changed by codesign');
  assert.ok(!fake.calls.some((a) => a.at(-1) === stageFile));
});

test('a file with more than one link is replaced by its own copy; a file with one link is left in place', () => {
  const f = bundle();
  const inode = (p) => statSync(p).ino;
  const before = { libclrgc: inode(f.libclrgc), core: inode(f.core) };
  const fake = fakeCodesign({ [f.libclrgc]: MS, [f.core]: MS });
  mac.removeSignatures(app, { codesign: fake.codesign, linksOf: (p) => (p === f.libclrgc ? 2 : 1) });
  assert.notEqual(inode(f.libclrgc), before.libclrgc);
  assert.equal(inode(f.core), before.core);
  assert.equal(readFileSync(f.libclrgc).subarray(0, MACHO.length).compare(MACHO), 0, 'same content, mode kept');
  assert.ok(!readdirSync(path.dirname(f.libclrgc)).some((n) => n.endsWith('.own')), 'no temporary copy is left');
});
test('files that are not Mach-O are skipped: managed libraries, scripts, text, Java classes, empty and short files', () => {
  const f = bundle();
  put('Contents/Resources/core/System.Private.CoreLib.dll', Buffer.from('MZ\x90\x00 managed'));
  put('Contents/Resources/core/yawble-core.runtimeconfig.json', Buffer.from('{}'));
  put('Contents/Resources/bin/run.sh', Buffer.from('#!/bin/sh\n'));
  put('Contents/Resources/bin/Some.class', JAVA_CLASS);
  put('Contents/Resources/bin/empty', Buffer.alloc(0));
  put('Contents/Resources/bin/short', Buffer.from([0xcf, 0xfa]));
  const files = mac.payloadFiles(app);
  assert.deepEqual(files, Object.values(f).sort());
});

test('a packed app without core or bin is an error, not an empty list', () => {
  put('Contents/Resources/core/yawble-core');
  assert.throws(() => mac.payloadFiles(app), /no Contents[\\/]Resources[\\/]bin/);
});

test('the hook does nothing for another platform', async () => {
  const hook = require('../mac-adhoc-sign.cjs').default;
  await hook({ electronPlatformName: 'win32', appOutDir: root, packager: { appInfo: { productFilename: 'Yawble' } } });
});
