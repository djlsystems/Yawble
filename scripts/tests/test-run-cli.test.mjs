// The recorder command (scripts/test-run/test-run.mjs): start, suite, end, failed.
// Stand-in commands are small node scripts in a temp folder; no test suite, no dotnet, no real run folder.
// Run: node --test scripts/tests/test-run-cli.test.mjs
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { after, test } from 'node:test';
import { cmdLine } from '../test-run/test-run.mjs';

const cli = path.join(path.dirname(fileURLToPath(import.meta.url)), '..', 'test-run', 'test-run.mjs');
const tmp = mkdtempSync(path.join(tmpdir(), 'yawble-test-run-cli-'));
after(() => rmSync(tmp, { recursive: true, force: true }));

const SHA = 'bcdd8180' + 'a'.repeat(32);
let rootCount = 0;
const newRoot = () => mkdtempSync(path.join(tmp, `root${rootCount++}-`));

function standIn(name, body) {
  const file = path.join(tmp, name);
  writeFileSync(file, body);
  return file;
}

function run(args, env = {}) {
  const base = { ...process.env };
  delete base.YAWBLE_TEST_RUN_DIR;
  delete base.YAWBLE_TEST_RUN_BY;
  const r = spawnSync(process.execPath, [cli, ...args], { env: { ...base, ...env }, encoding: 'buffer' });
  return { code: r.status, stdout: r.stdout, out: r.stdout.toString('utf8'), err: r.stderr.toString('utf8') };
}

function startIn(root, suites = 'core', extra = []) {
  const r = run(['start', '--repo', 'desktop', '--suites', suites, '--commit', SHA, '--ref', 'main', ...extra], {
    YAWBLE_TEST_RUNS: root,
  });
  assert.equal(r.code, 0, r.err);
  return r.out.trim();
}

const events = (dir) =>
  readFileSync(path.join(dir, 'events.jsonl'), 'utf8').split('\n').filter(Boolean).map((l) => JSON.parse(l));

const MTP = standIn(
  'mtp.mjs',
  `const w = (s) => new Promise((r) => process.stdout.write(s, r));
await w('Building...\\r\\n');
await w('passed A.B.FirstTests.One (12ms)\\r\\n  from C:\\\\x\\\\A.dll (net10.0|x64)\\r\\n');
await w('skipped A.B.FirstTests.Two\\r\\n  not today\\r\\npass');
await new Promise((r) => setTimeout(r, 50));
await w('ed A.B.SecondTests.Three (1s 5ms)\\r\\n');
await w('failed A.B.SecondTests.Four (3ms)\\r\\n  from C:\\\\x\\\\A.dll (net10.0|x64)\\r\\n  Assert.Equal() Failure\\r\\n  at X\\r\\n');
await w('Test run summary: Failed!\\r\\n');
process.exitCode = 1;
`,
);

test('suite passes the exit code through', () => {
  const exit3 = standIn('exit3.mjs', 'process.exitCode = 3;');
  const dir = startIn(newRoot());
  const r = run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, exit3], { YAWBLE_TEST_RUN_DIR: dir });
  assert.equal(r.code, 3, r.err);
  const end = events(dir).find((e) => e.type === 'suite-end');
  assert.equal(end.exitCode, 3);
});

test('suite copies output unchanged', () => {
  const bytes = Buffer.from('caf\u00e9 \u2713 line one\r\nno newline at end', 'utf8');
  const half = Math.floor(bytes.length / 2) - 1; // a split inside a multi-byte character is fine
  const script = standIn(
    'bytes.mjs',
    `const b = Buffer.from(${JSON.stringify(bytes.toString('base64'))}, 'base64');
process.stdout.write(b.subarray(0, ${half}), () => setTimeout(() => process.stdout.write(b.subarray(${half})), 30));
process.stderr.write('to stderr\\n');
`,
  );
  const dir = startIn(newRoot());
  for (const parse of ['mtp', 'none']) {
    const r = run(['suite', 'core', '--parse', parse, '--', process.execPath, script], { YAWBLE_TEST_RUN_DIR: dir });
    assert.equal(r.code, 0, r.err);
    assert.deepEqual(r.stdout, bytes);
    assert.equal(r.err, 'to stderr\n');
  }
});

test('suite records test-end, class-start/end and suite-end from mtp lines', () => {
  const root = newRoot();
  const dir = startIn(root);
  const r = run(['suite', 'core', '--parse', 'mtp', '--total', '4', '--', process.execPath, MTP], {
    YAWBLE_TEST_RUN_DIR: dir,
  });
  assert.equal(r.code, 1, r.err);
  assert.match(r.out, /Test run summary: Failed!/);
  const ev = events(dir);
  assert.ok(ev.every((e) => e.suite === 'core' && typeof e.t === 'string'));
  assert.deepEqual(
    ev.map((e) => e.type),
    ['suite-start', 'class-start', 'test-end', 'test-end', 'class-start', 'test-end', 'test-end',
      'class-end', 'class-end', 'suite-end'],
  );
  assert.equal(ev[0].total, 4);
  assert.equal(ev[0].totalIsEstimate, false);
  assert.equal(ev[1].class, 'A.B.FirstTests');
  assert.deepEqual(
    ev.filter((e) => e.type === 'test-end').map((e) => [e.class, e.name, e.ms, e.outcome]),
    [
      ['A.B.FirstTests', 'A.B.FirstTests.One', 12, 'passed'],
      ['A.B.FirstTests', 'A.B.FirstTests.Two', 0, 'skipped'],
      ['A.B.SecondTests', 'A.B.SecondTests.Three', 1005, 'passed'],
      ['A.B.SecondTests', 'A.B.SecondTests.Four', 3, 'failed'],
    ],
  );
  assert.equal(ev[6].message, 'Assert.Equal() Failure\nat X');
  const first = ev[7];
  assert.equal(first.class, 'A.B.FirstTests');
  assert.deepEqual([first.passed, first.failed, first.skipped], [1, 0, 1]);
  assert.ok(first.ms >= 12, `class ms ${first.ms} includes the first result's ms`);
  const second = ev[8];
  assert.deepEqual([second.passed, second.failed, second.skipped], [1, 1, 0]);
  assert.ok(second.ms >= 1005);
  const end = ev[9];
  assert.deepEqual([end.exitCode, end.passed, end.failed, end.skipped], [1, 2, 1, 1]);
  assert.equal(typeof end.ms, 'number');
});

test('suite-start total falls back to the previous run as an estimate', () => {
  const root = newRoot();
  const first = startIn(root);
  run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, MTP], { YAWBLE_TEST_RUN_DIR: first });
  assert.equal(run(['end', '--exit', '1'], { YAWBLE_TEST_RUN_DIR: first }).code, 0);
  const summary = JSON.parse(readFileSync(path.join(first, 'summary.json'), 'utf8'));
  assert.equal(summary.run.exitCode, 1);
  assert.equal(summary.suites.core.total, 4);
  const second = startIn(root);
  run(['suite', 'core', '--parse', 'none', '--', process.execPath, '-e', ''], { YAWBLE_TEST_RUN_DIR: second });
  const ev = events(second);
  assert.deepEqual(ev.map((e) => e.type), ['suite-start', 'suite-end']);
  assert.equal(ev[0].total, 4);
  assert.equal(ev[0].totalIsEstimate, true);
});

test('a filtered run estimates from the previous run with the same filter, a full run from a full one', () => {
  const root = newRoot();
  const full = startIn(root);
  run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, MTP], { YAWBLE_TEST_RUN_DIR: full });
  run(['end', '--exit', '1'], { YAWBLE_TEST_RUN_DIR: full });
  const one = standIn('one.mjs', "process.stdout.write('passed A.B.FirstTests.One (1ms)\\r\\n');");
  const filtered = startIn(root, 'core', ['--filter', 'A.B.FirstTests.One', '--only', 'core']);
  run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, one], { YAWBLE_TEST_RUN_DIR: filtered });
  assert.equal(events(filtered)[0].total, null, 'no earlier run with this filter');
  run(['end', '--exit', '0'], { YAWBLE_TEST_RUN_DIR: filtered });
  const again = startIn(root, 'core', ['--filter', 'A.B.FirstTests.One']);
  run(['suite', 'core', '--parse', 'none', '--', process.execPath, '-e', ''], { YAWBLE_TEST_RUN_DIR: again });
  assert.equal(events(again)[0].total, 1);
  const unfinished = startIn(root);
  run(['suite', 'core', '--parse', 'none', '--', process.execPath, '-e', ''], { YAWBLE_TEST_RUN_DIR: unfinished });
  assert.equal(events(unfinished)[0].total, 4, 'the full run, not the filtered ones');
});

test('start records --filter and --only in run.json, null without them', () => {
  const root = newRoot();
  const meta = (dir) => JSON.parse(readFileSync(path.join(dir, 'run.json'), 'utf8'));
  const plain = meta(startIn(root));
  assert.deepEqual([plain.filter, plain.only], [null, null]);
  const chosen = meta(startIn(root, 'build,core', ['--filter', 'A.B|C.D', '--only', 'build, core']));
  assert.equal(chosen.filter, 'A.B|C.D');
  assert.deepEqual(chosen.only, ['build', 'core']);
});

test('suite writes failed.json and failed prints the names', () => {
  const dir = startIn(newRoot());
  run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, MTP], { YAWBLE_TEST_RUN_DIR: dir });
  const failed = JSON.parse(readFileSync(path.join(dir, 'failed.json'), 'utf8'));
  assert.deepEqual(failed, { core: ['A.B.SecondTests.Four'] });
  const r = run(['failed', '--suite', 'core'], { YAWBLE_TEST_RUN_DIR: dir });
  assert.equal(r.code, 0, r.err);
  assert.equal(r.out.replace(/\r/g, ''), 'A.B.SecondTests.Four\n');
  assert.equal(run(['failed', '--suite', 'shell'], { YAWBLE_TEST_RUN_DIR: dir }).out, '');
});

test('suite records the result lines of a VSTest console logger with --parse vstest', () => {
  const lines = [
    'A total of 1 test files matched the specified pattern.',
    '  Passed A.B.FirstTests.One(line: "x") [11 ms]',
    '  Failed A.B.SecondTests.Two [67 ms]',
    '  Error Message:',
    '   Assert.Equal() Failure: Values differ',
    'Expected: 1',
    '  Stack Trace:',
    '     at A.B.SecondTests.Two()',
    '  Skipped A.B.FirstTests.Later [1 ms]',
    '',
    'Test Run Failed.',
    'Total tests: 3',
  ];
  const script = standIn('vstest.mjs', `process.stdout.write(${JSON.stringify(lines.join('\r\n') + '\r\n')});
process.exitCode = 1;
`);
  const dir = startIn(newRoot(), 'server');
  const r = run(['suite', 'server', '--parse', 'vstest', '--', process.execPath, script], { YAWBLE_TEST_RUN_DIR: dir });
  assert.equal(r.code, 1, r.err);
  assert.match(r.out, /Total tests: 3/);
  const ev = events(dir);
  assert.deepEqual(
    ev.filter((e) => e.type === 'test-end').map((e) => [e.class, e.name, e.ms, e.outcome]),
    [
      ['A.B.FirstTests', 'A.B.FirstTests.One(line: "x")', 11, 'passed'],
      ['A.B.SecondTests', 'A.B.SecondTests.Two', 67, 'failed'],
      ['A.B.FirstTests', 'A.B.FirstTests.Later', 1, 'skipped'],
    ],
  );
  const end = ev.at(-1);
  assert.deepEqual([end.type, end.exitCode, end.passed, end.failed, end.skipped], ['suite-end', 1, 1, 1, 1]);
  assert.deepEqual(JSON.parse(readFileSync(path.join(dir, 'failed.json'), 'utf8')), { server: ['A.B.SecondTests.Two'] });
});

test('suite with --parse none counts the reporter test-end events in suite-end', () => {
  const dir = startIn(newRoot());
  const reporter = standIn(
    'reporter.mjs',
    `import { appendEvent } from ${JSON.stringify(new URL('../test-run/runfolder.mjs', import.meta.url).href)};
const dir = process.env.YAWBLE_TEST_RUN_DIR, suite = process.env.YAWBLE_TEST_RUN_SUITE;
appendEvent(dir, suite, { type: 'test-end', class: 'a.test.ts', name: 'a > ok', ms: 1, outcome: 'passed' });
appendEvent(dir, suite, { type: 'test-end', class: 'a.test.ts', name: 'a > bad', ms: 1, outcome: 'failed' });
process.exitCode = 1;
`,
  );
  const r = run(['suite', 'shell', '--parse', 'none', '--', process.execPath, reporter], { YAWBLE_TEST_RUN_DIR: dir });
  assert.equal(r.code, 1, r.err);
  const ev = events(dir);
  assert.deepEqual(ev.map((e) => e.type), ['suite-start', 'test-end', 'test-end', 'suite-end']);
  assert.ok(ev.every((e) => e.suite === 'shell'));
  assert.deepEqual([ev[3].passed, ev[3].failed, ev[3].skipped], [1, 1, 0]);
  assert.deepEqual(JSON.parse(readFileSync(path.join(dir, 'failed.json'), 'utf8')), { shell: ['a > bad'] });
});

test('unwritable run folder still runs the step', () => {
  const file = standIn('a-file.txt', 'not a folder');
  const script = standIn('exit5.mjs', "process.stdout.write('step ran\\n'); process.exitCode = 5;");
  const r = run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, script], {
    YAWBLE_TEST_RUN_DIR: path.join(file, 'run'),
  });
  assert.equal(r.code, 5);
  assert.equal(r.out.replace(/\r/g, ''), 'step ran\n');
  const lines = r.err.split(/\r?\n/).filter(Boolean);
  assert.equal(lines.length, 1, r.err);
  assert.match(lines[0], /^test-run: recording stopped: /);
});

test('start joins an unfinished run in YAWBLE_TEST_RUN_DIR', () => {
  const root = newRoot();
  const dir = startIn(root);
  const args = ['start', '--repo', 'desktop', '--suites', 'core', '--commit', SHA, '--ref', 'main'];
  const joined = run(args, { YAWBLE_TEST_RUNS: root, YAWBLE_TEST_RUN_DIR: dir });
  assert.equal(joined.out.trim(), dir);
  assert.equal(readdirSync(root).length, 1);
  run(['end', '--exit', '0'], { YAWBLE_TEST_RUN_DIR: dir });
  const fresh = run(args, { YAWBLE_TEST_RUNS: root, YAWBLE_TEST_RUN_DIR: dir, YAWBLE_TEST_RUN_BY: 'release' });
  const next = fresh.out.trim();
  assert.notEqual(next, dir);
  assert.equal(path.dirname(next), root);
  const meta = JSON.parse(readFileSync(path.join(next, 'run.json'), 'utf8'));
  assert.equal(meta.by, 'release');
  assert.deepEqual(meta.suites, ['core']);
});

test('start prints the folder and run.json carries repo, commit, ref, suites, by', () => {
  const root = newRoot();
  const dir = startIn(root, 'build,core,shell');
  assert.equal(path.dirname(dir), root);
  const meta = JSON.parse(readFileSync(path.join(dir, 'run.json'), 'utf8'));
  assert.deepEqual(
    [meta.repo, meta.commit, meta.ref, meta.by, meta.suites],
    ['desktop', SHA, 'main', 'manual', ['build', 'core', 'shell']],
  );
});

test('start records its caller\'s pid', () => {
  const dir = startIn(newRoot());
  const meta = JSON.parse(readFileSync(path.join(dir, 'run.json'), 'utf8'));
  assert.equal(meta.pid, process.pid);
});

test('start --pid overrides it', () => {
  const root = newRoot();
  const r = run(['start', '--repo', 'desktop', '--suites', 'core', '--commit', SHA, '--ref', 'main', '--pid', '4242'], {
    YAWBLE_TEST_RUNS: root,
  });
  assert.equal(r.code, 0, r.err);
  const meta = JSON.parse(readFileSync(path.join(r.out.trim(), 'run.json'), 'utf8'));
  assert.equal(meta.pid, 4242);
});

test('no run folder: suite only runs the command', () => {
  const script = standIn('env.mjs', "process.stdout.write(String(process.env.YAWBLE_TEST_RUN_SUITE)); process.exitCode = 2;");
  const r = run(['suite', 'core', '--parse', 'mtp', '--', process.execPath, script]);
  assert.equal(r.code, 2);
  assert.equal(r.out, 'core');
  assert.equal(r.err, '');
});

test('suite refuses an unknown --parse value without running the command', () => {
  const marker = path.join(tmp, 'ran.txt');
  const script = standIn('marker.mjs', `import { writeFileSync } from 'node:fs'; writeFileSync(${JSON.stringify(marker)}, 'x');`);
  const r = run(['suite', 'core', '--parse', 'trx', '--', process.execPath, script]);
  assert.equal(r.code, 2);
  assert.match(r.err, /--parse trx/);
  assert.throws(() => readFileSync(marker));
});

test('cmdLine quotes arguments for cmd.exe /d /s /c', () => {
  assert.equal(cmdLine('C:\\p\\npm.cmd', ['test']), '"C:\\p\\npm.cmd test"');
  assert.equal(
    cmdLine('C:\\Program Files\\x.cmd', ['a b', 'say "hi"', '', 'x&y']),
    '""C:\\Program Files\\x.cmd" "a b" "say ""hi""" "" "x&y""',
  );
});
