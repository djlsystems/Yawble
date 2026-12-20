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

export function select({ changes, map, testFiles, readTestFile, base }) {
  const out = { all: false, why: [], classes: [], stale: false, staleText: null, unknown: [] };
  if (map === null || map === undefined) {
    out.all = true;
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

  // Rules 4-6 for source paths: `primary` is looked up; `lookups` are the paths tried in the map.
  const coreRule = (primary, lookups) => {
    const hit = lookups.filter((q) => Object.prototype.hasOwnProperty.call(map.files, q));
    if (hit.length > 0) {
      for (const q of hit) for (const cls of map.files[q]) add(cls, `covers ${q}`);
      return;
    }
    const folder = primary.startsWith(SRC) ? /^([^/]+)\//.exec(primary.slice(SRC.length)) : null;
    if (folder && primary.endsWith('.cs')) {
      const prefix = `${TEST_PROJECT}${folder[1]}/`;
      const found = [];
      for (const f of testFiles) if (f.startsWith(prefix)) found.push(...classesOfFile(f));
      if (found.length > 0) {
        for (const cls of found) add(cls, `not in the map; same-name test folder ${folder[1]}`);
        out.unknown.push(primary);
        return;
      }
    }
    out.all = true;
    out.why.push(`not in the map: ${primary}`);
  };

  // Test classes in files other than `self` whose text names the type as a whole word.
  const usersOf = (type, self) => {
    const re = new RegExp(`\\b${escapeRe(type)}\\b`);
    const users = [];
    for (const f of testFiles) if (f !== self && re.test(text(f))) users.push(...classesOfFile(f));
    return users;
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
      coreRule(p, paths(c).filter(isCore));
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
    if (c.oldPath && isCore(c.oldPath)) coreRule(c.oldPath, [c.oldPath]);
  }
  return finish(out, map, base, add);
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
