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

// xUnit prints U+2028, U+2029 and U+0085 raw inside theory arguments (checked with dotnet test
// --output detailed --no-ansi --no-progress). The recorder splits on "\n" only, so such a line arrives whole;
// a regex "." would not match U+2028/U+2029 and drop it.
test('theory arguments with raw U+2028, U+2029 and U+0085 keep the original characters', () => {
  for (const sep of ['\u2028', '\u2029', '\u0085']) {
    for (const arg of [`notes${sep}`, `${sep}notes`, `a${sep}b`]) {
      const name = `Sample.Tests.ThTests.T(name: "${arg}")`;
      const out = feed([`passed ${name} (3ms)`, '  from C:\\x.dll (net10.0|x64)']);
      assert.equal(out.length, 1);
      assert.equal(out[0].name, name);
      assert.equal(out[0].class, 'Sample.Tests.ThTests');
      assert.equal(out[0].ms, 3);
    }
  }
});

test('a failed line with a raw U+2028 in its name still collects its message', () => {
  const out = feed(['failed A.BTests.T(name: "a\u2028") (4ms)\r', '  from C:\\x.dll (net10.0|x64)', '  Expected: 1']);
  assert.equal(out.length, 1);
  assert.equal(out[0].name, 'A.BTests.T(name: "a\u2028")');
  assert.equal(out[0].message, 'Expected: 1');
});
