// The packaged app's Electron fuses and its archive's integrity record (packaging/fuses.mjs), against a copy of the
// Electron binary from shell/node_modules in a temp folder. The copy is written to and read; it is never started.
// The integrity record is written by electron-builder's own code, as a build does, over a small archive made here.
// Run: node --test packaging/tests/
import assert from 'node:assert/strict';
import { cpSync, existsSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import os from 'node:os';
import path from 'node:path';
import { after, before, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import { appFuses, asarHeaderHash, flipAppFuses, integrityRecord, readFuses, resourcesDir, validatesIntegrity, verifyPackagedApp } from '../fuses.mjs';

const require = createRequire(import.meta.url);
const here = path.dirname(fileURLToPath(import.meta.url));
const dist = path.join(here, '..', '..', 'shell', 'node_modules', 'electron', 'dist');
const host = { win32: 'win', darwin: 'osx', linux: 'linux' }[process.platform];
const stock = path.join(dist, { win: 'electron.exe', osx: 'Electron.app', linux: 'electron' }[host]);
const skip = existsSync(stock) ? false : 'Electron is not installed in shell/node_modules';

let root;
let binary;

/** An archive with the given text as its one source file. */
async function writeAsar(target, text, base = root) {
  const src = path.join(base, `src-${Date.now()}-${Math.random().toString(16).slice(2)}`);
  mkdirSync(src, { recursive: true });
  writeFileSync(path.join(src, 'package.json'), '{"name":"fixture","main":"index.js"}');
  writeFileSync(path.join(src, 'index.js'), text);
  mkdirSync(path.dirname(target), { recursive: true });
  await require('@electron/asar').createPackage(src, target);
}

before(() => {
  if (skip) return;
  root = mkdtempSync(path.join(os.tmpdir(), 'yawble-fuses-test-'));
  binary = path.join(root, 'app', { win: 'yawble.exe', osx: 'Yawble.app', linux: 'yawble' }[host]);
  mkdirSync(path.dirname(binary), { recursive: true });
  cpSync(stock, binary, { recursive: true, verbatimSymlinks: true });
});

after(() => {
  if (root) rmSync(root, { recursive: true, force: true });
});

test('every OS turns run-as-Node, NODE_OPTIONS and --inspect off and loads the app from its archive only', () => {
  for (const name of ['win', 'osx', 'linux']) {
    const fuses = appFuses(name);
    assert.equal(fuses.RunAsNode, false);
    assert.equal(fuses.EnableNodeOptionsEnvironmentVariable, false);
    assert.equal(fuses.EnableNodeCliInspectArguments, false);
    assert.equal(fuses.OnlyLoadAppFromAsar, true);
  }
});

test('archive integrity is validated where Electron validates it: Windows and macOS, not Linux', () => {
  assert.equal(appFuses('win').EnableEmbeddedAsarIntegrityValidation, true);
  assert.equal(appFuses('osx').EnableEmbeddedAsarIntegrityValidation, true);
  assert.equal('EnableEmbeddedAsarIntegrityValidation' in appFuses('linux'), false);
  assert.deepEqual(['win', 'osx', 'linux'].map(validatesIntegrity), [true, true, false]);
});

test('the cookie, file protocol and V8 snapshot fuses are left as Electron ships them', () => {
  for (const name of ['win', 'osx', 'linux']) {
    const fuses = appFuses(name);
    for (const left of ['EnableCookieEncryption', 'GrantFileProtocolExtraPrivileges', 'LoadBrowserProcessSpecificV8Snapshot']) assert.equal(left in fuses, false);
  }
});

test('the stock Electron has the fuses the app turns off, and a packed one without them fails the check', { skip }, async () => {
  const fuses = await readFuses(binary);
  assert.equal(fuses.RunAsNode, true);
  assert.equal(fuses.EnableNodeOptionsEnvironmentVariable, true);
  assert.equal(fuses.EnableNodeCliInspectArguments, true);
  assert.equal(fuses.OnlyLoadAppFromAsar, false);
  assert.equal(fuses.EnableEmbeddedAsarIntegrityValidation, false);
  await writeAsar(path.join(resourcesDir(binary, host), 'app.asar'), 'one');
  await assert.rejects(verifyPackagedApp(binary, host), /the fuse RunAsNode is true, not false.*the fuse OnlyLoadAppFromAsar is false, not true/);
});

test('flipping sets each fuse in the binary and leaves the others', { skip }, async () => {
  const stockFuses = await readFuses(binary);
  await flipAppFuses(binary, host);
  const fuses = await readFuses(binary);
  assert.equal(fuses.RunAsNode, false);
  assert.equal(fuses.EnableNodeOptionsEnvironmentVariable, false);
  assert.equal(fuses.EnableNodeCliInspectArguments, false);
  assert.equal(fuses.OnlyLoadAppFromAsar, true);
  assert.equal(fuses.EnableEmbeddedAsarIntegrityValidation, host !== 'linux');
  for (const left of ['EnableCookieEncryption', 'GrantFileProtocolExtraPrivileges', 'LoadBrowserProcessSpecificV8Snapshot']) assert.equal(fuses[left], stockFuses[left], left);
});

test('Linux: the flipped app passes the check with its archive and carries no integrity record', { skip: skip || (host !== 'linux' && 'runs on Linux') }, async () => {
  const checked = await verifyPackagedApp(binary, 'linux');
  assert.equal(checked.integrity, null);
});

test('Windows: the record electron-builder writes into the executable is the archive\'s header hash, and the fuses survive it', { skip: skip || (host !== 'win' && 'runs on Windows') }, async () => {
  const resources = resourcesDir(binary, 'win');
  const asar = path.join(resources, 'app.asar');
  await assert.rejects(verifyPackagedApp(binary, 'win'), /carries no integrity record/);

  // electron-builder's own steps: the hash of every archive in resources, written as the executable's resource.
  const { computeData } = require('app-builder-lib/out/asar/integrity');
  const { addWinAsarIntegrity } = require('app-builder-lib/out/electron/electronWin');
  const data = await computeData({ resourcesPath: resources, resourcesRelativePath: 'resources', resourcesDestinationPath: resources, extraResourceMatchers: [] });
  await addWinAsarIntegrity(binary, data);

  const record = integrityRecord(binary, 'win');
  assert.deepEqual(record, { algorithm: 'SHA256', hash: asarHeaderHash(asar) });
  const checked = await verifyPackagedApp(binary, 'win');
  assert.equal(checked.fuses.RunAsNode, false);
  assert.equal(checked.fuses.EnableEmbeddedAsarIntegrityValidation, true);

  // Another archive in its place: the record differs from its header hash, which is what Electron refuses at start.
  await writeAsar(asar, 'a changed program, longer than the first');
  assert.notEqual(asarHeaderHash(asar), record.hash);
  await assert.rejects(verifyPackagedApp(binary, 'win'), /is not app\.asar's header hash/);
});

test('macOS: the record is read from Info.plist and compared with the archive\'s header hash', async () => {
  const dir = mkdtempSync(path.join(os.tmpdir(), 'yawble-fuses-plist-'));
  try {
    const app = path.join(dir, 'Yawble.app');
    const asar = path.join(resourcesDir(app, 'osx'), 'app.asar');
    await writeAsar(asar, 'one', dir);
    const info = (hash) => require('plist').build({ CFBundleName: 'Yawble', ElectronAsarIntegrity: { 'Resources/app.asar': { algorithm: 'SHA256', hash } } });
    writeFileSync(path.join(app, 'Contents', 'Info.plist'), info(asarHeaderHash(asar)));
    assert.deepEqual(integrityRecord(app, 'osx'), { algorithm: 'SHA256', hash: asarHeaderHash(asar) });
    writeFileSync(path.join(app, 'Contents', 'Info.plist'), require('plist').build({ CFBundleName: 'Yawble' }));
    assert.equal(integrityRecord(app, 'osx'), null);
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
});
