import test from 'node:test';
import assert from 'node:assert/strict';
import { parseNameStatusZ, main, shellSelection } from '../test-coverage/cli.mjs';

const BASE = 'b'.repeat(40);
const MAP_COMMIT = 'a'.repeat(40);
const map = {
  schema: 1,
  commit: MAP_COMMIT,
  date: '2026-12-18T10:00:00+00:00',
  classes: 650,
  files: { 'core/src/Yawble.Core/Foo/Bar.cs': ['Yawble.Core.Tests.FooTests'] },
  alwaysRun: [],
};

const fakeGit = ({ diff = '', untracked = '', fail = null, revList = '5\n' } = {}) =>
  (args) => {
    if (fail) throw new Error(fail);
    const a = args.join(' ');
    if (a.startsWith('merge-base')) return `${BASE}\n`;
    if (a.startsWith('diff')) return diff;
    if (a.startsWith('ls-files')) return untracked;
    if (a.startsWith('show')) return '2026-12-19T10:00:00+00:00\n';
    if (a.startsWith('rev-list')) {
      if (revList === null) throw new Error('bad object');
      return revList;
    }
    throw new Error(`unexpected git ${a}`);
  };

const deps = (git, mapValue = map) => ({
  git,
  readFile: (p) => {
    if (p === 'core/tests/coverage-map.json') {
      if (mapValue === null) throw new Error('ENOENT');
      return JSON.stringify(mapValue);
    }
    return 'namespace Yawble.Core.Tests;\npublic class FooTests\n{\n  [Fact] public void A() {}\n}\n';
  },
  listFiles: () => ['core/tests/Yawble.Core.Tests/Foo/FooTests.cs'],
  now: () => new Date('2026-12-19T10:00:00Z'),
});

test('parseNameStatusZ reads M, A, D, R100 and C75 records, paths with spaces and non-ASCII', () => {
  const text = [
    'M', 'core/src/a b.cs',
    'A', 'shell/src/caf\u00e9.ts',
    'D', 'old.cs',
    'R100', 'x/old name.cs', 'x/new name.cs',
    'C75', 'src.cs', 'copy.cs',
  ].join('\0') + '\0';
  assert.deepEqual(parseNameStatusZ(text), [
    { status: 'M', path: 'core/src/a b.cs' },
    { status: 'A', path: 'shell/src/caf\u00e9.ts' },
    { status: 'D', path: 'old.cs' },
    { status: 'R', path: 'x/new name.cs', oldPath: 'x/old name.cs' },
    { status: 'A', path: 'copy.cs' },
  ]);
  assert.deepEqual(parseNameStatusZ(''), []);
});

test('untracked files are added as A', () => {
  const git = fakeGit({ diff: 'M\0docs/a.md\0', untracked: 'core/src/Yawble.Core/Foo/Bar.cs\0' });
  const r = main(['select', '--json'], deps(git));
  assert.equal(r.exitCode, 0);
  const out = JSON.parse(r.stdout);
  assert.ok(out.classes.some((c) => c.cls === 'Yawble.Core.Tests.FooTests' && c.why.includes('Bar.cs')));
});

test('--json prints the selection with base, mapCommit and shellFiles', () => {
  const git = fakeGit({ diff: 'M\0shell/src/app.vue\0M\0shell/README.md\0M\0docs/x.md\0' });
  const r = main(['select', '--json'], deps(git));
  assert.equal(r.exitCode, 0);
  const out = JSON.parse(r.stdout);
  assert.equal(out.base, BASE);
  assert.equal(out.mapCommit, MAP_COMMIT);
  assert.equal(out.all, false);
  assert.deepEqual(out.shellFiles, ['src/app.vue']);
  assert.equal(out.shellAll, false);
  assert.deepEqual(out.shellWhy, []);
  assert.equal(out.stale, false);
  for (const k of ['why', 'classes', 'staleText', 'unknown']) assert.ok(k in out);
  const text = main(['select'], deps(git));
  assert.match(text.stdout, /Yawble\.Core\.Tests\.NameLeakTests {2}always run/);
});

test('shellSelection: every module type vitest imports goes to related', () => {
  const ch = ['a.ts', 'b.tsx', 'c.mts', 'd.cts', 'e.js', 'f.jsx', 'g.mjs', 'h.cjs', 'i.vue', 'src/strings.json', 'j.css'].map(
    (p) => ({ status: 'M', path: `shell/src/${p}` }),
  );
  const s = shellSelection(ch);
  assert.equal(s.all, false);
  assert.equal(s.files.length, ch.length);
  assert.ok(s.files.includes('src/src/strings.json'));
});

test('shellSelection: configuration, manifests, removed or renamed files and other file types run the whole shell step', () => {
  for (const p of [
    'shell/package.json',
    'shell/package-lock.json',
    'shell/tsconfig.json',
    'shell/tsconfig.node.json',
    'shell/vite.config.mts',
    'shell/vitest.config.ts',
    'shell/eslint.config.js',
    'shell/src/icon.svg',
  ]) {
    const s = shellSelection([{ status: 'M', path: p }, { status: 'M', path: 'shell/src/a.ts' }]);
    assert.equal(s.all, true, p);
    assert.deepEqual(s.files, [], p);
    assert.equal(s.why.length, 1, p);
    assert.ok(s.why[0].endsWith(p), p);
  }
  assert.deepEqual(shellSelection([{ status: 'D', path: 'shell/src/gone.ts' }]).why, ['shell file removed or renamed: shell/src/gone.ts']);
  const renamed = shellSelection([{ status: 'R', path: 'shell/src/new.ts', oldPath: 'shell/src/old.ts' }]);
  assert.equal(renamed.all, true);
  assert.deepEqual(renamed.why, ['shell file removed or renamed: shell/src/old.ts']);
  // docs only, or no shell change: no shell step
  assert.deepEqual(shellSelection([{ status: 'M', path: 'shell/README.md' }, { status: 'M', path: 'docs/a.md' }]), {
    all: false,
    why: [],
    files: [],
  });
});

test('--json carries shellAll and shellWhy for a shell configuration change', () => {
  const git = fakeGit({ diff: 'M\0shell/vite.config.mts\0M\0shell/src/app.vue\0' });
  const out = JSON.parse(main(['select', '--json'], deps(git)).stdout);
  assert.equal(out.shellAll, true);
  assert.deepEqual(out.shellFiles, []);
  assert.deepEqual(out.shellWhy, ['shell configuration changed: shell/vite.config.mts']);
});

test('--base overrides the merge-base', () => {
  const calls = [];
  const git = (args) => {
    calls.push(args.join(' '));
    return fakeGit()(args);
  };
  main(['select', '--base', 'abc123', '--json'], deps(git));
  assert.ok(!calls.some((c) => c.startsWith('merge-base')));
  assert.ok(calls.some((c) => c.startsWith('diff abc123 ')));
});

test('an unknown map commit counts as stale', () => {
  const r = main(['select', '--json'], deps(fakeGit({ diff: 'M\0docs/x.md\0', revList: null })));
  assert.equal(r.exitCode, 0);
  const out = JSON.parse(r.stdout);
  assert.equal(out.stale, true);
  assert.match(out.staleText, /stale/);
});

test('a missing map runs everything and is not an error', () => {
  const r = main(['select', '--json'], deps(fakeGit({ diff: 'M\0docs/x.md\0' }), null));
  assert.equal(r.exitCode, 0);
  const out = JSON.parse(r.stdout);
  assert.equal(out.all, true);
  assert.equal(out.mapCommit, null);
  assert.equal(out.mapClasses, null);
  assert.equal(out.mapDate, null);
});

test('--json carries the map classes count and date', () => {
  const out = JSON.parse(main(['select', '--json'], deps(fakeGit({ diff: 'M\0docs/x.md\0' }))).stdout);
  assert.equal(out.mapClasses, 650);
  assert.equal(out.mapDate, '2026-12-18T10:00:00+00:00');
});

test("a git failure exits 3 with git's message", () => {
  const r = main(['select'], deps(fakeGit({ fail: 'fatal: not a git repository' })));
  assert.equal(r.exitCode, 3);
  assert.match(r.stdout, /fatal: not a git repository/);
});
