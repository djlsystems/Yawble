import assert from 'node:assert/strict';
import { test } from 'node:test';
import { classOf, createMtpParser, parseDuration } from '../test-run/parse-lines.mjs';

const feed = (lines) => {
  const p = createMtpParser();
  const out = lines.flatMap((l) => p.push(l));
  return [...out, ...p.flush()];
};

test('passed line with theory arguments', () => {
  const [e, ...rest] = feed([
    'passed Yawble.CodeBrowser.Tests.FileKindsTests.TypesComeFromTheName(name: "a.cs", type: "text") (10ms)',
    '  from C:\\x\\Yawble.CodeBrowser.Tests.dll (net10.0|x64)',
  ]);
  assert.equal(rest.length, 0);
  assert.equal(e.class, 'Yawble.CodeBrowser.Tests.FileKindsTests');
  assert.equal(e.name, 'Yawble.CodeBrowser.Tests.FileKindsTests.TypesComeFromTheName(name: "a.cs", type: "text")');
  assert.equal(e.ms, 10);
  assert.equal(e.outcome, 'passed');
  assert.equal('message' in e, false);
});

test('theory arguments keep their class', () => {
  const name = 'A.B.CTests.M(x: "a.b(c, d)", y: "caf\u00e9.txt")';
  assert.equal(classOf(name), 'A.B.CTests');
  const [e] = feed([`passed ${name} (3ms)`]);
  assert.equal(e.class, 'A.B.CTests');
  assert.equal(e.name, name);
});

test('durations', () => {
  assert.equal(parseDuration('0ms'), 0);
  assert.equal(parseDuration('17ms'), 17);
  assert.equal(parseDuration('1s 234ms'), 1234);
  assert.equal(parseDuration('2m 03s 120ms'), 123120);
  assert.equal(parseDuration('1h 0m 1s 5ms'), 3601005);
});

test('a failure collects up to 20 message lines', () => {
  const p = createMtpParser();
  assert.deepEqual(p.push('failed A.BTests.Boom (5ms)'), []);
  assert.deepEqual(p.push('  from C:\\x.dll (net10.0|x64)'), []);
  for (let i = 1; i <= 25; i++) assert.deepEqual(p.push(`  line ${i}`), []);
  const out = p.push('passed A.BTests.Fine (1ms)');
  assert.equal(out.length, 2);
  assert.equal(out[0].outcome, 'failed');
  assert.equal(out[0].ms, 5);
  const lines = out[0].message.split('\n');
  assert.equal(lines.length, 20);
  assert.equal(lines[0], 'line 1');
  assert.equal(lines[19], 'line 20');
  assert.equal(out[1].outcome, 'passed');
});

test('a failure is emitted by flush, with CRLF stripped', () => {
  const p = createMtpParser();
  p.push('failed A.BTests.Boom (5ms)\r');
  p.push('  Expected: 1\r');
  const out = p.flush();
  assert.equal(out.length, 1);
  assert.equal(out[0].message, 'Expected: 1');
  assert.deepEqual(p.flush(), []);
});

test('message lines are not results', () => {
  const out = feed([
    'failed A.BTests.Boom (5ms)',
    '  from C:\\x.dll (net10.0|x64)',
    '   passed Fake.Thing (1ms)',
    '  Expected: 1',
  ]);
  assert.equal(out.length, 1);
  assert.equal(out[0].name, 'A.BTests.Boom');
  assert.match(out[0].message, /passed Fake\.Thing \(1ms\)/);
});

test('skipped lines have no duration and their reason is not a message', () => {
  const out = feed([
    'skipped A.BTests.Later',
    '  not today',
    '  from C:\\x.dll (net10.0|x64)',
    'passed A.BTests.Fine (0ms)',
  ]);
  assert.equal(out.length, 2);
  assert.equal(out[0].outcome, 'skipped');
  assert.equal(out[0].ms, 0);
  assert.equal('message' in out[0], false);
  assert.equal(out[1].name, 'A.BTests.Fine');
});

test('from lines and other output are ignored', () => {
  const out = feed([
    'Running tests from C:\\x.dll (net10.0|x64)',
    '  from C:\\x.dll (net10.0|x64)',
    '',
    'C:\\x.dll (net10.0|x64) failed with 1 error(s) (605ms)',
    'Test run summary: Failed!',
    '  total: 3',
    '  failed: 1',
  ]);
  assert.deepEqual(out, []);
});

// Raw output of xUnit v3 theories whose arguments hold U+2028, U+2029 and U+0085 (checked with dotnet test
// --output detailed --no-ansi --no-progress): the separator splits the physical line. Line splitters such as
// readline cut at U+2028/U+2029, so the name arrives in two pieces.
test('a name split by a raw line separator is joined into one result', () => {
  const out = feed([
    'passed Sample.Tests.ThTests.T(name: "a',
    '") (0ms)',
    '  from C:\\x.dll (net10.0|x64)',
    'passed Sample.Tests.ThTests.T(name: "',
    'notes") (3ms)',
    '  from C:\\x.dll (net10.0|x64)',
    'passed Sample.Tests.ThTests.T(name: "x',
    '  y',
    '") (1s 2ms)',
    'passed A.BTests.After (1ms)',
  ]);
  assert.equal(out.length, 4);
  assert.equal(out[0].name, 'Sample.Tests.ThTests.T(name: "a\n")');
  assert.equal(out[0].class, 'Sample.Tests.ThTests');
  assert.equal(out[0].ms, 0);
  assert.equal(out[1].name, 'Sample.Tests.ThTests.T(name: "\nnotes")');
  assert.equal(out[1].ms, 3);
  assert.equal(out[2].name, 'Sample.Tests.ThTests.T(name: "x\n  y\n")');
  assert.equal(out[2].ms, 1002);
  assert.equal(out[3].name, 'A.BTests.After');
});

test('a split failed line still collects its message', () => {
  const out = feed(['failed A.BTests.T(name: "a', '") (4ms)', '  from C:\\x.dll (net10.0|x64)', '  Expected: 1']);
  assert.equal(out.length, 1);
  assert.equal(out[0].outcome, 'failed');
  assert.equal(out[0].message, 'Expected: 1');
});

test('a join that never closes gives up and does not swallow later results', () => {
  const out = feed([
    'passed A.BTests.T(name: "never closed',
    'a', 'b',
    'passed A.BTests.Next (2ms)',
    'passed A.BTests.Last (3ms)',
  ]);
  assert.deepEqual(out.map((e) => e.name), ['A.BTests.T(name: "never closed', 'A.BTests.Next', 'A.BTests.Last']);
  const long = feed(['passed A.BTests.T(name: "x', '1', '2', '3', '4', '5', 'passed A.BTests.Z (1ms)']);
  assert.deepEqual(long.map((e) => e.name), ['A.BTests.T(name: "x', 'A.BTests.Z']);
});

test('parentheses inside quotes and escaped quotes do not unbalance a line', () => {
  const [e] = feed(['passed A.BTests.T(s: "a(b\\"c)") (2ms)']);
  assert.equal(e.name, 'A.BTests.T(s: "a(b\\"c)")');
  assert.equal(e.ms, 2);
});
