import test from 'node:test';
import assert from 'node:assert/strict';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { readCobertura, buildMap, writeMap } from '../test-coverage/map.mjs';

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
