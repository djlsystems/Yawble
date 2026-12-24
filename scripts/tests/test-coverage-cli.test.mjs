import test from 'node:test';
import assert from 'node:assert/strict';
import { parseNameStatusZ, main, shellSelection, e2eSelection } from '../test-coverage/cli.mjs';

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

// refs: the refs rev-parse resolves (origin/main by default); fetchFail: what `git fetch` throws.
const fakeGit = ({ diff = '', untracked = '', fail = null, revList = '5\n', atBase = {}, refs = ['origin/main'], fetchFail = null } = {}) =>
  (args) => {
    if (fail) throw Object.assign(new Error(fail), { stderr: fail });
    const a = args.join(' ');
    if (a.startsWith('rev-parse --verify --quiet ')) {
      const ref = args[3].replace(/\^\{commit\}$/, '');
      if (!refs.includes(ref)) throw Object.assign(new Error('exit 1'), { stderr: '' });
      return `${'c'.repeat(40)}\n`;
    }
    if (a.startsWith('fetch')) {
      if (fetchFail) throw Object.assign(new Error('fetch failed'), { stderr: fetchFail });
      return '';
    }
    const at = /^show (\w+):(.+)$/.exec(a);
    if (at) {
      if (!(at[2] in atBase)) throw new Error(`fatal: path ${at[2]} does not exist`);
      return atBase[at[2]];
    }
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

const recording = (opts) => {
  const calls = [];
  const inner = fakeGit(opts);
  const git = (args) => {
    calls.push(args.join(' '));
    return inner(args);
  };
  return { git, calls };
};

test('--base overrides the merge-base', () => {
  const { git, calls } = recording();
  const out = JSON.parse(main(['select', '--base', 'abc123', '--json'], deps(git)).stdout);
  assert.ok(!calls.some((c) => c.startsWith('merge-base') || c.startsWith('rev-parse') || c.startsWith('fetch')));
  assert.ok(calls.some((c) => c.startsWith('diff abc123 ')));
  assert.equal(out.base, 'abc123');
  assert.equal(out.baseFrom, '--base');
});

test('base: origin/main first, when it resolves', () => {
  const { git, calls } = recording({ refs: ['origin/main', 'main'] });
  const out = JSON.parse(main(['select', '--json'], { ...deps(git), env: { YAWBLE_TEAM_BUNDLE: 'C:\\b\\team.bundle' } }).stdout);
  assert.equal(out.base, BASE);
  assert.equal(out.baseFrom, 'origin/main');
  assert.ok(calls.includes('merge-base HEAD origin/main'));
  assert.ok(!calls.some((c) => c.startsWith('fetch')));
});

test('base: a local main when there is no origin/main', () => {
  const { git, calls } = recording({ refs: ['main'] });
  const out = JSON.parse(main(['select', '--json'], { ...deps(git), env: { YAWBLE_TEAM_BUNDLE: 'C:\\b\\team.bundle' } }).stdout);
  assert.equal(out.baseFrom, 'main');
  assert.ok(calls.includes('merge-base HEAD main'));
  assert.ok(!calls.some((c) => c.startsWith('fetch')));
});

test("base: a member's clone (neither origin/main nor main) fetches the bundle's main", () => {
  const { git, calls } = recording({ refs: [] });
  const out = JSON.parse(main(['select', '--json'], { ...deps(git), env: { YAWBLE_TEAM_BUNDLE: 'C:\\b\\team.bundle' } }).stdout);
  assert.equal(out.base, BASE);
  assert.equal(out.baseFrom, 'bundle main');
  assert.ok(calls.includes('fetch --quiet --no-tags C:\\b\\team.bundle refs/heads/main'));
  assert.ok(calls.includes('merge-base HEAD FETCH_HEAD'));
});

test('base: nothing to go by exits 2 and asks for -Base', () => {
  const r = main(['select', '--json'], { ...deps(fakeGit({ refs: [] })), env: {} });
  assert.equal(r.exitCode, 2);
  assert.equal(r.stdout, 'no origin/main or main here: pass -Base <sha> (the base commit your card names)\n');
  const failed = main(['select'], { ...deps(fakeGit({ refs: [], fetchFail: 'fatal: not a bundle' })), env: { YAWBLE_TEAM_BUNDLE: 'C:\\b\\x' } });
  assert.equal(failed.exitCode, 2);
  assert.match(failed.stdout, /^no origin\/main or main here: pass -Base <sha> .*the bundle's main could not be fetched: fatal: not a bundle/);
});

test('the base line: sha8, where it came from, commits since it and changed files (untracked included)', () => {
  const git = fakeGit({ diff: 'M\0docs/a.md\0M\0docs/b.md\0', untracked: 'docs/c.md\0', revList: '12\n' });
  const out = JSON.parse(main(['select', '--json'], deps(git)).stdout);
  assert.equal(out.baseCommits, 12);
  assert.equal(out.changedFiles, 3);
  assert.equal(out.baseLine, 'base bbbbbbbb (origin/main): 12 commits, 3 changed files');
  assert.equal(main(['select'], deps(git)).stdout.split('\n')[0], out.baseLine);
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

test('the map age and commit are printed and reported (age counted to now)', () => {
  const git = fakeGit({ diff: 'M\0docs/x.md\0' });
  const text = main(['select'], deps(git)).stdout;
  assert.match(text, /^coverage map: built on aaaaaaaa, 2026-12-18 \(1 day old\)$/m);
  const out = JSON.parse(main(['select', '--json'], deps(git)).stdout);
  assert.equal(out.mapLine, 'coverage map: built on aaaaaaaa, 2026-12-18 (1 day old)');
  assert.equal(out.mapAgeDays, 1);
  assert.deepEqual(out.unmappedLines, []);
  const old = { ...deps(git), now: () => new Date('2026-12-22T10:00:00Z') };
  assert.match(main(['select'], old).stdout, /\(4 days old\)/);
  assert.match(main(['select'], deps(git, null)).stdout, /^coverage map: missing$/m);
});

test('a deleted core file resolves by the type names read at the base commit; the lines name each file', () => {
  const gone = 'core/src/Yawble.Core/Foo/Gone.cs';
  const git = fakeGit({
    diff: `D\0${gone}\0`,
    atBase: { [gone]: 'namespace Yawble.Core.Foo;\npublic class GoneThing { }\n' },
  });
  const d = deps(git);
  const readFile = d.readFile;
  d.readFile = (p) => (p === 'core/tests/Yawble.Core.Tests/Foo/FooTests.cs' ? 'namespace T;\npublic class FooTests { [Fact] void A() { new GoneThing(); } }\n' : readFile(p));
  d.listFiles = () => ['core/tests/Yawble.Core.Tests/Foo/FooTests.cs'];
  const out = JSON.parse(main(['select', '--json'], d).stdout);
  assert.equal(out.all, false);
  assert.ok(out.classes.some((c) => c.cls === 'T.FooTests' && c.why === `type: GoneThing in ${gone}`));
  assert.deepEqual(out.unmappedLines, [
    '1 changed core file not in the map: 1 by type names, 0 by namespace, 0 fell back to all',
    `  ${gone}: type GoneThing (1 classes); namespace Foo (1 classes)`,
  ]);
  assert.match(main(['select'], d).stdout, /1 changed core file not in the map: 1 by type names/);
});

test('a widely covered changed file: narrowed and narrowedLines in the JSON, printed after the unmapped lines', () => {
  const wide = 'core/src/Yawble.Core/Foo/Wide.cs';
  const gone = 'core/src/Yawble.Core/Other/Gone.cs';
  const testFile = (i) => `core/tests/Yawble.Core.Tests/Foo/W${i}Tests.cs`;
  const files = Array.from({ length: 21 }, (_, i) => testFile(i));
  const wideMap = { ...map, files: { [wide]: files.map((_, i) => `Yawble.Core.Tests.W${i}Tests`) } };
  const git = fakeGit({
    diff: `M\0${wide}\0D\0${gone}\0`,
    atBase: { [gone]: 'namespace Yawble.Core.Foo;\npublic class GoneThing { }\n' },
  });
  const d = deps(git, wideMap);
  const readFile = d.readFile;
  d.readFile = (p) => {
    if (p === wide) return 'namespace Yawble.Core.Foo;\npublic class WideThing { }\n';
    const i = files.indexOf(p);
    if (i < 0) return readFile(p);
    const body = i === 3 ? 'new WideThing(); new GoneThing();' : '';
    return `namespace Yawble.Core.Tests;\npublic class W${i}Tests { [Fact] void A() { ${body} } }\n`;
  };
  d.listFiles = () => files;
  const line = `${wide}: covered by 21 classes, ran 1 that name its types; the rest run at release`;
  const out = JSON.parse(main(['select', '--json'], d).stdout);
  assert.equal(out.all, false);
  assert.deepEqual(out.narrowed, [wide]);
  assert.deepEqual(out.narrowedLines, [line]);
  // the always-run set is added too; of the 21 covering classes only the one naming WideThing runs
  assert.deepEqual(out.classes.map((c) => c.cls).filter((c) => /\.W\d+Tests$/.test(c)), ['Yawble.Core.Tests.W3Tests']);
  assert.equal(out.unmappedLines.length, 2);
  const text = main(['select'], d).stdout.split('\n');
  const at = text.indexOf(line);
  assert.ok(at > 0, text.join('\n'));
  assert.equal(text[at - 1], out.unmappedLines[1]);
  assert.match(text[at + 1], /^e2e /);
});

test('a file covered by few classes is not narrowed: empty narrowed fields', () => {
  const out = JSON.parse(main(['select', '--json'], deps(fakeGit({ diff: 'M\0core/src/Yawble.Core/Foo/Bar.cs\0' }))).stdout);
  assert.deepEqual(out.narrowed, []);
  assert.deepEqual(out.narrowedLines, []);
});

test('e2eSelection: nothing the specs depend on changed skips e2e and says why', () => {
  const none = e2eSelection([]);
  assert.equal(none.mode, 'skip');
  assert.deepEqual(none.specs, []);
  const other = e2eSelection([
    { status: 'M', path: 'docs/a.md' }, { status: 'M', path: 'README.md' }, { status: 'M', path: 'shell/README.md' },
    { status: 'M', path: 'scripts/test.ps1' }, { status: 'M', path: 'core/tests/Yawble.Core.Tests/A.cs' },
    { status: 'M', path: 'shell/tests/unit/a.test.ts' }, { status: 'M', path: 'packaging/x.nsi' },
    { status: 'M', path: 'core/src/Yawble.Core/A.cs' }, { status: 'M', path: 'bridge/src/A.cs' },
  ]);
  assert.equal(other.mode, 'skip');
  assert.match(other.why.join(), /no changed file the e2e specs depend on/);
});

test('e2eSelection: only spec files changed runs just those specs, relative to shell/', () => {
  const s = e2eSelection([
    { status: 'M', path: 'shell/tests/e2e/b.spec.ts' }, { status: 'A', path: 'shell/tests/e2e/phone/a.spec.ts' },
    { status: 'M', path: 'shell/tests/unit/x.test.ts' }, { status: 'M', path: 'docs/a.md' },
  ]);
  assert.equal(s.mode, 'specs');
  assert.deepEqual(s.specs, ['tests/e2e/b.spec.ts', 'tests/e2e/phone/a.spec.ts']);
});

const esc = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

test('e2eSelection: shell app code, config, build or an e2e helper never runs every spec: skip, the specs run only with -Only e2e or a full run', () => {
  const cases = [
    ['shell app code changed', ['shell/src/main/a.ts', 'shell/src/renderer/A.vue']],
    ['shell configuration, build or other file changed', [
      'shell/playwright.config.ts', 'shell/package.json', 'shell/package-lock.json', 'shell/electron.vite.config.ts',
      'shell/tsconfig.json', 'shell/vite.config.mts', 'shell/resources/icon.png',
    ]],
    ['e2e helper, fixture or seed changed', [
      'shell/tests/e2e/phone/fake-core.ts', 'shell/tests/e2e/settle.ts', 'shell/tests/e2e/global-setup.ts',
      'shell/tests/e2e/phone/summary.mjs', 'shell/tests/e2e/seed.json',
    ]],
  ];
  for (const [reason, paths] of cases) {
    for (const p of paths) {
      const s = e2eSelection([{ status: 'M', path: p }]);
      assert.equal(s.mode, 'skip', p);
      assert.deepEqual(s.specs, [], p);
      assert.deepEqual(s.why, [`${reason}: ${p}; the e2e specs run only with -Only e2e or a full run`], p);
    }
  }
});

test('e2eSelection: a changed spec beside shell app code still runs just that spec, and says the rest runs only with -Only e2e or a full run', () => {
  for (const p of ['shell/src/main/a.ts', 'shell/package.json', 'shell/tests/e2e/settle.ts']) {
    const s = e2eSelection([{ status: 'M', path: 'shell/tests/e2e/a.spec.ts' }, { status: 'M', path: p }]);
    assert.equal(s.mode, 'specs', p);
    assert.deepEqual(s.specs, ['tests/e2e/a.spec.ts'], p);
    assert.equal(s.why[0], 'the changed e2e spec files: 1 spec(s)', p);
    assert.match(s.why.join(), new RegExp(`${esc(p)}; the e2e specs run only with -Only e2e or a full run`), p);
  }
});

test('e2eSelection: a deleted spec has nothing to run; a renamed spec runs under its new name', () => {
  const del = e2eSelection([{ status: 'D', path: 'shell/tests/e2e/gone.spec.ts' }]);
  assert.equal(del.mode, 'skip');
  assert.match(del.why.join(), /e2e spec removed or renamed: shell\/tests\/e2e\/gone\.spec\.ts/);
  const ren = e2eSelection([{ status: 'R', path: 'shell/tests/e2e/new.spec.ts', oldPath: 'shell/tests/e2e/old.spec.ts' }]);
  assert.equal(ren.mode, 'specs');
  assert.deepEqual(ren.specs, ['tests/e2e/new.spec.ts']);
  // A spec renamed into a helper is a helper change (skip); a helper renamed into a spec runs that spec.
  const toHelper = e2eSelection([{ status: 'R', path: 'shell/tests/e2e/new.ts', oldPath: 'shell/tests/e2e/old.spec.ts' }]);
  assert.equal(toHelper.mode, 'skip');
  assert.match(toHelper.why.join(), /e2e helper, fixture or seed changed: shell\/tests\/e2e\/new\.ts; the e2e specs run only with -Only e2e or a full run/);
  const toSpec = e2eSelection([{ status: 'R', path: 'shell/tests/e2e/new.spec.ts', oldPath: 'shell/tests/e2e/old.ts' }]);
  assert.equal(toSpec.mode, 'specs');
  assert.deepEqual(toSpec.specs, ['tests/e2e/new.spec.ts']);
  // A deleted spec beside a changed one: the changed one runs.
  assert.deepEqual(e2eSelection([{ status: 'D', path: 'shell/tests/e2e/gone.spec.ts' }, { status: 'M', path: 'shell/tests/e2e/b.spec.ts' }]).specs, ['tests/e2e/b.spec.ts']);
});

test('--json carries the e2e part', () => {
  const diff = ['M', 'shell/tests/e2e/b.spec.ts', ''].join('\0');
  const out = JSON.parse(main(['select', '--json'], deps(fakeGit({ diff }))).stdout);
  assert.deepEqual(out.e2e.mode, 'specs');
  assert.deepEqual(out.e2e.specs, ['tests/e2e/b.spec.ts']);
  assert.match(main(['select'], deps(fakeGit({ diff }))).stdout, /e2e specs: only e2e spec files changed/);
});
