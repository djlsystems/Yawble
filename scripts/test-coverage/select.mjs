// Decides which core test classes a change can affect, from the coverage map.

// The cross-cutting guards, plus the classes that read every core/src *.cs file as text: coverage sees code run, not
// files read, so the map cannot list them under the files they check.
export const ALWAYS_RUN = [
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
];

// Classes that read a folder outside core by pattern and name none of its files: a changed path that matches selects them.
export const FOLDER_READERS = [
  {
    test: (p) => /^(packaging|scripts)\/.*\.sh$/.test(p),
    classes: ['Yawble.Core.Tests.Updates.ShellScriptPortabilityTests'],
    why: 'reads packaging/**/*.sh and scripts/**/*.sh',
  },
  {
    test: (p) => p.startsWith('packaging/linux/'),
    classes: ['Yawble.Core.Tests.Updates.LinuxPackagingTextTests'],
    why: 'reads packaging/linux/**',
  },
];

// The core step passes one `--filter-class <name>` per class on one command line (Windows caps it at 32,767 characters;
// the step's other arguments take about 350). Past either limit the whole core suite runs instead.
export const CLASS_ARGS_BUDGET = 30000;
export const CLASS_ARG_OVERHEAD = ' --filter-class '.length + 2;
export const MAX_SHARE = 0.6;
// A changed C# file the map lists under more than this many classes selects only those that name its types.
export const WIDE_COVER = 20;

const SRC = 'core/src/Yawble.Core/';
const TESTS = 'core/tests/';
const TEST_PROJECT = 'core/tests/Yawble.Core.Tests/';

const baseName = (p) => p.slice(p.lastIndexOf('/') + 1);
const paths = (c) => (c.oldPath ? [c.path, c.oldPath] : [c.path]);
const anyPath = (c, pred) => paths(c).some(pred);

export const RUN_ALL_RULES = [
  {
    test: (c) => anyPath(c, (p) => /\.(csproj|props|targets|sln|slnx)$/i.test(p)),
    why: 'build definition changed',
  },
  {
    test: (c) => anyPath(c, (p) => /^Directory\./.test(baseName(p)) || ['global.json', 'xunit.runner.json'].includes(baseName(p))),
    why: 'build or test-runner configuration changed',
  },
  {
    test: (c) =>
      anyPath(c, (p) => [`${SRC}Program.cs`, `${SRC}Storage/SchemaMigrator.cs`, `${SRC}Storage/Db.cs`].includes(p)),
    why: 'startup or storage core changed',
  },
  {
    test: (c) => c.status === 'A' && c.path.startsWith(`${SRC}Storage/Migrations/`),
    why: 'migration added',
  },
];

// Blanks comments, string and char literals (keeping length and newlines), so braces and attributes inside them do not count.
function blank(text) {
  const out = text.split('');
  const fill = (from, to) => {
    for (let k = from; k < to; k++) if (out[k] !== '\n') out[k] = ' ';
  };
  let i = 0;
  const n = text.length;
  while (i < n) {
    const ch = text[i];
    if (ch === '/' && text[i + 1] === '/') {
      let j = i;
      while (j < n && text[j] !== '\n') j++;
      fill(i, j);
      i = j;
    } else if (ch === '/' && text[i + 1] === '*') {
      const e = text.indexOf('*/', i + 2);
      const j = e < 0 ? n : e + 2;
      fill(i, j);
      i = j;
    } else if (ch === '"' || ch === "'") {
      let q = i;
      while (q > 0 && (text[q - 1] === '@' || text[q - 1] === '$')) q--;
      const verbatim = text.slice(q, i).includes('@');
      let j;
      if (ch === '"' && text.startsWith('"""', i)) {
        let run = 3;
        while (text[i + run] === '"') run++;
        const e = text.indexOf('"'.repeat(run), i + run);
        j = e < 0 ? n : e + run;
      } else {
        j = i + 1;
        while (j < n) {
          if (verbatim && text[j] === '"' && text[j + 1] === '"') j += 2;
          else if (!verbatim && text[j] === '\\') j += 2;
          else if (text[j] === ch) {
            j++;
            break;
          } else if (!verbatim && text[j] === '\n') break;
          else j++;
        }
      }
      fill(i, j);
      i = j;
    } else i++;
  }
  return out.join('');
}

// Full names of the test classes declared in a C# file. A partial class without tests of its own counts when `known`
// (a Set of full names) already holds it.
export function testClassesIn(text, known = new Set()) {
  const clean = blank(text);
  const file = /\bnamespace\s+([\w.]+)\s*;/.exec(clean);
  const block = file ? null : /\bnamespace\s+([\w.]+)\s*\{/.exec(clean);
  const ns = file ? file[1] : block ? block[1] : '';
  const baseDepth = block ? 1 : 0;
  const depth = new Int32Array(clean.length + 1);
  let d = 0;
  for (let i = 0; i < clean.length; i++) {
    depth[i] = d;
    if (clean[i] === '{') d++;
    else if (clean[i] === '}') d--;
  }
  const result = [];
  for (const m of clean.matchAll(/\bclass\s+([A-Za-z_]\w*)/g)) {
    if (depth[m.index] !== baseDepth) continue;
    const open = clean.indexOf('{', m.index);
    if (open < 0) continue;
    let close = open + 1;
    while (close < clean.length && !(clean[close] === '}' && depth[close] === baseDepth + 1)) close++;
    const body = clean.slice(open, close);
    const full = ns ? `${ns}.${m[1]}` : m[1];
    const partial = /\bpartial\s*$/.test(clean.slice(0, m.index));
    const direct = [...body.matchAll(/\[\s*(Fact|Theory)\b/g)].some((t) => depth[open + t.index] === baseDepth + 1);
    if (direct || (partial && known.has(full))) {
      if (!result.includes(full)) result.push(full);
    }
  }
  return result;
}

// Names of every top-level type (class, record, struct, interface, enum) declared in a C# file.
export function typesIn(text) {
  const clean = blank(text);
  const block = /\bnamespace\s+[\w.]+\s*\{/.test(clean) && !/\bnamespace\s+[\w.]+\s*;/.test(clean);
  const baseDepth = block ? 1 : 0;
  const names = [];
  let d = 0;
  let last = 0;
  const re = /\b(?:class|struct|interface|enum|record(?:\s+(?:class|struct))?)\s+([A-Za-z_]\w*)/g;
  for (const m of clean.matchAll(re)) {
    for (; last < m.index; last++) {
      if (clean[last] === '{') d++;
      else if (clean[last] === '}') d--;
    }
    if (d === baseDepth && !names.includes(m[1])) names.push(m[1]);
  }
  return names;
}

const escapeRe = (s) => s.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');

const DAY = 86400000;

export function select({ changes, map, testFiles, readTestFile, readSource, base }) {
  const out = {
    all: false,
    why: [],
    classes: [],
    stale: false,
    staleText: null,
    unknown: [],
    unmapped: [],
    mapLine: null,
    mapAgeDays: null,
    unmappedLines: [],
    narrowed: [],
    narrowedLines: [],
  };
  if (map === null || map === undefined) {
    out.all = true;
    out.mapLine = 'coverage map: missing';
    out.why.push('no coverage map (core/tests/coverage-map.json missing or unreadable)');
    return out;
  }

  const seen = new Set();
  const add = (cls, why) => {
    if (seen.has(cls)) return;
    seen.add(cls);
    out.classes.push({ cls, why });
  };

  const textCache = new Map();
  const text = (p) => {
    if (!textCache.has(p)) textCache.set(p, readTestFile(p));
    return textCache.get(p);
  };
  let known = null;
  const knownClasses = () => {
    if (known === null) {
      known = new Set();
      for (const f of testFiles) for (const c of testClassesIn(text(f))) known.add(c);
    }
    return known;
  };
  const classesOfFile = (p) => testClassesIn(text(p), knownClasses());

  for (const c of changes) {
    for (const rule of RUN_ALL_RULES) {
      if (rule.test(c)) {
        out.all = true;
        out.why.push(`${rule.why}: ${c.path}`);
      }
    }
  }
  if (out.all) {
    return finish(out, map, base, add);
  }

  const isCore = (p) => (p.startsWith('core/') || p.startsWith('bridge/')) && !p.startsWith(TESTS);

  // Test classes in files other than `self` whose text names the type as a whole word.
  const usersOf = (type, self) => {
    const re = new RegExp(`\\b${escapeRe(type)}\\b`);
    const users = [];
    for (const f of testFiles) if (f !== self && re.test(text(f))) users.push(...classesOfFile(f));
    return users;
  };

  // A changed file under core/ or bridge/ (not core/tests). `primary` is looked up; `lookups` are the paths tried in the map.
  // `fromBase`: the file no longer exists (deleted, or the old path of a rename), so its text is read at the base commit.
  // A file the map does not know is resolved by three rules, all added together:
  //   type       every test class whose file mentions, as a whole word, a type the file declares (class, record, struct,
  //              interface, enum; a partial class counts, so BusEngine.Retro.cs declares BusEngine). The type names come
  //              from the file's text (`readSource`); with no text, from the file name up to its first dot.
  //   namespace  every test class under the tests folder of the same name as the file's first folder below
  //              core/src/Yawble.Core/ (Teams/Skills/x.md -> core/tests/Yawble.Core.Tests/Teams/**; Bus/X.cs -> Bus/**).
  //              That folder is how the test namespaces are laid out (Yawble.Core.Tests.Bus).
  //   name       for a file that is not C# (a skill .md, a script): every test class whose file mentions the file name,
  //              or its name without the extension as a quoted string. HiringAndSkillsTests and the other tests reach
  //              the embedded skills by their name ("testing-strategy"), not by the type of a file. For such a file the
  //              namespace rule applies only when no test names it (a folder like Teams holds about a hundred classes).
  // Only when all three find nothing does the whole core suite run, with `no related tests for <path>`.
  const unmappedRule = (primary, fromBase) => {
    const entry = { path: primary, type: [], namespace: [], name: [], how: 'all' };
    const isCs = primary.endsWith('.cs');
    const file = baseName(primary);
    if (isCs) {
      let source = null;
      try {
        source = readSource ? readSource(primary, fromBase) : null;
      } catch {
        source = null;
      }
      let types = typeof source === 'string' ? typesIn(source) : [];
      if (types.length === 0) types = [file.slice(0, file.indexOf('.'))];
      for (const t of types) {
        const users = [...new Set(usersOf(t, null))];
        for (const cls of users) add(cls, `type: ${t} in ${primary}`);
        if (users.length > 0) entry.type.push({ name: t, classes: users.length });
      }
    }
    if (!isCs) {
      const stem = file.includes('.') ? file.slice(0, file.lastIndexOf('.')) : file;
      const found = new Set();
      for (const f of testFiles) {
        const t = text(f);
        if (t.includes(file) || (stem && t.includes(`"${stem}"`))) for (const cls of classesOfFile(f)) found.add(cls);
      }
      for (const cls of found) add(cls, `name: ${file}`);
      if (found.size > 0) entry.name.push({ name: file, classes: found.size });
    }
    // a non-C# file is first reached by name; its whole folder (every class of a broad folder such as Teams) only when no
    // test names it
    const folder = primary.startsWith(SRC) ? /^([^/]+)\//.exec(primary.slice(SRC.length)) : null;
    if (folder && (isCs || entry.name.length === 0)) {
      const prefix = `${TEST_PROJECT}${folder[1]}/`;
      const found = new Set();
      for (const f of testFiles) if (f.startsWith(prefix)) for (const cls of classesOfFile(f)) found.add(cls);
      for (const cls of found) add(cls, `namespace: ${folder[1]}`);
      if (found.size > 0) entry.namespace.push({ name: folder[1], classes: found.size });
    }
    if (entry.type.length > 0) entry.how = 'type';
    else if (entry.namespace.length > 0) entry.how = 'namespace';
    else if (entry.name.length > 0) entry.how = 'name';
    else {
      out.all = true;
      out.why.push(`no related tests for ${primary}`);
    }
    out.unmapped.push(entry);
    out.unknown.push(primary);
  };

  // A C# file covered by more than WIDE_COVER classes: the covering classes whose test file names a type the file declares
  // (whole word), plus the existing <Segment>Tests class for each dot-separated part of the file name (BusEngine.KillSwitch.cs
  // -> BusEngineTests, KillSwitchTests). Returns null when that finds nothing, so every covering class is kept.
  const narrowWide = (q, covering, fromBase) => {
    let source = null;
    try {
      source = readSource ? readSource(q, fromBase) : null;
    } catch {
      source = null;
    }
    const file = baseName(q).replace(/\.cs$/, '');
    let types = typeof source === 'string' ? typesIn(source) : [];
    if (types.length === 0) types = [file.split('.')[0]];
    const covered = new Set(covering);
    const picked = new Set();
    for (const t of types) {
      const re = new RegExp(`\\b${escapeRe(t)}\\b`);
      for (const f of testFiles) {
        if (re.test(text(f))) for (const cls of classesOfFile(f)) if (covered.has(cls)) picked.add(cls);
      }
    }
    const own = new Set(file.split('.').map((s) => `${s}Tests`));
    for (const cls of knownClasses()) if (own.has(cls.slice(cls.lastIndexOf('.') + 1))) picked.add(cls);
    return picked.size > 0 ? [...picked] : null;
  };

  const coreRule = (primary, lookups, fromBase) => {
    const hit = lookups.filter((q) => Object.prototype.hasOwnProperty.call(map.files, q));
    if (hit.length > 0) {
      for (const q of hit) {
        const covering = map.files[q];
        const narrowed = q.endsWith('.cs') && covering.length > WIDE_COVER ? narrowWide(q, covering, q === primary ? fromBase : true) : null;
        if (narrowed === null) {
          for (const cls of covering) add(cls, `covers ${q}`);
        } else {
          for (const cls of narrowed) add(cls, `covers ${q} (names its types)`);
          out.narrowed.push(q);
          out.narrowedLines.push(
            `${q}: covered by ${covering.length} classes, ran ${narrowed.length} that name its types; the rest run at release`,
          );
        }
      }
      return;
    }
    unmappedRule(primary, fromBase);
  };

  for (const c of changes) {
    for (const r of FOLDER_READERS) {
      if (paths(c).some(r.test)) for (const cls of r.classes) add(cls, r.why);
    }
  }

  for (const c of changes) {
    const p = c.path;
    if (p.startsWith(TESTS)) {
      if (p === 'core/tests/coverage-map.json') {
        // exempt: only the always-run set
      } else if (!p.endsWith('.cs')) {
        out.all = true;
        out.why.push(`test support file changed: ${p}`);
      } else {
        const declared = c.status === 'D' ? [] : classesOfFile(p);
        const shortNames = new Set(declared.map((cls) => cls.slice(cls.lastIndexOf('.') + 1)));
        // a deleted file cannot be read: its file name stands for the type it declared
        const types = c.status === 'D' ? [baseName(p).replace(/\.cs$/, '')] : typesIn(text(p));
        const helpers = types.filter((t) => !shortNames.has(t));
        for (const cls of declared) add(cls, `changed test file ${p}`);
        let used = false;
        for (const t of helpers) {
          const users = usersOf(t, p);
          if (users.length > 0) used = true;
          for (const cls of users) add(cls, `uses ${t}`);
        }
        if (declared.length === 0 && !used && c.status !== 'D') {
          out.all = true;
          out.why.push(`test helper with no users found: ${p}`);
        }
      }
    } else if (isCore(p)) {
      coreRule(p, paths(c).filter(isCore), c.status === 'D');
      if (c.oldPath && isCore(c.oldPath) && !Object.prototype.hasOwnProperty.call(map.files, c.oldPath)) {
        // the old path's own types and folder: its text is only at the base
        coreRule(c.oldPath, [c.oldPath], true);
      }
      continue;
    } else {
      // outside core: tests that read the file by name, under its new name or (renamed) its old one
      for (const name of new Set(paths(c).filter((q) => !isCore(q)).map(baseName))) {
        for (const f of testFiles) {
          if (text(f).includes(name)) for (const cls of classesOfFile(f)) add(cls, `mentions ${name}`);
        }
      }
    }
    // a rename out of the source tree still owes the old path's classes
    if (c.oldPath && isCore(c.oldPath)) coreRule(c.oldPath, [c.oldPath], true);
  }
  return finish(out, map, base, add);
}

// What -Changed always prints about the map and about the changed core files it does not know:
//   mapLine       `coverage map: built on <8 chars>, <date> (<n> day(s) old)`; the age is counted to base.now (else the base date)
//   unmappedLines `<n> changed core files not in the map: <k> by type names, <m> by namespace, <j> fell back to all`,
//                 then one line per file saying how it was resolved. A file is counted by the first rule that found
//                 tests: type names, else namespace (a non-C# file named by a test counts as namespace too).
//                 Empty when every changed core file is in the map.
function report(out, map, base) {
  const age = Math.floor((Date.parse(base.now ?? base.date) - Date.parse(map.date)) / DAY);
  const agoText = Number.isNaN(age) ? 'age unknown' : `${Math.max(0, age)} ${Math.max(0, age) === 1 ? 'day' : 'days'} old`;
  const date = Number.isNaN(Date.parse(map.date)) ? String(map.date) : String(map.date).slice(0, 10);
  out.mapAgeDays = Number.isNaN(age) ? null : Math.max(0, age);
  out.mapLine = `coverage map: built on ${String(map.commit).slice(0, 8)}, ${date} (${agoText})`;
  out.unmappedLines = [];
  if (out.unmapped.length === 0) return;
  const by = (how) => out.unmapped.filter((e) => e.how === how).length;
  const k = by('type');
  const m = by('namespace') + by('name');
  const j = by('all');
  const n = out.unmapped.length;
  out.unmappedLines.push(
    `${n} changed core ${n === 1 ? 'file' : 'files'} not in the map: ${k} by type names, ${m} by namespace, ${j} fell back to all`,
  );
  for (const e of out.unmapped) {
    const parts = [
      ...e.type.map((t) => `type ${t.name} (${t.classes} classes)`),
      ...e.namespace.map((t) => `namespace ${t.name} (${t.classes} classes)`),
      ...e.name.map((t) => `name ${t.name} (${t.classes} classes)`),
    ];
    out.unmappedLines.push(
      e.how === 'all' ? `  ${e.path}: fell back to all (no related tests for ${e.path})` : `  ${e.path}: ${parts.join('; ')}`,
    );
  }
}

function finish(out, map, base, add) {
  if (!out.all) {
    for (const cls of ALWAYS_RUN) add(cls, 'always run');
    for (const a of map.alwaysRun ?? []) add(a.class, `failed alone under coverage: ${a.reason}`);
    const n = out.classes.length;
    const chars = out.classes.reduce((sum, c) => sum + c.cls.length + CLASS_ARG_OVERHEAD, 0);
    if (chars > CLASS_ARGS_BUDGET) {
      out.all = true;
      out.why.push(`${n} classes take ${chars} characters of the core step's command line (limit ${CLASS_ARGS_BUDGET})`);
    } else if (Number.isFinite(map.classes) && map.classes > 0 && n > MAX_SHARE * map.classes) {
      out.all = true;
      out.why.push(`${n} of ${map.classes} classes selected (over ${Math.round(MAX_SHARE * 100)}%)`);
    }
  }
  if (out.all) out.classes = [];
  report(out, map, base);
  const days = (Date.parse(base.date) - Date.parse(map.date)) / DAY;
  if (Number.isNaN(days)) {
    out.stale = true;
    out.staleText =
      `coverage map is stale (the map date ${JSON.stringify(map.date)} or the base date ${JSON.stringify(base.date)} ` +
      'is not a date)';
  } else if (base.commitsSinceMap > 200 || days > 14) {
    const d = Math.max(0, Math.floor(days));
    out.stale = true;
    out.staleText =
      `coverage map is stale (built on ${String(map.commit).slice(0, 8)}, ${String(map.date).slice(0, 10)}; ` +
      `base is ${base.commitsSinceMap} commits and ${d} days later)`;
  }
  return out;
}
