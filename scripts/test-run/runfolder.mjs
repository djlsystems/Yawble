// The test-run folder: one folder per run holding run.json, events.jsonl, summary.json and failed.json.
// Plain file work, no dependencies. Every writer here is synchronous so a killed process leaves whole lines.
import { appendFileSync, existsSync, mkdirSync, readdirSync, readFileSync, writeFileSync } from 'node:fs';
import { homedir } from 'node:os';
import { join } from 'node:path';

export function defaultRoot() {
  return process.env.YAWBLE_TEST_RUNS ?? join(homedir(), 'yawble-runs', 'test-runs');
}

const stamp = (d) => d.toISOString().replace(/[-:]/g, '').replace(/\.\d+Z$/, '').replace('T', '-');
const readJson = (file) => JSON.parse(readFileSync(file, 'utf8'));

// Creates the run folder, writes run.json and returns the folder path. pid is the process that owns the run. filter:
// the run ran only the tests it names (null: every test of its suites); only: the steps chosen by name (null: all).
export function startRun({
  root = defaultRoot(), repo, commit, ref = null, by = 'manual', suites, pid = process.pid, filter = null, only = null,
  now = new Date(),
}) {
  const base = `${stamp(now)}-${repo}-${commit.slice(0, 8)}`;
  let dir = join(root, base);
  for (let n = 2; existsSync(dir); n++) dir = join(root, `${base}-${n}`);
  mkdirSync(dir, { recursive: true });
  const run = {
    schema: 1, repo, commit, ref, by, pid, suites, filter: filter ?? null, only: only ?? null,
    startedAt: now.toISOString(), endedAt: null, exitCode: null,
  };
  writeFileSync(join(dir, 'run.json'), JSON.stringify(run, null, 2));
  return dir;
}

// Appends one event line. A suite-end event with failures also records the failed test names in failed.json.
export function appendEvent(dir, suite, event, now = new Date()) {
  appendFileSync(join(dir, 'events.jsonl'), `${JSON.stringify({ t: now.toISOString(), suite, ...event })}\n`);
  if (event.type !== 'suite-end') return;
  const failed = readEvents(dir)
    .filter((e) => e.suite === suite && e.type === 'test-end' && e.outcome === 'failed')
    .map((e) => e.name);
  if (failed.length === 0) return;
  const file = join(dir, 'failed.json');
  const all = existsSync(file) ? readJson(file) : {};
  all[suite] = failed;
  writeFileSync(file, JSON.stringify(all, null, 2));
}

// Every event of the run, in order; a torn or garbled line is skipped.
export function readEvents(dir) {
  const file = join(dir, 'events.jsonl');
  if (!existsSync(file)) return [];
  const events = [];
  for (const line of readFileSync(file, 'utf8').split('\n')) {
    if (!line.trim()) continue;
    try {
      events.push(JSON.parse(line));
    } catch {
      // a torn or garbled line is skipped
    }
  }
  return events;
}

export function summarize(dir) {
  const run = readJson(join(dir, 'run.json'));
  const suites = {};
  for (const e of readEvents(dir)) {
    const s = (suites[e.suite] ??= {
      start: null, total: null, end: null, tests: 0, passed: 0, failed: 0, skipped: 0, classes: {}, classEnds: {},
    });
    if (e.type === 'suite-start') s.start = e;
    else if (e.type === 'suite-total') s.total = e.total;
    else if (e.type === 'suite-end') s.end = e;
    else if (e.type === 'class-end') s.classEnds[e.class] = e;
    else if (e.type === 'test-end') {
      const c = (s.classes[e.class] ??= { ms: 0, passed: 0, failed: 0, skipped: 0 });
      c.ms += e.ms ?? 0;
      if (e.outcome in c) c[e.outcome]++;
      if (e.outcome in s) s[e.outcome]++;
      s.tests++;
    }
  }
  const out = {};
  for (const [name, s] of Object.entries(suites)) {
    for (const [cls, ce] of Object.entries(s.classEnds)) {
      const c = (s.classes[cls] ??= { ms: 0, passed: ce.passed ?? 0, failed: ce.failed ?? 0, skipped: ce.skipped ?? 0 });
      if (ce.ms != null) c.ms = ce.ms;
    }
    const counts = s.tests > 0 || !s.end ? s : s.end;
    const passed = counts.passed ?? 0;
    const failed = counts.failed ?? 0;
    const skipped = counts.skipped ?? 0;
    const counted = passed + failed + skipped;
    let total = counted;
    if (s.total != null) total = s.total;
    else if (s.start && s.start.total != null && !s.start.totalIsEstimate) total = s.start.total;
    out[name] = {
      ms: s.end?.ms ?? null, exitCode: s.end?.exitCode ?? null, passed, failed, skipped, total, classes: s.classes,
    };
  }
  return { schema: 1, run, suites: out };
}

// Closes the run: stamps run.json and writes summary.json.
export function endRun(dir, exitCode, now = new Date()) {
  const file = join(dir, 'run.json');
  const run = { ...readJson(file), endedAt: now.toISOString(), exitCode };
  writeFileSync(file, JSON.stringify(run, null, 2));
  writeFileSync(join(dir, 'summary.json'), JSON.stringify(summarize(dir), null, 2));
}

export function failedTests(dir, suite) {
  const file = join(dir, 'failed.json');
  if (!existsSync(file)) return [];
  try {
    return readJson(file)[suite] ?? [];
  } catch {
    return [];
  }
}

// The suite total of the newest finished run (endedAt set) of this repo with the same filter (none equals none), or
// null.
export function previousTotal(root, repo, suite, filter = null) {
  if (!existsSync(root)) return null;
  const names = readdirSync(root).sort().reverse();
  for (const name of names) {
    try {
      const run = readJson(join(root, name, 'run.json'));
      if (run.repo !== repo || run.endedAt == null || (run.filter ?? null) !== (filter ?? null)) continue;
      const total = readJson(join(root, name, 'summary.json')).suites?.[suite]?.total;
      if (typeof total === 'number') return total;
    } catch {
      // an unfinished or unreadable run is skipped
    }
  }
  return null;
}
