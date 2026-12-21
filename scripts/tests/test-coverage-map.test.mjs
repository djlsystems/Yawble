import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { readCobertura, buildMap, writeMap, mapDue } from '../test-coverage/map.mjs';
import { main as cliMain } from '../test-coverage/cli.mjs';

const xml = (sources, classes) =>
  `<?xml version="1.0"?><coverage><sources>${sources.map((s) => `<source>${s}</source>`).join('')}</sources>` +
  `<packages><package name="p"><classes>${classes}</classes></package></packages></coverage>`;
const cls = (filename, lines) =>
  `<class name="c" filename="${filename}"><methods/><lines>` +
  lines.map(([n, h]) => `<line number="${n}" hits="${h}" branch="False"/>`).join('') +
  `</lines></class>`;

test('readCobertura keeps only covered lines inside the repo', () => {
  const text = xml(
    ['C:\\r\\core\\src'],
    cls('Yawble.Core\\Email\\MailSender.cs', [[10, 3], [11, 0], [12, 1]]) + cls('C:\\other\\X.cs', [[1, 1]]),
  );
  const got = readCobertura(text, 'C:\\r');
  assert.deepEqual(got, new Map([['core/src/Yawble.Core/Email/MailSender.cs', new Set([10, 12])]]));
});

test('readCobertura merges two class entries for one file', () => {
  const text = xml(
    ['C:\\r\\core\\src'],
    cls('A\\P.cs', [[1, 1], [2, 1]]) + cls('A\\P.cs', [[2, 1], [3, 1]]),
  );
  const got = readCobertura(text, 'C:\\r');
  assert.deepEqual(got, new Map([['core/src/A/P.cs', new Set([1, 2, 3])]]));
});

test('buildMap inverts per-class files into files -> sorted classes', () => {
  const { map, lines } = buildMap({
    commit: 'abc',
    date: '2026-12-19',
    perClass: [
      { cls: 'T.B', files: new Map([['x.cs', new Set([5, 2])], ['b.cs', new Set([1])]]) },
      { cls: 'T.A', files: new Map([['x.cs', new Set([3])], ['a.cs', new Set([9, 4])]]) },
    ],
  });
  assert.deepEqual(map, {
    schema: 1,
    commit: 'abc',
    date: '2026-12-19',
    classes: 2,
    files: { 'x.cs': ['T.A', 'T.B'], 'b.cs': ['T.B'], 'a.cs': ['T.A'] },
    alwaysRun: [],
  });
  assert.deepEqual(lines, {
    'T.B': { 'x.cs': [2, 5], 'b.cs': [1] },
    'T.A': { 'x.cs': [3], 'a.cs': [4, 9] },
  });
});

test('buildMap puts a class that failed alone into alwaysRun with its reason and no files', () => {
  const { map, lines } = buildMap({
    commit: 'abc',
    date: 'd',
    perClass: [
      { cls: 'T.Ok', files: new Map([['a.cs', new Set([1])]]) },
      { cls: 'T.Bad', files: null, error: 'timed out' },
    ],
  });
  assert.deepEqual(map.alwaysRun, [{ class: 'T.Bad', reason: 'timed out' }]);
  assert.equal(map.classes, 2);
  assert.deepEqual(map.files, { 'a.cs': ['T.Ok'] });
  assert.equal('T.Bad' in lines, false);
});

test('writeMap output is stable', () => {
  const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'covmap-'));
  try {
    const a = { schema: 1, files: { 'b.cs': ['X'], 'a.cs': ['Y'] }, commit: 'c' };
    const b = { commit: 'c', files: { 'a.cs': ['Y'], 'b.cs': ['X'] }, schema: 1 };
    const pa = path.join(dir, 'a.json');
    const pb = path.join(dir, 'b.json');
    writeMap(a, pa);
    writeMap(b, pb);
    const ta = fs.readFileSync(pa);
    assert.deepEqual(ta, fs.readFileSync(pb));
    const text = ta.toString('utf8');
    assert.ok(text.endsWith('}\n'));
    assert.ok(text.indexOf('"commit"') < text.indexOf('"files"'));
    assert.ok(text.includes('\n  "commit"'));
  } finally {
    fs.rmSync(dir, { recursive: true, force: true });
  }
});

import { runAll, dirtyRefusal } from '../test-coverage/build-map.mjs';

test('runAll runs at most n at once and records failures and timeouts as alwaysRun', async () => {
  let active = 0;
  let peak = 0;
  const files = new Map([['core/src/A.cs', new Set([1])]]);
  const run = async (cls) => {
    active++;
    peak = Math.max(peak, active);
    await new Promise((r) => setTimeout(r, 5));
    active--;
    if (cls === 'T.Bad') return { code: 1, timedOut: false, files: null };
    if (cls === 'T.Slow') return { code: null, timedOut: true, files: null };
    return { code: 0, timedOut: false, files };
  };
  const classes = ['T.A', 'T.Bad', 'T.B', 'T.Slow', 'T.C', 'T.D', 'T.E'];
  const got = await runAll(classes, 3, run);
  assert.equal(peak, 3);
  assert.deepEqual(got.map((g) => g.cls), classes);
  assert.equal(got[0].files, files);
  assert.deepEqual(got[1], { cls: 'T.Bad', files: null, error: 'failed alone: exit 1' });
  assert.deepEqual(got[3], { cls: 'T.Slow', files: null, error: 'timed out alone' });
  const { map } = buildMap({ commit: 'c', date: 'd', perClass: got });
  assert.deepEqual(map.alwaysRun.map((a) => [a.class, a.reason]), [['T.Bad', 'failed alone: exit 1'], ['T.Slow', 'timed out alone']]);
});

test('coveredOnly drops files with no covered line and generated obj files', async () => {
  const { coveredOnly } = await import('../test-coverage/build-map.mjs');
  const got = coveredOnly(new Map([['a.cs', new Set([1])], ['b.cs', new Set()], ['x/obj/Debug/g.cs', new Set([2])]]));
  assert.deepEqual([...got.keys()], ['a.cs']);
});

test('runAll puts a class with no Cobertura file or no covered source file in alwaysRun with a reason', async () => {
  const ok = new Map([['core/src/A.cs', new Set([1])]]);
  const run = async (cls) => {
    if (cls === 'T.NoFile') return { code: 0, timedOut: false, files: null, reason: 'no coverage output' };
    if (cls === 'T.Empty') return { code: 0, timedOut: false, files: new Map() };
    return { code: 0, timedOut: false, files: ok };
  };
  const got = await runAll(['T.NoFile', 'T.Empty', 'T.Ok'], 2, run);
  assert.deepEqual(got[0], { cls: 'T.NoFile', files: null, error: 'no coverage output' });
  assert.deepEqual(got[1], { cls: 'T.Empty', files: null, error: 'no covered source files' });
  const { map } = buildMap({ commit: 'c', date: 'd', perClass: got });
  assert.deepEqual(map.alwaysRun.map((x) => [x.class, x.reason]), [['T.NoFile', 'no coverage output'], ['T.Empty', 'no covered source files']]);
});

test('dirtyRefusal refuses uncommitted tracked changes, except to the map itself', () => {
  assert.equal(dirtyRefusal(''), null);
  assert.equal(dirtyRefusal(' M core/tests/coverage-map.json\n'), null);
  const msg = dirtyRefusal(' M core/src/Yawble.Core/A.cs\nM  scripts/b.mjs\n M core/tests/coverage-map.json\n');
  assert.match(msg, /^the working tree has uncommitted changes \(core\/src\/Yawble\.Core\/A\.cs, scripts\/b\.mjs\)/);
  assert.match(msg, /--force \(test-coverage-map\.ps1 -Force\)\.$/);
  const many = Array.from({ length: 7 }, (_, i) => ` M f${i}.cs`).join('\r\n');
  assert.match(dirtyRefusal(many), /\(f0\.cs, f1\.cs, f2\.cs, f3\.cs, f4\.cs, and 2 more\)/);
});

// Map writing from a Cobertura file is covered above: readCobertura (two tests), buildMap and writeMap.

const NOW = '2026-12-20T12:00:00.000Z';
const ago = (days, extraHours = 0) => new Date(Date.parse(NOW) - (days * 24 + extraHours) * 3600 * 1000).toISOString();
const due = (days, commits, map = {}) => mapDue({ map: { commit: 'abc12345def', date: ago(days), ...map }, commitsBehind: commits, now: NOW });

test('mapDue by age: 13 days is not due, 14 and 15 are', () => {
  assert.equal(due(13, 0).due, false);
  assert.equal(due(13, 0, { date: ago(13, 23) }).due, false);
  assert.equal(due(14, 0).due, true);
  assert.equal(due(15, 0).due, true);
  assert.equal(due(14, 0).reason, '14 days or more');
});

test('mapDue by commits: 99 is not due, 100 and 101 are', () => {
  assert.equal(due(1, 99).due, false);
  assert.equal(due(1, 100).due, true);
  assert.equal(due(1, 101).due, true);
  assert.equal(due(1, 100).reason, '100 commits or more');
});

test('mapDue text names the commit, the age and the commits behind', () => {
  assert.equal(due(3, 7).text, 'built on abc12345, 3 days old, 7 commits behind');
  assert.equal(due(1, 1).text, 'built on abc12345, 1 day old, 1 commit behind');
});

test('mapDue: a map with no commit field, a commit git does not know, or no usable date is due', () => {
  const noCommit = mapDue({ map: { date: ago(1) }, commitsBehind: 5, now: NOW });
  assert.equal(noCommit.due, true);
  assert.equal(noCommit.reason, 'map commit unknown');
  assert.equal(due(1, null).due, true);
  assert.equal(due(1, null).reason, 'map commit unknown');
  assert.equal(due(1, NaN).due, true);
  assert.equal(due(1, 0, { date: 'soon' }).reason, 'map date unknown');
  assert.equal(mapDue({ map: null, commitsBehind: null, now: NOW }).due, true);
});

test('cli due verb: reads the map and counts commits from its commit to HEAD', () => {
  const run = (map, behind) => {
    const gitCalls = [];
    const r = cliMain(['due'], {
      git: (args) => {
        gitCalls.push(args.join(' '));
        if (behind === 'unknown') throw new Error('bad revision');
        return `${behind}\n`;
      },
      readFile: () => {
        if (map === null) throw new Error('ENOENT');
        return JSON.stringify(map);
      },
      listFiles: () => [],
      now: () => new Date(NOW),
    });
    return { out: JSON.parse(r.stdout), exitCode: r.exitCode, gitCalls };
  };
  const ok = run({ commit: 'abc12345def', date: ago(2) }, 99);
  assert.equal(ok.exitCode, 0);
  assert.equal(ok.out.due, false);
  assert.deepEqual(ok.gitCalls, ['rev-list --count abc12345def..HEAD']);
  assert.equal(run({ commit: 'abc12345def', date: ago(2) }, 100).out.due, true);
  assert.equal(run({ commit: 'abc12345def', date: ago(2) }, 'unknown').out.reason, 'map commit unknown');
  const noCommit = run({ date: ago(2) }, 5);
  assert.equal(noCommit.out.reason, 'map commit unknown');
  assert.deepEqual(noCommit.gitCalls, []);
  assert.equal(run(null, 0).out.reason, 'no map');
});
