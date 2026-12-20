// Builds core/tests/coverage-map.json: runs each core test class alone under MTP coverage and maps source files to classes.
//
//   node scripts/test-coverage/build-map.mjs [--parallel <n>] [--classes <a,b,...>] [--out <map.json>] [--timeout-min <n>] [--force]
//
// Uncommitted changes to tracked files (the map itself aside) refuse the build; --force builds anyway. --check-clean
// makes only that check (exit 1 when it refuses).
// The test project must be built (Debug). Without --classes every class from `--list-tests` is run. With --classes only
// those run and the map goes to <run folder>/map-partial.json unless --out is given. Cobertura files and lines.json go to
// ~/yawble-runs/coverage/<commit8>/, never into the repository.
import { spawn, execFileSync } from 'node:child_process';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { readCobertura, buildMap, writeMap } from './map.mjs';

const PROJECT = 'core/tests/Yawble.Core.Tests';
const MAP_PATH = 'core/tests/coverage-map.json';
const TIMEOUT_MIN = 10;

// Test class of each name in `dotnet test --list-tests` output: the full name before the last '.', once '(args)' is stripped.
export function parseClasses(listing) {
  const classes = new Set();
  for (const raw of listing.split(/\r?\n/)) {
    if (!/^\s{2}\S/.test(raw)) continue;
    const name = raw.trim().replace(/\(.*$/, '');
    const dot = name.lastIndexOf('.');
    if (dot > 0) classes.add(name.slice(0, dot));
  }
  return [...classes].sort();
}

// Runs every class through run(cls) with at most `parallel` at once. run resolves { code, timedOut, files }.
// Results keep the order of `classes`; a non-zero exit or a timeout gives files null and the reason buildMap records.
export async function runAll(classes, parallel, run) {
  const results = new Array(classes.length);
  let next = 0;
  const worker = async () => {
    while (next < classes.length) {
      const i = next++;
      const cls = classes[i];
      let r;
      try {
        r = await run(cls);
      } catch (e) {
        results[i] = { cls, files: null, error: `failed alone: ${e && e.message ? e.message : e}` };
        continue;
      }
      if (r.timedOut) results[i] = { cls, files: null, error: 'timed out alone' };
      else if (r.code !== 0) results[i] = { cls, files: null, error: `failed alone: exit ${r.code}` };
      else if (!r.files) results[i] = { cls, files: null, error: r.reason ?? 'no coverage output' };
      else if (r.files.size === 0) results[i] = { cls, files: null, error: 'no covered source files' };
      else results[i] = { cls, files: r.files };
    }
  };
  const n = Math.max(1, Math.min(parallel, classes.length));
  await Promise.all(Array.from({ length: n }, worker));
  return results;
}

// Cobertura lists every instrumented file; only files with a covered line count, and generated obj/ files never do.
export function coveredOnly(files) {
  const out = new Map();
  for (const [file, set] of files) if (set.size > 0 && !file.includes('/obj/')) out.set(file, set);
  return out;
}

// The map names the commit it was built on, so uncommitted changes to tracked files (other than the map itself) refuse
// the build. `porcelain` is `git status --porcelain --untracked-files=no`; gives the refusal, or null when clean.
export function dirtyRefusal(porcelain) {
  const dirty = porcelain
    .split(/\r?\n/)
    .filter((l) => l.trim())
    .map((l) => l.slice(3))
    .filter((p) => p !== MAP_PATH);
  if (dirty.length === 0) return null;
  const shown = dirty.slice(0, 5).join(', ') + (dirty.length > 5 ? `, and ${dirty.length - 5} more` : '');
  return `the working tree has uncommitted changes (${shown}): the map would name a commit it was not built on. ` +
    'Commit or stash them, or pass --force (test-coverage-map.ps1 -Force).';
}

function runProcess(cmd, args, cwd, timeoutMs) {
  return new Promise((resolve) => {
    const child = spawn(cmd, args, { cwd, stdio: 'ignore', windowsHide: true });
    let timedOut = false;
    const timer = setTimeout(() => {
      timedOut = true;
      try {
        if (process.platform === 'win32') execFileSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
        else child.kill('SIGKILL');
      } catch {
        /* already gone */
      }
    }, timeoutMs);
    child.on('error', () => {
      clearTimeout(timer);
      resolve({ code: -1, timedOut });
    });
    child.on('close', (code) => {
      clearTimeout(timer);
      resolve({ code, timedOut });
    });
  });
}

function parseArgs(argv) {
  const o = { parallel: 4, classes: null, out: null, timeoutMin: TIMEOUT_MIN, force: false };
  for (let i = 0; i < argv.length; i++) {
    const a = argv[i];
    if (a === '--force') o.force = true;
    else if (a === '--check-clean') o.checkClean = true;
    else if (a === '--parallel') o.parallel = Number(argv[++i]);
    else if (a === '--classes') o.classes = argv[++i].split(',').map((s) => s.trim()).filter(Boolean);
    else if (a === '--out') o.out = argv[++i];
    else if (a === '--timeout-min') o.timeoutMin = Number(argv[++i]);
    else throw new Error(`unknown argument ${a}`);
  }
  if (!Number.isInteger(o.parallel) || o.parallel < 1) throw new Error('--parallel must be a positive integer');
  return o;
}

const git = (root, ...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8' }).trim();

async function main() {
  const o = parseArgs(process.argv.slice(2));
  const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..', '..');
  if (!o.force) {
    const status = execFileSync('git', ['status', '--porcelain', '--untracked-files=no'], { cwd: root, encoding: 'utf8' });
    const refusal = dirtyRefusal(status);
    if (refusal) throw new Error(`build-map: ${refusal}`);
  }
  if (o.checkClean) return;
  const commit = git(root, 'rev-parse', 'HEAD');
  const date = git(root, 'log', '-1', '--format=%cI');
  const runDir = path.join(os.homedir(), 'yawble-runs', 'coverage', commit.slice(0, 8));
  const coberturaDir = path.join(runDir, 'cobertura');
  fs.mkdirSync(coberturaDir, { recursive: true });

  let classes = o.classes;
  if (!classes) {
    const listing = execFileSync('dotnet', ['test', '--project', PROJECT, '-c', 'Debug', '--no-build', '--list-tests'], {
      cwd: root,
      encoding: 'utf8',
      maxBuffer: 1 << 28,
    });
    classes = parseClasses(listing);
  }
  if (classes.length === 0) throw new Error('no test classes found');

  const started = Date.now();
  const run = async (cls) => {
    const file = path.join(coberturaDir, cls.replace(/[^A-Za-z0-9._-]/g, '_') + '.cobertura.xml');
    fs.rmSync(file, { force: true });
    const args = ['test', '--project', PROJECT, '-c', 'Debug', '--no-build', '--filter-class', cls,
      '--coverage', '--coverage-output-format', 'cobertura', '--coverage-output', file];
    const r = await runProcess('dotnet', args, root, o.timeoutMin * 60 * 1000);
    if (r.timedOut || r.code !== 0) return { ...r, files: null };
    if (!fs.existsSync(file)) return { code: 0, timedOut: false, files: null, reason: 'no coverage output' };
    return { ...r, files: coveredOnly(readCobertura(fs.readFileSync(file, 'utf8'), root)) };
  };
  const perClass = await runAll(classes, o.parallel, run);

  const { map, lines } = buildMap({ commit, date, perClass });
  const out = o.out ?? (o.classes ? path.join(runDir, 'map-partial.json') : path.join(root, MAP_PATH));
  writeMap(map, out);
  fs.writeFileSync(path.join(runDir, 'lines.json'), JSON.stringify({ schema: 1, commit, lines }) + '\n');
  const minutes = ((Date.now() - started) / 60000).toFixed(1);
  console.log(`${map.classes} classes, ${Object.keys(map.files).length} files, ${map.alwaysRun.length} always-run, ${minutes} min`);
  console.log(`map: ${out}`);
  for (const a of map.alwaysRun) console.log(`always-run: ${a.class}: ${a.reason}`);
}

if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  main().catch((e) => {
    console.error(e.message);
    process.exit(1);
  });
}
