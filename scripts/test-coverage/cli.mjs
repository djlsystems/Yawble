// Test selection CLI: `node scripts/test-coverage/cli.mjs select [--base <ref>] [--json]`.
// Reads the changes (base...working tree) from git and passes them to the selector with the coverage map.
// Without --base the base is found by findBase (origin/main, main, then the bundle's main); none of them: exit 2.
// The output starts with the base line: `base <sha8> (<baseFrom>): <n> commits, <m> changed files`.

import { execFileSync } from 'node:child_process';
import { readFileSync, readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import { select } from './select.mjs';
import { mapDue } from './map.mjs';

const MAP_PATH = 'core/tests/coverage-map.json';
// Shell files vitest related can follow (module types vitest resolves), the shell's configuration and manifests (a
// change runs the whole shell unit suite), and docs (no tests read them).
const SHELL_RELATED = /\.(ts|tsx|mts|cts|js|jsx|mjs|cjs|vue|json|css)$/i;
const SHELL_CONFIG = /^(package\.json|package-lock\.json|\.npmrc|tsconfig[^/]*\.json|(vite|vitest)[^/]*\.config\.[^/]+|eslint\.config\.[^/]+)$/i;
const SHELL_DOCS = /\.md$/i;

// The shell step for a change: `files` (relative to shell/) for vitest related, or `all` with the reasons when related
// cannot follow the change: configuration, a removed or renamed file, or a file type vitest does not import.
export function shellSelection(changes) {
  const files = [];
  const why = [];
  for (const c of changes) {
    const all = c.oldPath ? [c.path, c.oldPath] : [c.path];
    for (const p of all) {
      if (!p.startsWith('shell/')) continue;
      const name = p.slice(p.lastIndexOf('/') + 1);
      if (SHELL_CONFIG.test(name)) why.push(`shell configuration changed: ${p}`);
      else if (c.status === 'D' || p !== c.path) why.push(`shell file removed or renamed: ${p}`);
      else if (SHELL_RELATED.test(p)) files.push(p.slice('shell/'.length));
      else if (!SHELL_DOCS.test(p)) why.push(`shell file vitest related cannot follow: ${p}`);
    }
  }
  return why.length > 0 ? { all: true, why, files: [] } : { all: false, why, files };
}

// Parses `git diff --name-status -z` output. R and C records carry two paths; C becomes A of the new path.
export function parseNameStatusZ(text) {
  const parts = text.split('\0');
  const changes = [];
  let i = 0;
  while (i < parts.length) {
    const status = parts[i++];
    if (!status) continue;
    const letter = status[0];
    if (letter === 'R') {
      const oldPath = parts[i++];
      const p = parts[i++];
      changes.push({ status: 'R', path: p, oldPath });
    } else if (letter === 'C') {
      i++; // the copy source is unchanged
      changes.push({ status: 'A', path: parts[i++] });
    } else {
      const p = parts[i++];
      changes.push({ status: letter === 'D' ? 'D' : letter === 'A' ? 'A' : 'M', path: p });
    }
  }
  return changes;
}

// The e2e step for a change: mode 'skip' or 'specs' (`specs`, relative to shell/, are the ones to run), with the
// reasons; never every spec, which runs only at release (or with -Only e2e, without -Changed). Changed *.spec.ts files
// run. A change the specs depend on beyond them (a helper, fixture, seed or fake core under shell/tests/e2e that is not
// a *.spec.ts, the shell app, its configuration and build) is named in why with E2E_AT_RELEASE: alone it skips the
// step. A change in core or bridge alone skips e2e. A deleted spec has nothing to run.
const E2E_DIR = 'shell/tests/e2e/';
const E2E_SPEC = /\.spec\.ts$/i;
const E2E_HARMLESS = /\.md$/i;
export const E2E_AT_RELEASE = 'the e2e specs run at release (or -Only e2e)';
export function e2eSelection(changes) {
  const specs = [];
  const why = [];
  const allWhy = [];
  const note = (p, reason) => allWhy.push(`${reason}: ${p}; ${E2E_AT_RELEASE}`);
  const sorted = (list) => [...new Set(list)].sort();
  const classify = (p, live) => {
    // live: the file exists after the change.
    if (E2E_HARMLESS.test(p)) return;
    if (p.startsWith(E2E_DIR)) {
      if (E2E_SPEC.test(p)) {
        if (live) specs.push(p.slice('shell/'.length));
        else why.push(`e2e spec removed or renamed: ${p}`);
      } else note(p, 'e2e helper, fixture or seed changed');
    } else if (p.startsWith('shell/')) {
      if (p.startsWith('shell/tests/unit/') || p.startsWith('shell/.vitest/')) return;
      if (p.startsWith('shell/src/')) note(p, 'shell app code changed');
      else note(p, 'shell configuration, build or other file changed');
    }
    // core/ and bridge/ do not run the specs: a core-only change skips e2e (the full suite at release covers the launch).
  };
  for (const c of changes) {
    classify(c.path, c.status !== 'D');
    if (c.oldPath) classify(c.oldPath, false);
  }
  if (specs.length > 0) {
    const n = sorted(specs).length;
    const head = allWhy.length > 0 ? `the changed e2e spec files: ${n} spec(s)` : `only e2e spec files changed: ${n} spec(s)`;
    return { mode: 'specs', specs: sorted(specs), why: [head].concat(sorted(allWhy)) };
  }
  if (allWhy.length > 0) return { mode: 'skip', specs: [], why: sorted(why).concat(sorted(allWhy)) };
  return { mode: 'skip', specs: [], why: sorted(why).concat(['no changed file the e2e specs depend on']) };
}

function parseArgs(argv) {
  const opts = { cmd: argv[0], base: null, json: false };
  for (let i = 1; i < argv.length; i++) {
    if (argv[i] === '--json') opts.json = true;
    else if (argv[i] === '--base') opts.base = argv[++i];
    else if (argv[i].startsWith('--base=')) opts.base = argv[i].slice(7);
    else throw new Error(`unknown argument: ${argv[i]}`);
  }
  return opts;
}

// `cli.mjs due`: one JSON line {due, reason, text, days, commits} saying whether the map is due for a rebuild (map.mjs,
// mapDue), counted against HEAD and the current time. A map that cannot be read is due.
function dueVerb({ git, readFile, now }) {
  let map = null;
  try {
    map = JSON.parse(readFile(MAP_PATH));
  } catch {
    map = null;
  }
  let commitsBehind = null;
  if (map && map.commit) {
    try {
      commitsBehind = Number.parseInt(git(['rev-list', '--count', `${map.commit}..HEAD`]).trim(), 10);
    } catch {
      commitsBehind = null;
    }
  }
  const r = mapDue({ map, commitsBehind: Number.isFinite(commitsBehind) ? commitsBehind : null, now: now().toISOString() });
  return { exitCode: 0, stdout: `${JSON.stringify(r)}\n` };
}

export const NO_BASE_TEXT = 'no origin/main or main here: pass -Base <sha> (the base commit your card names)';

// The base without --base: the merge base of HEAD and origin/main when it resolves, else of HEAD and a local main, else
// (a member's clone, which has neither) of HEAD and the main branch fetched from the team's bundle
// ($YAWBLE_TEAM_BUNDLE). { base, baseFrom } or { error } (the caller exits 2). baseFrom: origin/main | main |
// bundle main | --base.
export function findBase(given, git, env = {}) {
  if (given) return { base: String(given).trim(), baseFrom: '--base' };
  const resolves = (ref) => {
    try {
      return git(['rev-parse', '--verify', '--quiet', `${ref}^{commit}`]).trim() !== '';
    } catch (e) {
      // A missing ref fails quietly; git saying something (not a repository) is a git failure.
      if (String(e?.stderr ?? '').trim()) throw e;
      return false;
    }
  };
  for (const ref of ['origin/main', 'main']) {
    if (resolves(ref)) return { base: git(['merge-base', 'HEAD', ref]).trim(), baseFrom: ref };
  }
  const bundle = env.YAWBLE_TEAM_BUNDLE;
  if (!bundle) return { error: NO_BASE_TEXT };
  try {
    // --quiet: git's "From <bundle>" goes to stderr, which a PowerShell 5.1 redirect shows as an error record.
    git(['fetch', '--quiet', '--no-tags', bundle, 'refs/heads/main']);
    return { base: git(['merge-base', 'HEAD', 'FETCH_HEAD']).trim(), baseFrom: 'bundle main' };
  } catch (e) {
    const msg = String(e?.stderr ?? '').trim() || e.message;
    return { error: `${NO_BASE_TEXT}; the bundle's main could not be fetched: ${msg}` };
  }
}

export function main(argv, { git, readFile, listFiles, now = () => new Date(), env = {} }) {
  if (argv[0] === 'due' && argv.length === 1) return dueVerb({ git, readFile, now });
  let opts;
  try {
    opts = parseArgs(argv);
    if (opts.cmd !== 'select') throw new Error('usage: cli.mjs select [--base <ref>] [--json]');
  } catch (e) {
    return { exitCode: 2, stdout: `${e.message}\n` };
  }

  try {
    const found = findBase(opts.base, git, env);
    if (found.error) return { exitCode: 2, stdout: `${found.error}\n` };
    const { base, baseFrom } = found;
    const changes = parseNameStatusZ(git(['diff', base, '--name-status', '-z']));
    const known = new Set(changes.map((c) => c.path));
    for (const p of git(['ls-files', '--others', '--exclude-standard', '-z']).split('\0')) {
      if (p && !known.has(p)) changes.push({ status: 'A', path: p });
    }
    const baseDate = git(['show', '-s', '--format=%cI', base]).trim();
    let baseCommits = null;
    try {
      const n = Number.parseInt(git(['rev-list', '--count', `${base}..HEAD`]).trim(), 10);
      baseCommits = Number.isFinite(n) ? n : null;
    } catch {
      baseCommits = null;
    }
    const baseLine = `base ${base.slice(0, 8)} (${baseFrom}): ${baseCommits ?? '?'} commits, ${changes.length} changed files`;

    let map = null;
    try {
      map = JSON.parse(readFile(MAP_PATH));
      if (map === null || typeof map !== 'object' || typeof map.files !== 'object' || map.files === null) map = null;
    } catch {
      map = null;
    }

    let commitsSinceMap = 0;
    if (map) {
      try {
        const n = Number.parseInt(git(['rev-list', '--count', `${map.commit}..${base}`]).trim(), 10);
        commitsSinceMap = Number.isFinite(n) ? n : Infinity;
      } catch {
        commitsSinceMap = Infinity;
      }
    }

    const sel = select({
      changes,
      map,
      testFiles: listFiles(),
      readTestFile: readFile,
      // a changed core file's text: the working tree, or the base commit for a deleted file or a rename's old path
      readSource: (p, fromBase) => {
        try {
          return fromBase ? git(['show', `${base}:${p}`]) : readFile(p);
        } catch {
          return null;
        }
      },
      base: { commit: base, date: baseDate, commitsSinceMap, now: now().toISOString() },
    });

    const shell = shellSelection(changes);
    const shellFiles = shell.files;

    if (opts.json) {
      const result = {
        base,
        baseFrom,
        baseCommits,
        changedFiles: changes.length,
        baseLine,
        mapCommit: map ? map.commit : null,
        mapClasses: map && Number.isFinite(map.classes) ? map.classes : null,
        mapDate: map && map.date ? map.date : null,
        all: sel.all,
        why: sel.why,
        classes: sel.classes,
        stale: sel.stale,
        staleText: sel.staleText,
        unknown: sel.unknown,
        unmapped: sel.unmapped,
        mapLine: sel.mapLine,
        mapAgeDays: sel.mapAgeDays,
        unmappedLines: sel.unmappedLines,
        narrowed: sel.narrowed,
        narrowedLines: sel.narrowedLines,
        shellFiles,
        shellAll: shell.all,
        shellWhy: shell.why,
        e2e: e2eSelection(changes),
      };
      return { exitCode: 0, stdout: `${JSON.stringify(result, null, 2)}\n` };
    }

    const lines = [baseLine];
    if (sel.all) {
      for (const w of sel.why) lines.push(`all  ${w}`);
      lines.push('Selection: run all core tests');
    } else {
      for (const c of sel.classes) lines.push(`${c.cls}  ${c.why}`);
      lines.push(`Selection: ${sel.classes.length} test classes`);
    }
    lines.push(sel.mapLine);
    if (sel.stale) lines.push(sel.staleText);
    for (const l of sel.unmappedLines) lines.push(l);
    for (const l of sel.narrowedLines) lines.push(l);
    for (const w of shell.why) lines.push(`shell all  ${w}`);
    if (!shell.all) for (const f of shellFiles) lines.push(`shell related  ${f}`);
    const e2e = e2eSelection(changes);
    lines.push(`e2e ${e2e.mode}: ${e2e.why.join('; ')}`);
    return { exitCode: 0, stdout: `${lines.join('\n')}\n` };
  } catch (e) {
    const msg = String(e?.stderr ?? '').trim() || e.message;
    return { exitCode: 3, stdout: `git failed: ${msg}\n` };
  }
}

function listTestFiles(root) {
  const out = [];
  const walk = (dir) => {
    for (const e of readdirSync(path.join(root, dir), { withFileTypes: true })) {
      if (e.name === 'bin' || e.name === 'obj' || e.name === 'node_modules') continue;
      const rel = `${dir}/${e.name}`;
      if (e.isDirectory()) walk(rel);
      else if (e.name.endsWith('.cs')) out.push(rel);
    }
  };
  walk('core/tests');
  return out;
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const root = execFileSync('git', ['rev-parse', '--show-toplevel'], { encoding: 'utf8' }).trim();
  const r = main(process.argv.slice(2), {
    git: (args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', maxBuffer: 256 * 1024 * 1024 }),
    readFile: (p) => readFileSync(path.join(root, p), 'utf8'),
    listFiles: () => listTestFiles(root),
    now: () => new Date(),
    env: process.env,
  });
  process.stdout.write(r.stdout);
  process.exitCode = r.exitCode;
}
