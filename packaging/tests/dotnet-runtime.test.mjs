// The .NET runtime floor (packaging/dotnet-runtime.mjs): the core's runtimeconfig and the Native AOT programs' record,
// checked with fake version files in a temp folder. Nothing is published or built.
// Run: node --test packaging/tests/dotnet-runtime.test.mjs   (scripts/test-all.sh and scripts/test-steps.ps1 run it)
import assert from 'node:assert/strict';
import { mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';
import {
  MINIMUM_RUNTIME, RECORD_NAME, assertStageRuntime, checkCoreRuntimeConfig, checkNativeRecord, compareVersions, nativeRuntimeOfProject,
  parseVersion, rangeVersion, refusal, writeRecord,
} from '../dotnet-runtime.mjs';

const here = path.dirname(fileURLToPath(import.meta.url));
const repo = path.resolve(here, '..', '..');
const root = mkdtempSync(path.join(tmpdir(), 'dotnet-runtime-'));
after(() => rmSync(root, { recursive: true, force: true }));
let n = 0;
const fresh = () => { const d = path.join(root, String(++n)); mkdirSync(d, { recursive: true }); return d; };

const runtimeConfig = (...frameworks) => JSON.stringify({ runtimeOptions: { tfm: 'net10.0', includedFrameworks: frameworks.map((v, i) => ({ name: i === 0 ? 'Microsoft.NETCore.App' : `Other.Framework${i}`, version: v })) } });
function core(text) {
  const f = path.join(fresh(), 'yawble-core.runtimeconfig.json');
  writeFileSync(f, text);
  return f;
}
const programs = ['yawble-bridge', 'yawble-grok-auth', 'yawble-guardcheck', 'yawble-run', 'yawble-companion'];
/** A stage folder with the programs' files and a record with these versions (a name missing from versions has no entry). */
function stageWith(versions, { files = programs, record = true, coreConfig = runtimeConfig('10.0.16') } = {}) {
  const stage = fresh();
  mkdirSync(path.join(stage, 'core'));
  mkdirSync(path.join(stage, 'bin'));
  writeFileSync(path.join(stage, 'core', 'yawble-core.runtimeconfig.json'), coreConfig);
  for (const f of files) writeFileSync(path.join(stage, 'bin', f), '');
  if (record) writeFileSync(path.join(stage, RECORD_NAME), JSON.stringify({ programs: Object.fromEntries(Object.entries(versions).map(([k, v]) => [k, { version: v }])) }));
  return { stage, programs: programs.map((name) => ({ name, file: path.join(stage, 'bin', name) })) };
}
const all = (v) => Object.fromEntries(programs.map((p) => [p, v]));

test('the minimum is 10.0.16, and build.mjs does not repeat it', () => {
  assert.equal(MINIMUM_RUNTIME, '10.0.16');
  const build = readFileSync(path.join(repo, 'packaging', 'build.mjs'), 'utf8');
  assert.doesNotMatch(build, /10\.0\.16/);
});

test('versions compare as numbers, and a prerelease is below its release', () => {
  assert.ok(compareVersions('10.0.9', '10.0.16') < 0);
  assert.ok(compareVersions('10.0.15', '10.0.16') < 0);
  assert.equal(compareVersions('10.0.16', '10.0.16'), 0);
  assert.ok(compareVersions('10.0.17', '10.0.16') > 0);
  assert.ok(compareVersions('11.0.0', '10.0.16') > 0);
  assert.ok(compareVersions('10.0.16-rc.1.25101.3', '10.0.16') < 0);
  assert.ok(compareVersions('10.0.17-rc.1.25101.3', '10.0.16') > 0);
  assert.ok(compareVersions('10.0.16-rc.2', '10.0.16-rc.10') < 0);
  assert.equal(parseVersion('10.0.x'), null);
  assert.equal(parseVersion(''), null);
  assert.equal(parseVersion(undefined), null);
});

test('the core: 10.0.16, 10.0.17 and 11.0.0 are accepted', () => {
  for (const v of ['10.0.16', '10.0.17', '11.0.0']) assert.deepEqual(checkCoreRuntimeConfig(core(runtimeConfig(v))), [], v);
});

test('the core: 10.0.15 and 10.0.9 are refused, with the program, the version, the minimum and what to do', () => {
  for (const v of ['10.0.15', '10.0.9']) {
    const [m, ...rest] = checkCoreRuntimeConfig(core(runtimeConfig(v)));
    assert.equal(rest.length, 0);
    assert.equal(m, `yawble-core (Microsoft.NETCore.App) was built with .NET runtime ${v}, below the minimum 10.0.16. Update the .NET SDK on this computer to one that carries runtime 10.0.16 or later, and build again.`);
  }
});

test('the core: a prerelease of the minimum is refused', () => {
  assert.equal(checkCoreRuntimeConfig(core(runtimeConfig('10.0.16-rc.1.25101.3'))).length, 1);
});

test('the core: one old framework among good ones is refused, and each old one is named', () => {
  const [one] = checkCoreRuntimeConfig(core(runtimeConfig('10.0.16', '10.0.12', '10.0.20')));
  assert.match(one, /Other\.Framework1\) was built with .NET runtime 10\.0\.12/);
  assert.equal(checkCoreRuntimeConfig(core(runtimeConfig('10.0.1', '10.0.2'))).length, 2);
});

test('the core: a missing file, broken JSON, no includedFrameworks and an unreadable version are refused', () => {
  assert.equal(checkCoreRuntimeConfig(path.join(fresh(), 'missing.json')).length, 1);
  assert.match(checkCoreRuntimeConfig(path.join(fresh(), 'missing.json'))[0], /cannot be read .* is missing\); the minimum is 10\.0\.16\. Update the \.NET SDK/);
  assert.match(checkCoreRuntimeConfig(core('{ not json'))[0], /not valid JSON/);
  assert.match(checkCoreRuntimeConfig(core(JSON.stringify({ runtimeOptions: { tfm: 'net10.0' } })))[0], /lists no includedFrameworks/);
  assert.match(checkCoreRuntimeConfig(core(JSON.stringify({ runtimeOptions: { includedFrameworks: [] } })))[0], /lists no includedFrameworks/);
  assert.match(checkCoreRuntimeConfig(core(runtimeConfig('ten')))[0], /is not a version/);
  assert.match(checkCoreRuntimeConfig(core(JSON.stringify({ runtimeOptions: { includedFrameworks: [{ name: 'Microsoft.NETCore.App' }] } })))[0], /is not a version/);
});

test('the native programs: good versions pass, an old one is named with its version', () => {
  const ok = stageWith(all('10.0.16'));
  assert.deepEqual(checkNativeRecord(path.join(ok.stage, RECORD_NAME), ok.programs), []);
  const old = stageWith({ ...all('10.0.17'), 'yawble-run': '10.0.15' });
  const [m, ...rest] = checkNativeRecord(path.join(old.stage, RECORD_NAME), old.programs);
  assert.equal(rest.length, 0);
  assert.match(m, /^yawble-run was built with \.NET runtime 10\.0\.15, below the minimum 10\.0\.16\. Update the \.NET SDK on this computer/);
});

test('the native programs: a program with no entry, no file, no record or a broken record is refused', () => {
  const { 'yawble-run': _, ...most } = all('10.0.16');
  const noEntry = stageWith(most);
  assert.match(checkNativeRecord(path.join(noEntry.stage, RECORD_NAME), noEntry.programs)[0], /^yawble-run: .*has no entry for it/);
  const noFile = stageWith(all('10.0.16'), { files: programs.filter((p) => p !== 'yawble-bridge') });
  assert.match(checkNativeRecord(path.join(noFile.stage, RECORD_NAME), noFile.programs)[0], /^yawble-bridge: .*is missing/);
  const noRecord = stageWith({}, { record: false });
  const refused = checkNativeRecord(path.join(noRecord.stage, RECORD_NAME), noRecord.programs);
  assert.equal(refused.length, programs.length);
  assert.match(refused[0], /no record of what it was built with.*stage again \(without --skip-stage\)/);
  const broken = stageWith({}, { record: false });
  writeFileSync(path.join(broken.stage, RECORD_NAME), '[');
  assert.equal(checkNativeRecord(path.join(broken.stage, RECORD_NAME), broken.programs).length, programs.length);
  const bad = stageWith(all('latest'));
  assert.match(checkNativeRecord(path.join(bad.stage, RECORD_NAME), bad.programs)[0], /cannot be read/);
});

test('assertStageRuntime passes a good stage and throws one message naming every failing program', () => {
  const good = stageWith(all('10.0.16'));
  assertStageRuntime(good);
  const bad = stageWith({ ...all('10.0.16'), 'yawble-bridge': '10.0.2', 'yawble-companion': '10.0.9' }, { coreConfig: runtimeConfig('10.0.15') });
  assert.throws(() => assertStageRuntime(bad), (e) => {
    const lines = e.message.split('\n');
    assert.equal(lines.length, 3);
    assert.match(lines[0], /^yawble-core \(Microsoft\.NETCore\.App\) was built with \.NET runtime 10\.0\.15/);
    assert.match(lines[1], /^yawble-bridge .* 10\.0\.2,/);
    assert.match(lines[2], /^yawble-companion .* 10\.0\.9,/);
    return true;
  });
  const none = stageWith({}, { record: false });
  assert.throws(() => assertStageRuntime(none), /yawble-core|yawble-bridge/);
});

test('the refusal says what is wrong, the minimum and what to do', () => {
  assert.equal(refusal('x', '10.0.1'), 'x was built with .NET runtime 10.0.1, below the minimum 10.0.16. Update the .NET SDK on this computer to one that carries runtime 10.0.16 or later, and build again.');
});

test('a project restore is read for its Native AOT runtime pack, and written to the record', () => {
  const assets = (deps) => JSON.stringify({ project: { frameworks: { 'net10.0': { downloadDependencies: deps } } } });
  const project = (text) => {
    const dir = fresh();
    mkdirSync(path.join(dir, 'obj'));
    if (text !== null) writeFileSync(path.join(dir, 'obj', 'project.assets.json'), text);
    return dir;
  };
  const pack = (version, name = 'Microsoft.NETCore.App.Runtime.NativeAOT.win-x64') => ({ name, version });
  const good = project(assets([pack('[10.0.2, 10.0.2]', 'Microsoft.NETCore.App.Runtime.win-x64'), pack('[10.0.16, 10.0.16]')]));
  assert.deepEqual(nativeRuntimeOfProject(good, 'win-x64'), { pack: 'Microsoft.NETCore.App.Runtime.NativeAOT.win-x64', version: '10.0.16' });
  assert.match(nativeRuntimeOfProject(good, 'linux-x64').why, /lists no Microsoft\.NETCore\.App\.Runtime\.NativeAOT\.linux-x64/);
  assert.match(nativeRuntimeOfProject(project(null), 'win-x64').why, /missing/);
  assert.match(nativeRuntimeOfProject(project('{'), 'win-x64').why, /not valid JSON/);
  assert.match(nativeRuntimeOfProject(project(assets([pack('[10.0.15, 10.0.16]')])), 'win-x64').why, /no single version/);
  assert.equal(rangeVersion('[10.0.16]'), '10.0.16');
  assert.equal(rangeVersion('10.0.16'), '10.0.16');
  assert.equal(rangeVersion('[10.0.16, )'), null);

  const old = project(assets([pack('[10.0.15, 10.0.15]')]));
  const none = project(null);
  const recordFile = path.join(fresh(), RECORD_NAME);
  const record = writeRecord(recordFile, 'win-x64', [{ name: 'yawble-bridge', project: good }, { name: 'yawble-run', project: old }, { name: 'yawble-guardcheck', project: none }]);
  assert.equal(record.programs['yawble-bridge'].version, '10.0.16');
  assert.equal(JSON.parse(readFileSync(recordFile, 'utf8')).programs['yawble-run'].version, '10.0.15');
  assert.match(record.programs['yawble-guardcheck'].error, /missing/);
  const files = ['yawble-bridge', 'yawble-run', 'yawble-guardcheck'].map((name) => { const file = path.join(fresh(), name); writeFileSync(file, ''); return { name, file }; });
  const refused = checkNativeRecord(recordFile, files);
  assert.equal(refused.length, 2);
  assert.match(refused[0], /^yawble-run was built with .NET runtime 10\.0\.15/);
  assert.match(refused[1], /^yawble-guardcheck: .*missing/);
});

test('build.mjs checks the stage on every run, before signing and before packaging, and records what it published', () => {
  const src = readFileSync(path.join(repo, 'packaging', 'build.mjs'), 'utf8');
  const check = src.indexOf('assertStageRuntime({ stage');
  assert.ok(check > 0, 'the check is called');
  assert.equal((src.match(/assertStageRuntime\(\{/g) ?? []).length, 1);
  assert.ok(check > src.indexOf('--version'), 'after the staged core runs');
  assert.ok(check < src.indexOf('signing.signFiles'), 'before signing');
  assert.ok(check < src.indexOf("run('npm run build'"), 'before the shell is built');
  assert.ok(check < src.indexOf("require('electron-builder')"), 'before electron-builder');
  // Not inside the staging block, so --skip-stage runs it too; the record is written inside it, after the last publish.
  const stageBlock = src.slice(src.indexOf('if (!skipStage) {'), src.indexOf('const sandboxNative'));
  assert.doesNotMatch(stageBlock, /assertStageRuntime/);
  assert.ok(stageBlock.indexOf('writeRecord(') > stageBlock.lastIndexOf("publish('"), 'the record follows every publish');
  for (const program of ['yawble-bridge', 'yawble-grok-auth', 'yawble-guardcheck', 'yawble-run', 'yawble-companion', 'dotnet-shim']) {
    assert.match(src, new RegExp(program), program);
  }
  // The record is beside core/, bin/ and roles/, not in a folder electron-builder copies.
  assert.doesNotMatch(src, /from: path\.join\(stage, RECORD_NAME\)/);
});

test('both test lists run this file', () => {
  assert.match(readFileSync(path.join(repo, 'scripts', 'test-all.sh'), 'utf8'), /node --test packaging\/tests\/dotnet-runtime\.test\.mjs/);
  assert.match(readFileSync(path.join(repo, 'scripts', 'test-steps.ps1'), 'utf8'), /'packaging\/tests\/dotnet-runtime\.test\.mjs'/);
});

test('docs/development.md names the minimum and the module; host-tasks-release.md points there', () => {
  const dev = readFileSync(path.join(repo, 'docs', 'development.md'), 'utf8');
  assert.ok(dev.includes(MINIMUM_RUNTIME), 'development.md names the minimum');
  assert.match(dev, /an SDK that carries runtime 10\.0\.16 or later/);
  assert.match(dev, /packaging\/dotnet-runtime\.mjs/);
  assert.match(dev, /BundledNETCoreAppPackageVersion/);
  const rel = readFileSync(path.join(repo, 'docs', 'host-tasks-release.md'), 'utf8');
  assert.match(rel, /10\.0\.16 or later[^]*development\.md/);
});
