import test from 'node:test';
import assert from 'node:assert/strict';
import { ALWAYS_RUN, RUN_ALL_RULES, FOLDER_READERS, CLASS_ARGS_BUDGET, testClassesIn, typesIn, select } from '../test-coverage/select.mjs';

const T = 'core/tests/Yawble.Core.Tests';
const S = 'core/src/Yawble.Core';

const base = { commit: 'b'.repeat(40), date: '2026-12-19T10:00:00+00:00', commitsSinceMap: 5 };
const mkMap = (files = {}, alwaysRun = []) => ({
  schema: 1,
  commit: 'a1b2c3d4e5f6a7b8c9d0a1b2c3d4e5f6a7b8c9d0',
  date: '2026-12-18T10:00:00+00:00',
  classes: 650,
  files,
  alwaysRun,
});
const fileText = (ns, cls, body = '[Fact] public void A() {}') =>
  `namespace ${ns};\npublic class ${cls}\n{\n  ${body}\n}\n`;

const run = ({ changes, map = mkMap(), texts = {}, b = base }) =>
  select({
    changes,
    map,
    testFiles: Object.keys(texts),
    readTestFile: (p) => texts[p],
    base: b,
  });
const names = (r) => r.classes.map((c) => c.cls);

test('the always-run set is exactly the four guards and the seven core/src text readers', () => {
  assert.deepEqual(ALWAYS_RUN, [
    'Yawble.Core.Tests.NameLeakTests',
    'Yawble.Core.Tests.Ui.UiRouteTests',
    'Yawble.Core.Tests.Bus.HeavyLeaseTests',
    'Yawble.Core.Tests.Link.RemoteAccessLevelTests',
    'Yawble.Core.Tests.Ui.WindowMethodMapTests',
    'Yawble.Core.Tests.Provenance.AuditClassificationTests',
    'Yawble.Core.Tests.Link.PushAccessTests',
    'Yawble.Core.Tests.Agents.CatalogOrderTests',
    'Yawble.Core.Tests.Storage.DbTests',
    'Yawble.Core.Tests.Credentials.MacHostCredentialReaderTests',
    'Yawble.Core.Tests.Companion.CompanionRpcTests',
  ]);
  assert.ok(RUN_ALL_RULES.length >= 4);
});

test('null map runs everything and says why', () => {
  const r = run({ changes: [{ status: 'M', path: 'docs/a.md' }], map: null });
  assert.equal(r.all, true);
  assert.deepEqual(r.why, ['no coverage map (core/tests/coverage-map.json missing or unreadable)']);
  assert.equal(r.stale, false);
});

test('a csproj change runs everything', () => {
  for (const p of [
    `${S}/Yawble.Core.csproj`,
    'Directory.Build.props',
    'core/Directory.Packages.props',
    'a/b.targets',
    'x.sln',
    'x.slnx',
    'global.json',
    `${T}/xunit.runner.json`,
    `${S}/Program.cs`,
    `${S}/Storage/SchemaMigrator.cs`,
    `${S}/Storage/Db.cs`,
  ]) {
    const r = run({ changes: [{ status: 'M', path: p }] });
    assert.equal(r.all, true, p);
    assert.ok(r.why[0].includes(p), p);
  }
});

test('an added migration runs everything; a modified one is looked up in the map', () => {
  const m = `${S}/Storage/Migrations/0042_x.cs`;
  const added = run({ changes: [{ status: 'A', path: m }] });
  assert.equal(added.all, true);
  const modified = run({
    changes: [{ status: 'M', path: m }],
    map: mkMap({ [m]: ['Yawble.Core.Tests.Storage.MigrationTests'] }),
  });
  assert.equal(modified.all, false);
  assert.ok(names(modified).includes('Yawble.Core.Tests.Storage.MigrationTests'));
});

test('a changed test file selects the classes it declares (file-scoped and block namespace, partial class across two files)', () => {
  const a = `${T}/Email/A.cs`;
  const b = `${T}/Block.cs`;
  const p1 = `${T}/NameLeakTests.cs`;
  const p2 = `${T}/NameLeakTests.RemovedNames.cs`;
  const texts = {
    [a]: fileText('Yawble.Core.Tests.Email', 'ATests'),
    [b]: `namespace Yawble.Core.Tests.Block\n{\n  public class BTests\n  {\n    [Theory] public void B() {}\n  }\n  public class Helper { }\n}\n`,
    [p1]: fileText('Yawble.Core.Tests', 'NameLeakTests').replace('public class', 'public partial class'),
    [p2]: 'namespace Yawble.Core.Tests;\npublic partial class NameLeakTests\n{\n  private static readonly string[] Removed = { "x" };\n}\n',
  };
  assert.deepEqual(names(run({ changes: [{ status: 'M', path: a }], texts })).slice(0, 1), ['Yawble.Core.Tests.Email.ATests']);
  assert.ok(names(run({ changes: [{ status: 'M', path: b }], texts })).includes('Yawble.Core.Tests.Block.BTests'));
  assert.ok(!names(run({ changes: [{ status: 'M', path: b }], texts })).includes('Yawble.Core.Tests.Block.Helper'));
  // the second part of a partial class has no [Fact] itself; the first part makes the class known
  const r = run({ changes: [{ status: 'M', path: p2 }], texts });
  assert.equal(r.classes[0].cls, 'Yawble.Core.Tests.NameLeakTests');
  assert.equal(r.classes[0].why, `changed test file ${p2}`);
});

test('testClassesIn: no tests gives [], nested classes and comments are ignored', () => {
  assert.deepEqual(testClassesIn('namespace A.B;\npublic class H { void M() {} }\n'), []);
  const text =
    'namespace A.B;\n// [Fact] in a comment\npublic class H { string s = "[Fact]"; }\n' +
    'public class T { class Inner { [Fact] void X() {} } }\n' +
    'public sealed class U { [Fact] void Y() {} }\n';
  assert.deepEqual(testClassesIn(text), ['A.B.U']);
  assert.deepEqual(testClassesIn('namespace A;\npublic partial class P { }\n', new Set(['A.P'])), ['A.P']);
});

test('a deleted test file selects nothing from it; a non-cs file under core/tests runs everything', () => {
  const a = `${T}/Email/A.cs`;
  const del = run({ changes: [{ status: 'D', path: a }], texts: {} });
  assert.equal(del.all, false);
  assert.deepEqual(names(del), [...ALWAYS_RUN]);
  const other = run({ changes: [{ status: 'M', path: `${T}/Fixtures/data.json` }] });
  assert.equal(other.all, true);
});

test('a change to core/tests/coverage-map.json selects only the always-run set', () => {
  const r = run({ changes: [{ status: 'M', path: 'core/tests/coverage-map.json' }] });
  assert.equal(r.all, false);
  assert.deepEqual(names(r), [...ALWAYS_RUN]);
});

test('a mapped source file selects its classes', () => {
  const f = `${S}/Email/MailSender.cs`;
  const r = run({
    changes: [{ status: 'M', path: f }],
    map: mkMap({ [f]: ['T.One', 'T.Two'] }),
  });
  assert.deepEqual(r.classes.slice(0, 2), [
    { cls: 'T.One', why: `covers ${f}` },
    { cls: 'T.Two', why: `covers ${f}` },
  ]);
  assert.deepEqual(r.unknown, []);
});

test('a renamed source file selects the classes of its old path too', () => {
  const oldP = `${S}/Email/Old.cs`;
  const newP = `${S}/Email/New.cs`;
  const r = run({
    changes: [{ status: 'R', path: newP, oldPath: oldP }],
    map: mkMap({ [oldP]: ['T.Old'] }),
  });
  assert.ok(names(r).includes('T.Old'));
  assert.equal(r.all, false);
});

test('a deleted source file still selects its mapped classes', () => {
  const f = `${S}/Email/Gone.cs`;
  const r = run({ changes: [{ status: 'D', path: f }], map: mkMap({ [f]: ['T.Gone'] }) });
  assert.ok(names(r).includes('T.Gone'));
});

test('an unmapped .cs file under Yawble.Core/Email selects tests/Yawble.Core.Tests/Email/** and lists it as unknown', () => {
  const f = `${S}/Email/NewThing.cs`;
  const texts = {
    [`${T}/Email/A.cs`]: fileText('Yawble.Core.Tests.Email', 'ATests'),
    [`${T}/Email/Sub/B.cs`]: fileText('Yawble.Core.Tests.Email.Sub', 'BTests'),
    [`${T}/Other/C.cs`]: fileText('Yawble.Core.Tests.Other', 'CTests'),
  };
  const r = run({ changes: [{ status: 'A', path: f }], texts });
  assert.equal(r.all, false);
  assert.deepEqual(r.unknown, [f]);
  const got = r.classes.filter((c) => c.why.startsWith('not in the map'));
  assert.deepEqual(
    got.map((c) => c.cls).sort(),
    ['Yawble.Core.Tests.Email.ATests', 'Yawble.Core.Tests.Email.Sub.BTests'],
  );
  assert.equal(got[0].why, 'not in the map; same-name test folder Email');
});

test('an unmapped file under a source folder with no test folder runs everything', () => {
  const r = run({ changes: [{ status: 'A', path: `${S}/Lonely/X.cs` }] });
  assert.equal(r.all, true);
});

test('an unmapped file under bridge/ runs everything', () => {
  const r = run({ changes: [{ status: 'M', path: 'bridge/src/x.ts' }] });
  assert.equal(r.all, true);
  assert.deepEqual(r.why, ['not in the map: bridge/src/x.ts']);
});

test('an unmapped non-cs file under core/src runs everything', () => {
  const r = run({ changes: [{ status: 'M', path: `${S}/Email/template.html` }] });
  assert.equal(r.all, true);
});

test('a docs-only change selects only the always-run set', () => {
  const r = run({ changes: [{ status: 'M', path: 'docs/Guide.md' }] });
  assert.equal(r.all, false);
  assert.deepEqual(names(r), [...ALWAYS_RUN]);
  assert.ok(r.classes.every((c) => c.why === 'always run'));
});

test("a shell change selects test classes that mention the file's name", () => {
  const texts = {
    [`${T}/Release/ReleaseScriptTests.cs`]: fileText('Yawble.Core.Tests.Release', 'ReleaseScriptTests', 'string s = "release.ps1"; [Fact] public void A() {}'),
    [`${T}/Other/Z.cs`]: fileText('Yawble.Core.Tests.Other', 'ZTests'),
  };
  const r = run({ changes: [{ status: 'M', path: 'scripts/release.ps1' }], texts });
  const hit = r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Release.ReleaseScriptTests');
  assert.equal(hit.why, 'mentions release.ps1');
  assert.ok(!names(r).includes('Yawble.Core.Tests.Other.ZTests'));
});

test('map.alwaysRun classes are always selected with their reason', () => {
  const r = run({
    changes: [{ status: 'M', path: 'docs/a.md' }],
    map: mkMap({}, [{ class: 'T.Flaky', reason: 'timeout' }]),
  });
  assert.deepEqual(r.classes.find((c) => c.cls === 'T.Flaky'), {
    cls: 'T.Flaky',
    why: 'failed alone under coverage: timeout',
  });
});

test('each class appears once, with the first reason', () => {
  const f = `${S}/Email/M.cs`;
  const nl = 'Yawble.Core.Tests.NameLeakTests';
  const r = run({
    changes: [
      { status: 'M', path: f },
      { status: 'M', path: 'docs/a.md' },
    ],
    map: mkMap({ [f]: [nl, 'T.X'] }, [{ class: nl, reason: 'r' }]),
  });
  assert.equal(names(r).filter((c) => c === nl).length, 1);
  assert.equal(r.classes.find((c) => c.cls === nl).why, `covers ${f}`);
});

test('stale by commits (201), stale by days (15), fresh (200 commits, 14 days)', () => {
  const ch = [{ status: 'M', path: 'docs/a.md' }];
  const s1 = run({ changes: ch, b: { ...base, commitsSinceMap: 201 } });
  assert.equal(s1.stale, true);
  assert.match(s1.staleText, /^coverage map is stale \(built on a1b2c3d4, 2026-12-18; base is 201 commits and 1 days later\)$/);
  const s2 = run({ changes: ch, b: { ...base, commitsSinceMap: 1 }, map: { ...mkMap(), date: '2026-12-04T09:00:00+00:00' } });
  assert.equal(s2.stale, true);
  assert.match(s2.staleText, /base is 1 commits and 15 days later/);
  const fresh = run({
    changes: ch,
    b: { ...base, date: '2026-12-18T10:00:00+00:00', commitsSinceMap: 200 },
    map: { ...mkMap(), date: '2026-12-04T10:00:00+00:00' },
  });
  assert.equal(fresh.stale, false);
  assert.equal(fresh.staleText, null);
});

test('a rename out of the source tree still selects the old path mapped classes', () => {
  const oldP = `${S}/Email/Old.cs`;
  const map = mkMap({ [oldP]: ['T.Old'] });
  const toDocs = run({ changes: [{ status: 'R', path: 'docs/Old.cs', oldPath: oldP }], map });
  assert.equal(toDocs.all, false);
  assert.ok(names(toDocs).includes('T.Old'));
  const newTest = `${T}/Email/OldTests.cs`;
  const texts = { [newTest]: fileText('Yawble.Core.Tests.Email', 'OldTests') };
  const toTests = run({ changes: [{ status: 'R', path: newTest, oldPath: oldP }], map, texts });
  assert.ok(names(toTests).includes('T.Old'));
  assert.ok(names(toTests).includes('Yawble.Core.Tests.Email.OldTests'));
});

test('a changed test helper selects the classes of test files that use it', () => {
  const h = `${T}/Email/FakeMailServer.cs`;
  const texts = {
    [h]: 'namespace Yawble.Core.Tests.Email;\npublic class FakeMailServer { }\n',
    [`${T}/Email/SendTests.cs`]: fileText('Yawble.Core.Tests.Email', 'SendTests', 'var s = new FakeMailServer(); [Fact] public void A() {}'),
    [`${T}/Other/ZTests.cs`]: fileText('Yawble.Core.Tests.Other', 'ZTests'),
  };
  const r = run({ changes: [{ status: 'M', path: h }], texts });
  assert.equal(r.all, false);
  assert.deepEqual(r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Email.SendTests'), {
    cls: 'Yawble.Core.Tests.Email.SendTests',
    why: 'uses FakeMailServer',
  });
  assert.ok(!names(r).includes('Yawble.Core.Tests.Other.ZTests'));
  const gone = run({ changes: [{ status: 'D', path: h }], texts: Object.fromEntries(Object.entries(texts).filter(([k]) => k !== h)) });
  assert.ok(names(gone).includes('Yawble.Core.Tests.Email.SendTests'));
});

test('a changed test helper that nothing mentions runs everything', () => {
  const h = `${T}/Email/Orphan.cs`;
  const texts = { [h]: 'namespace Yawble.Core.Tests.Email;\npublic class Orphan { }\n' };
  const r = run({ changes: [{ status: 'M', path: h }], texts });
  assert.equal(r.all, true);
  assert.deepEqual(r.why, [`test helper with no users found: ${h}`]);
});

test('when everything runs, classes is empty even beside a mapped change', () => {
  const f = `${S}/Email/M.cs`;
  const map = mkMap({ [f]: ['T.X'] });
  for (const other of [{ status: 'M', path: `${T}/Fixtures/data.json` }, { status: 'M', path: 'bridge/src/x.ts' }]) {
    const r = run({ changes: [{ status: 'M', path: f }, other], map });
    assert.equal(r.all, true);
    assert.deepEqual(r.classes, []);
  }
});

test('a source change the map ties to one class still runs the core/src text readers', () => {
  const f = `${S}/Email/EmailRpc.cs`;
  const r = run({ changes: [{ status: 'M', path: f }], map: mkMap({ [f]: ['Yawble.Core.Tests.Email.EmailRpcTests'] }) });
  assert.equal(r.all, false);
  for (const guard of [
    'Yawble.Core.Tests.Provenance.AuditClassificationTests',
    'Yawble.Core.Tests.Link.PushAccessTests',
    'Yawble.Core.Tests.Ui.WindowMethodMapTests',
    'Yawble.Core.Tests.Agents.CatalogOrderTests',
    'Yawble.Core.Tests.Storage.DbTests',
    'Yawble.Core.Tests.Credentials.MacHostCredentialReaderTests',
    'Yawble.Core.Tests.Companion.CompanionRpcTests',
  ]) {
    assert.deepEqual(r.classes.find((c) => c.cls === guard), { cls: guard, why: 'always run' }, guard);
  }
});

test('typesIn lists top-level classes, records, structs, interfaces and enums, not nested ones', () => {
  const text =
    'namespace A;\npublic class LauncherTests { class Inner {} [Fact] void X() {} }\n' +
    'internal sealed class LaunchKit { }\npublic record struct Pair(int A);\npublic interface IThing {}\n' +
    'enum Mode { A }\n// class Commented\nstatic class Ext { static void M<T>() where T : class {} }\n';
  assert.deepEqual(typesIn(text), ['LauncherTests', 'LaunchKit', 'Pair', 'IThing', 'Mode', 'Ext']);
  assert.deepEqual(typesIn('namespace A\n{\n  class H {}\n  class J { class K {} }\n}\n'), ['H', 'J']);
});

test('a changed test file that also declares a shared helper selects the helper users too', () => {
  const kit = `${T}/Launch/LauncherTests.cs`;
  const texts = {
    [kit]: fileText('Yawble.Core.Tests.Launch', 'LauncherTests') + 'internal sealed class LaunchKit { }\n',
    [`${T}/Agents/ATests.cs`]: fileText('Yawble.Core.Tests.Agents', 'ATests', 'var k = new LaunchKit(); [Fact] public void A() {}'),
    [`${T}/Agents/BTests.cs`]: fileText('Yawble.Core.Tests.Agents', 'BTests', 'var k = new LaunchKitOther(); [Fact] public void A() {}'),
  };
  const r = run({ changes: [{ status: 'M', path: kit }], texts });
  assert.equal(r.all, false);
  assert.equal(r.classes[0].cls, 'Yawble.Core.Tests.Launch.LauncherTests');
  assert.deepEqual(r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Agents.ATests'), {
    cls: 'Yawble.Core.Tests.Agents.ATests',
    why: 'uses LaunchKit',
  });
  // a whole-word match: LaunchKitOther is not LaunchKit
  assert.ok(!names(r).includes('Yawble.Core.Tests.Agents.BTests'));
});

test('a helper file selects the users of every type it declares, not only its file name', () => {
  const h = `${T}/Email/FakeMailServer.cs`;
  const texts = {
    [h]: 'namespace Yawble.Core.Tests.Email;\npublic class FakeMailServer { }\npublic class FakeLineServer { }\n',
    [`${T}/Net/LineTests.cs`]: fileText('Yawble.Core.Tests.Net', 'LineTests', 'var s = new FakeLineServer(); [Fact] public void A() {}'),
  };
  const r = run({ changes: [{ status: 'M', path: h }], texts });
  assert.equal(r.all, false);
  assert.equal(r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Net.LineTests').why, 'uses FakeLineServer');
});

test('a rename outside core selects the readers of the old name and of the new one', () => {
  const texts = {
    [`${T}/Docs/OldTests.cs`]: fileText('Yawble.Core.Tests.Docs', 'OldTests', 'string s = "features.md"; [Fact] public void A() {}'),
    [`${T}/Docs/NewTests.cs`]: fileText('Yawble.Core.Tests.Docs', 'NewTests', 'string s = "feature-list.md"; [Fact] public void A() {}'),
  };
  const r = run({ changes: [{ status: 'R', path: 'docs/feature-list.md', oldPath: 'docs/features.md' }], texts });
  assert.equal(r.all, false);
  assert.equal(r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Docs.OldTests').why, 'mentions features.md');
  assert.equal(r.classes.find((c) => c.cls === 'Yawble.Core.Tests.Docs.NewTests').why, 'mentions feature-list.md');
});

test('folder readers: a shell script under scripts/ or packaging/ and any packaging/linux file select their readers', () => {
  const sh = 'Yawble.Core.Tests.Updates.ShellScriptPortabilityTests';
  const linux = 'Yawble.Core.Tests.Updates.LinuxPackagingTextTests';
  assert.equal(FOLDER_READERS.length, 2);
  const pick = (p, extra = {}) => names(run({ changes: [{ status: 'M', path: p, ...extra }] }));
  assert.ok(pick('scripts/foo.sh').includes(sh));
  assert.ok(pick('packaging/mac/apply-update.sh').includes(sh));
  assert.ok(!pick('scripts/foo.sh').includes(linux));
  assert.ok(pick('packaging/linux/install.sh').includes(linux));
  assert.ok(pick('packaging/linux/install.sh').includes(sh));
  assert.ok(pick('packaging/linux/yawble.desktop').includes(linux));
  assert.ok(!pick('packaging/linux/yawble.desktop').includes(sh));
  assert.ok(!pick('docs/a.sh').includes(sh));
  // a rename takes the old path into account too
  assert.ok(pick('docs/install.txt', { status: 'R', oldPath: 'packaging/linux/install.txt' }).includes(linux));
  const r = run({ changes: [{ status: 'M', path: 'scripts/foo.sh' }] });
  assert.equal(r.classes.find((c) => c.cls === sh).why, 'reads packaging/**/*.sh and scripts/**/*.sh');
});

test('more than 60% of the map classes runs the whole core suite, and says why', () => {
  const f = `${S}/Ui/UiRpc.cs`;
  const many = Array.from({ length: 400 }, (_, i) => `Yawble.Core.Tests.C${i}`);
  const r = run({ changes: [{ status: 'M', path: f }], map: mkMap({ [f]: many }) });
  assert.equal(r.all, true);
  assert.deepEqual(r.classes, []);
  assert.deepEqual(r.why, [`${400 + ALWAYS_RUN.length} of 650 classes selected (over 60%)`]);
  const few = run({ changes: [{ status: 'M', path: f }], map: mkMap({ [f]: many.slice(0, 300) }) });
  assert.equal(few.all, false);
  assert.equal(few.classes.length, 300 + ALWAYS_RUN.length);
});

test('a class list too long for one command line runs the whole core suite, and says why', () => {
  const f = `${S}/Ui/UiRpc.cs`;
  const long = Array.from({ length: 300 }, (_, i) => `Yawble.Core.Tests.${'X'.repeat(100)}${i}`);
  const r = run({ changes: [{ status: 'M', path: f }], map: { ...mkMap({ [f]: long }), classes: 100000 } });
  assert.equal(r.all, true);
  assert.deepEqual(r.classes, []);
  assert.match(r.why[0], new RegExp(`^${300 + ALWAYS_RUN.length} classes take \\d+ characters of the core step's command line \\(limit ${CLASS_ARGS_BUDGET}\\)$`));
});

test('an unparsable map date or base date counts as stale', () => {
  const ch = [{ status: 'M', path: 'docs/a.md' }];
  const badMap = run({ changes: ch, map: { ...mkMap(), date: 'not a date' } });
  assert.equal(badMap.stale, true);
  assert.match(badMap.staleText, /^coverage map is stale \(the map date "not a date" or the base date ".*" is not a date\)$/);
  const badBase = run({ changes: ch, b: { ...base, date: '' } });
  assert.equal(badBase.stale, true);
});
