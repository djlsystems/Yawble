import assert from 'node:assert/strict';
import { test } from 'node:test';
import { classOf, createMtpParser, createVstestParser, parseDuration, parseVstestDuration } from '../test-run/parse-lines.mjs';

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

// The VSTest parser: the lines `dotnet test --logger "console;verbosity=normal"` prints for xUnit v2 tests.
const feedVs = (lines) => {
  const p = createVstestParser();
  const out = lines.flatMap((l) => p.push(l));
  return [...out, ...p.flush()];
};

test('passed lines with theory arguments, [< 1 ms] and [11 ms]', () => {
  const out = feedVs([
    '  Passed Sample.Server.Tests.LineTests.ALineIsRead(line: "  an indented line", flagged: True) [11 ms]',
    '  Passed Sample.Server.Tests.LineTests.ALineIsRead(line: "a plain sentence", flagged: False) [< 1 ms]',
    '  Passed Sample.Server.Tests.LineTests.ALineIsRead(line: "a long argument, cut by the logger after fifty cha"\u00b7\u00b7\u00b7, flagged: False) [< 1 ms]',
  ]);
  assert.equal(out.length, 3);
  assert.ok(out.every((e) => e.class === 'Sample.Server.Tests.LineTests' && e.outcome === 'passed'));
  assert.equal(out[0].name, 'Sample.Server.Tests.LineTests.ALineIsRead(line: "  an indented line", flagged: True)');
  assert.deepEqual(out.map((e) => e.ms), [11, 0, 0]);
  assert.ok(out[2].name.endsWith('after fifty cha"\u00b7\u00b7\u00b7, flagged: False)'));
  assert.ok(out.every((e) => !('message' in e)));
});

test('a theory argument holding dots and parentheses keeps the class; a nested class keeps its +', () => {
  const [a, b] = feedVs([
    '  Passed Probe.Tests.ProbeTests.Theory(name: "a.b(c, d)", n: 1) [< 1 ms]',
    '  Passed Probe.Tests.Probe2Tests+Nested.Inner [1 ms]',
  ]);
  assert.equal(a.class, 'Probe.Tests.ProbeTests');
  assert.equal(b.class, 'Probe.Tests.Probe2Tests+Nested');
});

test('durations: [< 1 ms], [67 ms], [1 s], [2 m 3 s], [1 h 2 m]', () => {
  assert.equal(parseVstestDuration('< 1 ms'), 0);
  assert.equal(parseVstestDuration('67 ms'), 67);
  assert.equal(parseVstestDuration('1 s'), 1000);
  assert.equal(parseVstestDuration('2 m 3 s'), 123000);
  assert.equal(parseVstestDuration('1 h 2 m'), 3720000);
  const out = feedVs(['  Passed A.BTests.Slow [2 m 3 s]', '  Skipped A.BTests.Later [1 ms]']);
  assert.deepEqual(out.map((e) => [e.name, e.ms, e.outcome]), [['A.BTests.Slow', 123000, 'passed'], ['A.BTests.Later', 1, 'skipped']]);
});

// The shape of a failure, as printed (multi-line message lines after the first start at column 0).
const FAILED_EQUAL = [
  '  Failed Probe.Tests.ProbeTests.FailsEqual [67 ms]\r',
  '  Error Message:\r',
  '   Assert.Equal() Failure: Values differ\r',
  'Expected: 1\r',
  'Actual:   2\r',
  '  Stack Trace:\r',
  '     at Probe.Tests.ProbeTests.FailsEqual() in C:\\p\\ProbeTests.cs:line 15\r',
  '   at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)\r',
];

test('a failure carries its error message and stack trace; the next result ends it', () => {
  const p = createVstestParser();
  for (const line of FAILED_EQUAL) assert.deepEqual(p.push(line), []);
  const out = p.push('  Passed Probe.Tests.ProbeTests.Passes [< 1 ms]\r');
  assert.equal(out.length, 2);
  const [failed, passed] = out;
  assert.equal(failed.outcome, 'failed');
  assert.equal(failed.name, 'Probe.Tests.ProbeTests.FailsEqual');
  assert.equal(failed.class, 'Probe.Tests.ProbeTests');
  assert.equal(failed.ms, 67);
  assert.equal(
    failed.message,
    [
      'Error Message:',
      ' Assert.Equal() Failure: Values differ',
      'Expected: 1',
      'Actual:   2',
      'Stack Trace:',
      '   at Probe.Tests.ProbeTests.FailsEqual() in C:\\p\\ProbeTests.cs:line 15',
      ' at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)',
    ].join('\n'),
  );
  assert.equal(passed.name, 'Probe.Tests.ProbeTests.Passes');
  assert.deepEqual(p.flush(), []);
});

test('a failure at the end is emitted by flush, by the blank line after its stack trace, or by the run summary', () => {
  assert.deepEqual(feedVs(FAILED_EQUAL).map((e) => e.outcome), ['failed']);

  const p = createVstestParser();
  for (const line of FAILED_EQUAL) p.push(line);
  const atBlank = p.push('');
  assert.equal(atBlank.length, 1);
  assert.ok(atBlank[0].message.endsWith('invokeAttr)'));
  for (const line of ['Results File: C:\\p\\x.trx', 'Test Run Failed.', 'Total tests: 8', '     Passed: 4', '     Failed: 3',
    '    Skipped: 1', ' Total time: 2.1 Seconds']) {
    assert.deepEqual(p.push(line), []);
  }
  assert.deepEqual(p.flush(), []);

  const q = createVstestParser();
  for (const line of ['  Failed A.BTests.NoStack [1 ms]', '  Error Message:', '   boom', '']) assert.deepEqual(q.push(line), []);
  const atSummary = q.push('Test Run Failed.');
  assert.equal(atSummary.length, 1);
  assert.equal(atSummary[0].message, 'Error Message:\n boom');
  assert.deepEqual(q.flush(), []);
});

test('a message keeps at most 20 lines', () => {
  const lines = ['  Failed A.BTests.Long [5 ms]', '  Error Message:', '   first'];
  for (let i = 2; i <= 30; i++) lines.push(`line ${i}`);
  const [e] = feedVs(lines);
  const message = e.message.split('\n');
  assert.equal(message.length, 20);
  assert.equal(message[0], 'Error Message:');
  assert.equal(message[1], ' first');
});

test('message lines are not results: a message or output line shaped like a result stays in the message', () => {
  const out = feedVs([
    '  Failed Probe.Tests.ProbeTests.FailsWithOutput [1 ms]',
    '  Error Message:',
    '   System.InvalidOperationException : line one',
    'line two',
    '  Failed Fake.Other [2 ms]',
    '  Stack Trace:',
    '     at Probe.Tests.ProbeTests.FailsWithOutput() in C:\\p\\ProbeTests.cs:line 17',
    '  Standard Output Messages:',
    '   Passed Fake.Thing [1 ms]',
    'two',
    '  Passed Fake.Third [1 ms]',
    '',
    '',
    '  Passed Probe.Tests.ProbeTests.Slow [1 s]',
  ]);
  assert.deepEqual(out.map((e) => e.name), ['Probe.Tests.ProbeTests.FailsWithOutput', 'Probe.Tests.ProbeTests.Slow']);
  assert.match(out[0].message, /\nline two\nFailed Fake\.Other \[2 ms\]\n/);
  assert.match(out[0].message, /Passed Fake\.Third/);
  assert.ok(!out[0].message.endsWith('\n'));
});

test('a failure with a message and no stack trace ends at the blank line before the next result', () => {
  const out = feedVs([
    '  Failed Probe.Tests.Probe2Tests.FailsNoStack [1 ms]',
    '  Error Message:',
    '   Probe.Tests.NoStackException : no stack here',
    '',
    'after blank',
    '',
    '  Passed Probe.Tests.Probe2Tests.PassesWithOutput [< 1 ms]',
    '  Passed Probe.Tests.Probe2Tests.ZAfter [< 1 ms]',
  ]);
  assert.deepEqual(out.map((e) => [e.name, e.outcome]), [
    ['Probe.Tests.Probe2Tests.FailsNoStack', 'failed'],
    ['Probe.Tests.Probe2Tests.PassesWithOutput', 'passed'],
    ['Probe.Tests.Probe2Tests.ZAfter', 'passed'],
  ]);
  assert.equal(out[0].message, 'Error Message:\n Probe.Tests.NoStackException : no stack here\n\nafter blank');
});

test('a failure with neither message nor stack trace is followed directly by the next result', () => {
  const out = feedVs(['  Failed A.BTests.Bare [3 ms]', '  Passed A.BTests.Fine [1 ms]']);
  assert.deepEqual(out.map((e) => [e.name, e.outcome, e.message ?? null]), [
    ['A.BTests.Bare', 'failed', ''],
    ['A.BTests.Fine', 'passed', null],
  ]);
});

test('xUnit diagnostic lines and their continuation lines are not results', () => {
  const out = feedVs([
    'Test run for C:\\p\\bin\\Debug\\net10.0\\Probe.Tests.dll (.NETCoreApp,Version=v10.0)',
    'A total of 1 test files matched the specified pattern.',
    '[xUnit.net 00:00:00.00] xUnit.net VSTest Adapter v3.1.5+1b188a7b0a (64-bit .NET 10.0.16)',
    '[xUnit.net 00:00:00.26]       System.InvalidOperationException : line one',
    'line two',
    '  Failed Fake.Other [2 ms]',
    '[xUnit.net 00:00:00.26]       Stack Trace:',
    '[xUnit.net 00:00:00.26]       Output:',
    '[xUnit.net 00:00:00.26]           Passed Fake.Thing [1 ms]',
    '  Passed Probe.Tests.ProbeTests.Slow [1 s]',
  ]);
  assert.deepEqual(out.map((e) => e.name), ['Probe.Tests.ProbeTests.Slow']);
});

// From a real run with --blame-hang: the blame collector's line comes right after xUnit's "Finished:" line, and the
// rest of the results follow it.
test('results after xUnit\'s own status lines and the blame collector\'s line are read', () => {
  const out = feedVs([
    '  Passed Sample.Server.Tests.LineTests.A [< 1 ms]\r',
    '[xUnit.net 00:00:01.12]   Finished:    Sample.Server.Tests\r',
    "Data collector 'Blame' message: All tests finished running, Sequence file will not be generated.\r",
    '  Passed Sample.Server.Tests.LineTests.B [< 1 ms]\r',
    '  Passed Sample.Server.Tests.LineTests.C [19 ms]\r',
  ]);
  assert.deepEqual(out.map((e) => e.name.slice(-1)), ['A', 'B', 'C']);
});

test('a result line right after dotnet\'s own lines is read', () => {
  const out = feedVs([
    'Test run for C:\\p\\Probe.Tests.dll (.NETCoreApp,Version=v10.0)',
    'A total of 1 test files matched the specified pattern.',
    '  Passed A.BTests.First [1 ms]',
  ]);
  assert.deepEqual(out.map((e) => e.name), ['A.BTests.First']);
});

test('other lines are ignored: build output, the summary, result-like lines with another indent', () => {
  const out = feedVs([
    '  Determining projects to restore...',
    '  Sample.Server -> C:\\p\\server\\bin\\Debug\\net10.0\\Sample.Server.dll',
    '   Passed Fake.Indented [1 ms]',
    'Passed Fake.Flush [1 ms]',
    '  Passed Fake.NoDuration',
    '  passed Fake.Lower [1 ms]',
    'Test Run Successful.',
    'Total tests: 2',
    '     Passed: 2',
    ' Total time: 0.4970 Seconds',
    'Passed!  - Failed:     0, Passed:     2, Skipped:     0, Total:     2, Duration: 1 s - A.dll (net10.0)',
  ]);
  assert.deepEqual(out, []);
});

// xUnit prints U+2028, U+2029 and U+0085 raw inside theory arguments; a regex "." would not match the first two.
test('theory arguments with raw U+2028, U+2029 and U+0085 keep the original characters', () => {
  for (const sep of ['\u2028', '\u2029', '\u0085']) {
    for (const arg of [`notes${sep}`, `${sep}notes`, `a${sep}b`]) {
      const name = `Sample.Tests.ThTests.T(name: "${arg}")`;
      const out = feedVs([`  Passed ${name} [3 ms]`]);
      assert.equal(out.length, 1);
      assert.equal(out[0].name, name);
      assert.equal(out[0].class, 'Sample.Tests.ThTests');
      assert.equal(out[0].ms, 3);
    }
  }
  const [failed] = feedVs([`  Failed A.BTests.T(name: "a\u2028") [4 ms]\r`, '  Error Message:', '   Expected: 1']);
  assert.equal(failed.name, 'A.BTests.T(name: "a\u2028")');
  assert.equal(failed.message, 'Error Message:\n Expected: 1');
});

// A failure whose output (or message) ends with a blank line is over: what follows, xUnit's lines or other text,
// does not hold back the results after it.
const FAILED_WITH_OUTPUT = [
  '  Failed N.C.A [1 ms]',
  '  Error Message:',
  '   boom',
  '  Stack Trace:',
  '     at N.C.A()',
  '  Standard Output Messages:',
  '   some output',
  '',
];

test('after a failure ending in a blank line, xUnit detail lines of the next failure do not hide results', () => {
  const out = feedVs([
    ...FAILED_WITH_OUTPUT,
    '[xUnit.net 00:00:01.00]       Assert.Equal() Failure',
    '[xUnit.net 00:00:01.00]       Stack Trace:',
    '[xUnit.net 00:00:01.00]         at N.C.D()',
    '  Passed N.C.B [1 ms]',
    '  Failed N.C.D [2 ms]',
    '  Error Message:',
    '   bad',
    '  Stack Trace:',
    '     at N.C.D()',
    '  Passed N.C.E [1 ms]',
  ]);
  assert.deepEqual(out.map((e) => `${e.outcome} ${e.name}`), ['failed N.C.A', 'passed N.C.B', 'failed N.C.D', 'passed N.C.E']);
  assert.equal(out[0].message, 'Error Message:\n boom\nStack Trace:\n   at N.C.A()\nStandard Output Messages:\n some output');
});

test('after a failure ending in a blank line, xUnit\'s Finished line and the blame collector\'s line do not hide results', () => {
  const out = feedVs([
    ...FAILED_WITH_OUTPUT,
    '[xUnit.net 00:00:01.12]   Finished:    N',
    "Data collector 'Blame' message: All tests finished running, Sequence file will not be generated.",
    '  Passed N.C.B [1 ms]',
    '  Passed N.C.C [1 ms]',
  ]);
  assert.deepEqual(out.map((e) => `${e.outcome} ${e.name}`), ['failed N.C.A', 'passed N.C.B', 'passed N.C.C']);
  assert.ok(!out[0].message.includes('Data collector'));
});

test('after a message ending in a blank line, other text then a result: the result is read', () => {
  const out = feedVs([
    '  Failed N.C.A [1 ms]',
    '  Error Message:',
    '   no stack here',
    '',
    "Data collector 'Blame' message: All tests finished running, Sequence file will not be generated.",
    '  Passed N.C.B [1 ms]',
  ]);
  assert.deepEqual(out.map((e) => `${e.outcome} ${e.name}`), ['failed N.C.A', 'passed N.C.B']);
});
