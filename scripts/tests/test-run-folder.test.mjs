// The test-run folder: run.json, events.jsonl, summary.json, failed.json (scripts/test-run/runfolder.mjs).
// Pure file work in a temp folder; no test suite, no dotnet, no real run folder.
// Run: node --test scripts/tests/test-run-folder.test.mjs
import assert from 'node:assert/strict';
import { appendFileSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, test } from 'node:test';
import { appendEvent, endRun, failedTests, previousTotal, startRun, summarize } from '../test-run/runfolder.mjs';

const root = mkdtempSync(path.join(tmpdir(), 'yawble-run-folder-'));
after(() => rmSync(root, { recursive: true, force: true }));

const SHA = 'bcdd8180' + 'a'.repeat(32);
const at = (iso) => new Date(iso);
const read = (dir, file) => JSON.parse(readFileSync(path.join(dir, file), 'utf8'));

function newRun(repo, iso, suites = ['core']) {
  return startRun({ root, repo, commit: SHA, ref: 'main', suites, now: at(iso) });
}

function testEnd(cls, name, outcome, ms = 10, message) {
  return { type: 'test-end', class: cls, name, ms, outcome, ...(message ? { message } : {}) };
}

test('startRun names the folder <yyyyMMdd-HHmmss>-<repo>-<sha8>', () => {
  const dir = newRun('desktop', '2026-12-19T12:00:00Z');
  assert.equal(path.basename(dir), '20261219-120000-desktop-bcdd8180');
  assert.equal(path.dirname(dir), root);
});

test('run.json has schema 1, by defaults to manual, pid is process.pid', () => {
  const dir = newRun('desktop', '2026-12-19T12:01:00Z', ['build', 'core']);
  const run = read(dir, 'run.json');
  assert.equal(run.schema, 1);
  assert.equal(run.by, 'manual');
  assert.equal(run.pid, process.pid);
  assert.equal(run.repo, 'desktop');
  assert.equal(run.commit, SHA);
  assert.equal(run.ref, 'main');
  assert.deepEqual(run.suites, ['build', 'core']);
  assert.equal(run.startedAt, '2026-12-19T12:01:00.000Z');
  assert.equal(run.endedAt, null);
  assert.equal(run.exitCode, null);
  assert.equal(run.filter, null);
  assert.equal(run.only, null);
});

test('run.json carries the filter and the chosen steps when given', () => {
  const dir = startRun({ root, repo: 'desktop', commit: SHA, suites: ['core'], filter: 'A.B|C.D', only: ['core'], now: at('2026-12-19T12:01:30Z') });
  const run = read(dir, 'run.json');
  assert.equal(run.filter, 'A.B|C.D');
  assert.deepEqual(run.only, ['core']);
});

test('summarize totals per suite and per class', () => {
  const dir = newRun('desktop', '2026-12-19T12:02:00Z');
  appendEvent(dir, 'core', { type: 'suite-start', total: null, totalIsEstimate: false });
  appendEvent(dir, 'core', testEnd('A.One', 'A.One.t1', 'passed', 10));
  appendEvent(dir, 'core', testEnd('A.One', 'A.One.t2', 'failed', 20, 'boom'));
  appendEvent(dir, 'core', testEnd('B.Two', 'B.Two.t1', 'skipped', 0));
  appendEvent(dir, 'core', { type: 'suite-end', exitCode: 1, ms: 500, passed: 1, failed: 1, skipped: 1 });
  const core = summarize(dir).suites.core;
  assert.deepEqual(
    { passed: core.passed, failed: core.failed, skipped: core.skipped, total: core.total, ms: core.ms, exitCode: core.exitCode },
    { passed: 1, failed: 1, skipped: 1, total: 3, ms: 500, exitCode: 1 },
  );
  assert.deepEqual(core.classes['A.One'], { ms: 30, passed: 1, failed: 1, skipped: 0 });
  assert.deepEqual(core.classes['B.Two'], { ms: 0, passed: 0, failed: 0, skipped: 1 });
});

test('suite total: latest suite-total, else a non-estimate suite-start total, else the counted tests', () => {
  const dir = newRun('desktop', '2026-12-19T12:03:00Z', ['a', 'b', 'c']);
  appendEvent(dir, 'a', { type: 'suite-start', total: 100, totalIsEstimate: true });
  appendEvent(dir, 'a', testEnd('X', 'X.t', 'passed'));
  appendEvent(dir, 'a', { type: 'suite-total', total: 7, totalIsEstimate: false });
  appendEvent(dir, 'a', { type: 'suite-total', total: 9, totalIsEstimate: false });
  appendEvent(dir, 'b', { type: 'suite-start', total: 50, totalIsEstimate: false });
  appendEvent(dir, 'b', testEnd('X', 'X.t', 'passed'));
  appendEvent(dir, 'c', { type: 'suite-start', total: 50, totalIsEstimate: true });
  appendEvent(dir, 'c', testEnd('X', 'X.t', 'passed'));
  appendEvent(dir, 'c', testEnd('X', 'X.u', 'failed'));
  const { suites } = summarize(dir);
  assert.equal(suites.a.total, 9);
  assert.equal(suites.b.total, 50);
  assert.equal(suites.c.total, 2);
});

test('summarize skips a torn last line', () => {
  const dir = newRun('desktop', '2026-12-19T12:04:00Z');
  appendEvent(dir, 'core', testEnd('A', 'A.t1', 'passed'));
  appendFileSync(path.join(dir, 'events.jsonl'), '{"t":"2026-12-19T12:04:01.000Z","suite":"core","type":"test-en');
  const core = summarize(dir).suites.core;
  assert.equal(core.passed, 1);
  assert.equal(core.total, 1);
});

test('appendEvent stamps t and suite; suite-end with failures writes failed.json', () => {
  const dir = newRun('desktop', '2026-12-19T12:05:00Z');
  appendEvent(dir, 'core', testEnd('A', 'A.ok', 'passed'), at('2026-12-19T12:05:01Z'));
  assert.deepEqual(failedTests(dir, 'core'), []);
  appendEvent(dir, 'core', testEnd('A', 'A.bad', 'failed', 5, 'x'));
  appendEvent(dir, 'core', { type: 'suite-end', exitCode: 1, ms: 9, passed: 1, failed: 1, skipped: 0 });
  const first = JSON.parse(readFileSync(path.join(dir, 'events.jsonl'), 'utf8').split('\n')[0]);
  assert.equal(first.t, '2026-12-19T12:05:01.000Z');
  assert.equal(first.suite, 'core');
  assert.deepEqual(failedTests(dir, 'core'), ['A.bad']);
  assert.deepEqual(failedTests(dir, 'shell'), []);
});

test('endRun writes summary.json and sets exitCode', () => {
  const dir = newRun('desktop', '2026-12-19T12:06:00Z');
  appendEvent(dir, 'core', testEnd('A', 'A.t', 'passed'));
  endRun(dir, 0, at('2026-12-19T12:30:00Z'));
  const run = read(dir, 'run.json');
  assert.equal(run.endedAt, '2026-12-19T12:30:00.000Z');
  assert.equal(run.exitCode, 0);
  const summary = read(dir, 'summary.json');
  assert.equal(summary.schema, 1);
  assert.equal(summary.run.exitCode, 0);
  assert.equal(summary.suites.core.total, 1);
  assert.ok(existsSync(path.join(dir, 'summary.json')));
});

test('previousTotal reads the newest finished run of the same repo', () => {
  const own = mkdtempSync(path.join(tmpdir(), 'yawble-run-prev-'));
  try {
    const mk = (repo, iso, n, finish) => {
      const dir = startRun({ root: own, repo, commit: SHA, suites: ['core'], now: at(iso) });
      for (let i = 0; i < n; i++) appendEvent(dir, 'core', testEnd('A', `A.t${i}`, 'passed'));
      if (finish) endRun(dir, 0, at(iso));
      return dir;
    };
    assert.equal(previousTotal(own, 'desktop', 'core'), null);
    mk('desktop', '2026-12-19T10:00:00Z', 2, true);
    mk('desktop', '2026-12-19T11:00:00Z', 3, true);
    mk('desktop', '2026-12-19T12:00:00Z', 9, false);
    mk('cloud', '2026-12-19T13:00:00Z', 5, true);
    assert.equal(previousTotal(own, 'desktop', 'core'), 3);
    assert.equal(previousTotal(own, 'desktop', 'shell'), null);
    assert.equal(previousTotal(path.join(own, 'missing'), 'desktop', 'core'), null);
  } finally {
    rmSync(own, { recursive: true, force: true });
  }
});

test('previousTotal reads only finished runs with the same filter (none equals none)', () => {
  const own = mkdtempSync(path.join(tmpdir(), 'yawble-run-prev-filter-'));
  try {
    const mk = (iso, n, filter, finish = true) => {
      const dir = startRun({ root: own, repo: 'desktop', commit: SHA, suites: ['core'], filter, now: at(iso) });
      for (let i = 0; i < n; i++) appendEvent(dir, 'core', testEnd('A', `A.t${i}`, 'passed'));
      if (finish) endRun(dir, 0, at(iso));
      return dir;
    };
    mk('2026-12-19T10:00:00Z', 50, undefined);
    mk('2026-12-19T11:00:00Z', 2, 'A.B|C.D');
    mk('2026-12-19T11:30:00Z', 1, 'X.Y');
    // an unfinished run with a summary.json (written by hand) is still not finished
    const open = mk('2026-12-19T12:00:00Z', 7, undefined, false);
    writeFileSync(path.join(open, 'summary.json'), JSON.stringify({ suites: { core: { total: 7 } } }));
    assert.equal(previousTotal(own, 'desktop', 'core'), 50);
    assert.equal(previousTotal(own, 'desktop', 'core', null), 50);
    assert.equal(previousTotal(own, 'desktop', 'core', 'A.B|C.D'), 2);
    assert.equal(previousTotal(own, 'desktop', 'core', 'nothing like it'), null);
  } finally {
    rmSync(own, { recursive: true, force: true });
  }
});
