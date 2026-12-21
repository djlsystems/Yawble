// @vitest-environment happy-dom
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import HostRunDialog from '../../src/renderer/src/components/HostRunDialog.vue';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import { HOST_TASKS_RUN_REPORT, TASKS_RUN, type HostRunReport, type HostRunView } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The drill-in report of a host run (hostTasks.runReport): every section shows only when its data is there, running and
// ended runs, the log tail collapsed with a report and open without one, read only remotely. A fake core answers both reads.

const view = (over: Partial<HostRunView> = {}): HostRunView => ({
  runId: 59, task: 'test-ref', teamId: 'tm3', team: 'Yawble Ops', state: 'running', text: 'running',
  startedAt: '2026-12-05T10:00:00Z', endedAt: null, elapsedMs: 12 * 60_000, exitCode: null, killedBy: null, timedOut: false,
  values: null, requestedBy: 'Yawble Ops/Manager', deliverable: null, waitsFor: null,
  logPath: null, lines: ['building...', 'running tests'], failures: [], ...over,
});
const report = (over: Partial<HostRunReport> = {}): HostRunReport => ({
  runId: 59, task: 'test-ref', state: 'running', startedAt: '2026-12-05T10:00:00Z', endedAt: null, elapsedMs: 12 * 60_000, usualMs: null,
  steps: [], progress: null, summary: null, result: null, failures: [], resultsFile: null, logTail: 'tail line', ...over,
});

function fakeCore(v: HostRunView, r: HostRunReport | 'error') {
  const calls: string[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: (async (method: string) => {
      calls.push(method);
      if (method === TASKS_RUN) return v as any;
      if (method === HOST_TASKS_RUN_REPORT) { if (r === 'error') throw new Error('unknown method'); return r as any; }
      throw new Error(`unexpected ${method}`);
    }) as YawbleApi['call'],
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

let w: VueWrapper | null = null;
async function open(v: HostRunView, r: HostRunReport | 'error') {
  const c = fakeCore(v, r);
  w = mount(HostRunDialog, { props: { api: c.api, runId: 59 }, attachTo: document.body });
  await flushPromises();
  return c;
}
const q = (sel: string) => document.body.querySelector(sel);
const all = (sel: string) => [...document.body.querySelectorAll(sel)];

beforeEach(() => { vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'] }); });
afterEach(() => { w?.unmount(); w = null; remoteAccess.value = 'full'; vi.useRealTimers(); document.body.innerHTML = ''; });

describe('the report pane of a host run', () => {
  it('no report (an older core): today\'s view, with the log open and no pane', async () => {
    await open(view({ failures: ['Failed A.B'] }), 'error');
    expect(q('[data-test="host-run-report"]')).toBeNull();
    expect(q('[data-test="host-run-log-section"]')).toBeNull();
    expect(q('[data-test="host-run-log"]')!.textContent).toBe('building...\nrunning tests');
    expect(q('[data-test="host-run-failures"]')).not.toBeNull();
    expect(q('[data-test="host-run-error"]')).toBeNull();
  });

  it('a report with nothing in it: the plain elapsed time, no other section, the log collapsed', async () => {
    await open(view(), report());
    expect(q('[data-test="host-run-report"]')).not.toBeNull();
    expect(q('[data-test="host-run-plain-elapsed"]')!.textContent).toBe('running for 12m 00s');
    for (const s of ['progress', 'usual', 'summary', 'result', 'steps', 'report-failures']) expect(q(`[data-test="host-run-${s}"]`), s).toBeNull();
    const d = q('[data-test="host-run-log-section"]') as HTMLDetailsElement;
    expect(d.tagName).toBe('DETAILS');
    expect(d.open).toBe(false);
    expect(d.querySelector('[data-test="host-run-log"]')!.textContent).toBe('building...\nrunning tests');
  });

  it('the log tail of the report shows when the view has no lines', async () => {
    await open(view({ lines: [] }), report({ logTail: 'from the report' }));
    expect(q('[data-test="host-run-log"]')!.textContent).toBe('from the report');
  });

  it('a progress bar when progress is set, and it wins over the usual time', async () => {
    await open(view(), report({ progress: { done: 30, total: 120, unit: 'tests' }, usualMs: 15 * 60_000 }));
    expect(q('[data-test="host-run-progress"]')!.getAttribute('data-percent')).toBe('25');
    expect((q('.fill') as HTMLElement).style.width).toBe('25%');
    expect(q('[data-test="host-run-progress-text"]')!.textContent).toBe('30 of 120 tests');
    expect(q('[data-test="host-run-usual"]')).toBeNull();
    expect(q('[data-test="host-run-plain-elapsed"]')).toBeNull();
  });

  it('progress without a unit, and a total of 0, do not break', async () => {
    await open(view(), report({ progress: { done: 0, total: 0, unit: null } }));
    expect(q('[data-test="host-run-progress-text"]')!.textContent).toBe('0 of 0');
    expect(q('[data-test="host-run-progress"]')!.getAttribute('data-percent')).toBe('0');
  });

  it('elapsed against usual: "12m 00s of usually 15m 00s" while it goes', async () => {
    await open(view(), report({ usualMs: 15 * 60_000 }));
    expect(q('[data-test="host-run-usual-text"]')!.textContent).toBe('12m 00s of usually 15m 00s');
    expect(q('[data-test="host-run-usual"]')!.getAttribute('data-percent')).toBe('80');
  });

  it('an ended run: "took" once (in the header), the usual time without a part-filled bar', async () => {
    await open(view({ state: 'done', text: 'exit 0', exitCode: 0, endedAt: '2026-12-05T10:12:00Z' }), report({ state: 'done', usualMs: 15 * 60_000 }));
    expect(q('[data-test="host-run-elapsed"]')!.textContent).toBe('took 12m 00s');
    expect(q('[data-test="host-run-usual-text"]')!.textContent).toBe('usually 15m 00s');
    expect(q('[data-test="host-run-usual"] .bar')).toBeNull();
    expect(q('[data-test="host-run-usual"]')!.getAttribute('data-percent')).toBe('100');
    expect(q('[role="progressbar"]')).toBeNull();
    expect(document.body.textContent!.match(/took /g)).toHaveLength(1);
  });

  it('an ended run with no usual time and no progress: no second "took" from the pane', async () => {
    await open(view({ state: 'done', text: 'exit 0', exitCode: 0, endedAt: '2026-12-05T10:12:00Z' }), report({ state: 'done' }));
    expect(q('[data-test="host-run-plain-elapsed"]')).toBeNull();
    expect(document.body.textContent!.match(/took /g)).toHaveLength(1);
  });

  it('every count in the pane has a thousands separator: progress, passed, failed, skipped and the failures count', async () => {
    await open(view({ state: 'done', text: 'exit 1', exitCode: 1, endedAt: '2026-12-05T10:12:00Z' }), report({
      state: 'done', progress: { done: 1412, total: 2380, unit: 'tests' },
      result: { outcome: 'failed', passed: 2376, failed: 1004, skipped: 1200 },
      failures: Array.from({ length: 1004 }, (_, i) => `Failed T${i}`),
    }));
    expect(q('[data-test="host-run-progress-text"]')!.textContent).toBe('1,412 of 2,380 tests');
    expect(q('[data-test="host-run-passed"]')!.textContent).toBe('2,376 passed');
    expect(q('[data-test="host-run-failed"]')!.textContent).toBe('1,004 failed');
    expect(q('[data-test="host-run-skipped"]')!.textContent).toBe('1,200 skipped');
    expect(q('[data-test="host-run-report-failures"] h3')!.textContent).toBe('Failures (1,004)');
  });

  it('a failed run: the header state and the outcome are both the bad (red) tone', async () => {
    await open(view({ state: 'done', text: 'exit 1', exitCode: 1, endedAt: '2026-12-05T10:12:00Z' }), report({
      state: 'done', result: { outcome: 'failed', passed: 1, failed: 1, skipped: 0 },
    }));
    expect(q('[data-test="host-run-state"]')!.classList.contains('bad')).toBe(true);
    expect(q('[data-test="host-run-outcome"]')!.classList.contains('bad')).toBe(true);
    const dialog = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunDialog.vue'), 'utf8');
    const pane = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunReport.vue'), 'utf8');
    expect(dialog.slice(dialog.indexOf('<style'))).toMatch(/\.bad \{ color: var\(--bad\); \}/);
    expect(pane.slice(pane.indexOf('<style'))).toMatch(/\.bad \{ color: var\(--bad\); \}/);
  });

  it('the running step of a running run is marked: a dot, "running" and the running class; finished steps are not', async () => {
    vi.setSystemTime(new Date('2026-12-05T10:05:30Z'));
    await open(view(), report({ steps: [
      { name: 'build', startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:02:00Z', durationMs: 120_000 },
      { name: 'test', startedAt: '2026-12-05T10:02:00Z', endedAt: null, durationMs: null },
    ] }));
    const rows = all('[data-test="host-run-step"]');
    expect(rows[0]!.classList.contains('running')).toBe(false);
    expect(rows[0]!.querySelector('[data-test="host-run-step-dot"]')).toBeNull();
    expect(rows[0]!.querySelector('[data-test="host-run-step-running"]')).toBeNull();
    expect(rows[1]!.classList.contains('running')).toBe(true);
    expect(rows[1]!.querySelector('[data-test="host-run-step-dot"]')).not.toBeNull();
    expect(rows[1]!.querySelector('[data-test="host-run-step-running"]')!.textContent).toBe('running');
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunReport.vue'), 'utf8');
    const css = src.slice(src.indexOf('<style'));
    expect(css).toMatch(/\.steps li\.running \.sname \{ font-weight: 600; \}/);
    expect(css).toMatch(/\.dot \{[^}]*background: var\(--accent\)/);
  });

  it('an ended run with a step that never ended: not marked as running', async () => {
    await open(view({ state: 'stopped', text: 'stopped by you', endedAt: '2026-12-05T10:12:00Z' }), report({ state: 'stopped', steps: [
      { name: 'test', startedAt: '2026-12-05T10:02:00Z', endedAt: null, durationMs: null },
    ] }));
    expect(q('[data-test="host-run-step"]')!.classList.contains('running')).toBe(false);
    expect(q('[data-test="host-run-step-running"]')).toBeNull();
  });

  it('a failure message keeps its newlines: its own pre-wrap block that wraps anywhere', async () => {
    const message = 'Assert.Equal() Failure\nExpected: 1\nActual:   2';
    await open(view({ state: 'done', text: 'exit 1', exitCode: 1 }), report({
      state: 'done', resultsFile: { format: 'trx', passed: 0, failed: 1, skipped: 0, failures: [{ name: 'Suite.T', message }] },
    }));
    const m = q('[data-test="host-run-report-failure-message"]')!;
    expect(m.textContent).toBe(message);
    expect(m.classList.contains('fmsg')).toBe(true);
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunReport.vue'), 'utf8');
    expect(src.slice(src.indexOf('<style'))).toMatch(/\.fmsg \{[^}]*white-space: pre-wrap;[^}]*overflow-wrap: anywhere/);
  });

  it('steps with durations; a running step counts on from its start', async () => {
    vi.setSystemTime(new Date('2026-12-05T10:05:30Z'));
    await open(view(), report({ steps: [
      { name: 'build', startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:02:00Z', durationMs: 120_000 },
      { name: 'test', startedAt: '2026-12-05T10:02:00Z', endedAt: null, durationMs: null },
    ] }));
    const rows = all('[data-test="host-run-step"]');
    expect(rows.map((r) => r.querySelector('.sname')!.textContent)).toEqual(['build', 'test']);
    expect(rows[0]!.querySelector('[data-test="host-run-step-time"]')!.textContent).toBe('2m 00s');
    expect(rows[1]!.getAttribute('data-running')).toBe('true');
    expect(rows[1]!.querySelector('[data-test="host-run-step-time"]')!.textContent).toBe('3m 30s');
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(all('[data-test="host-run-step-time"]')[1]!.textContent).toBe('3m 32s');
  });

  it('summary and result from the log, with failures from the report when there is no result file', async () => {
    await open(view({ state: 'done', text: 'exit 1' }), report({
      state: 'done', summary: 'Tests failed: 2 of 100',
      result: { outcome: 'failed', passed: 97, failed: 2, skipped: 1 }, failures: ['Failed A.B', 'Failed C.D'],
    }));
    expect(q('[data-test="host-run-summary"]')!.textContent).toBe('Tests failed: 2 of 100');
    expect(q('[data-test="host-run-outcome"]')!.textContent).toBe('failed');
    expect(q('[data-test="host-run-passed"]')!.textContent).toBe('97 passed');
    expect(q('[data-test="host-run-failed"]')!.textContent).toBe('2 failed');
    expect(q('[data-test="host-run-skipped"]')!.textContent).toBe('1 skipped');
    expect(q('[data-test="host-run-format"]')).toBeNull();
    expect(all('[data-test="host-run-report-failure-name"]').map((e) => e.textContent)).toEqual(['Failed A.B', 'Failed C.D']);
    expect(q('[data-test="host-run-report-failure-message"]')).toBeNull();
    expect(q('[data-test="host-run-failures"]')).toBeNull(); // the pane lists them once
  });

  it('a result with null counts shows only the outcome', async () => {
    await open(view({ state: 'done' }), report({ state: 'done', result: { outcome: 'passed', passed: null, failed: null, skipped: null } }));
    expect(q('[data-test="host-run-outcome"]')!.textContent).toBe('passed');
    expect(q('[data-test="host-run-passed"]')).toBeNull();
    expect(q('[data-test="host-run-failed"]')).toBeNull();
  });

  it('the results file wins: its counts, and each failure with its message', async () => {
    await open(view({ state: 'done' }), report({
      state: 'done', result: { outcome: 'failed', passed: 1, failed: 1, skipped: 0 }, failures: ['from the log'],
      resultsFile: { format: 'trx', passed: 40, failed: 1, skipped: 2, failures: [{ name: 'Suite.Test1', message: 'Expected 1 but was 2' }] },
    }));
    expect(q('[data-test="host-run-passed"]')!.textContent).toBe('40 passed');
    expect(q('[data-test="host-run-format"]')!.textContent).toBe('(trx results file)');
    expect(all('[data-test="host-run-report-failure-name"]').map((e) => e.textContent)).toEqual(['Suite.Test1']);
    expect(q('[data-test="host-run-report-failure-message"]')!.textContent).toBe('Expected 1 but was 2');
    expect(document.body.textContent).not.toContain('from the log');
  });

  it('the program\'s text is plain text, never markup', async () => {
    const evil = '<img src=x onerror="window.__pwned=1">';
    await open(view({ state: 'done' }), report({ state: 'done', summary: evil, steps: [{ name: evil, startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:01:00Z', durationMs: 60_000 }],
      resultsFile: { format: 'junit', passed: 0, failed: 1, skipped: 0, failures: [{ name: evil, message: evil }] } }));
    expect(q('[data-test="host-run-report"]')!.querySelector('img')).toBeNull();
    expect(q('[data-test="host-run-summary"]')!.textContent).toBe(evil);
  });

  it('a read-only remote view sees the report and has no action buttons', async () => {
    remoteAccess.value = 'read';
    await open(view(), report({ summary: 'ok' }));
    expect(q('[data-test="host-run-summary"]')).not.toBeNull();
    expect(q('[data-test="host-run-stop"]')).toBeNull();
    expect(q('[data-test="host-run-anyway"]')).toBeNull();
  });

  it('phone and desktop width: the same markup at 375 and 1280, every section a wrapping block', async () => {
    const full = report({
      state: 'done', summary: 'Tests failed', progress: { done: 1, total: 2, unit: 'tests' },
      steps: [{ name: 'a-very-long-step-name-'.repeat(8), startedAt: '2026-12-05T10:00:00Z', endedAt: '2026-12-05T10:01:00Z', durationMs: 60_000 }],
      resultsFile: { format: 'trx', passed: 1, failed: 1, skipped: 0, failures: [{ name: 'N.'.repeat(60), message: 'm'.repeat(300) }] },
    });
    const shapes: string[] = [];
    for (const width of [375, 1280]) {
      (window as any).innerWidth = width;
      await open(view({ state: 'done' }), full);
      shapes.push(all('[data-test^="host-run-"]').map((e) => e.getAttribute('data-test')).join(','));
      for (const sel of ['.hrr', '.prog', '.result', '.steps', '.failures']) expect(q(sel), `${sel} at ${width}`).not.toBeNull();
      w?.unmount(); w = null; document.body.innerHTML = '';
    }
    expect(shapes[0]).toBe(shapes[1]);
  });

  it('the pane styles: a wrapping layout under 760px and theme variables only, so light and dark both read', () => {
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/HostRunReport.vue'), 'utf8');
    const css = src.slice(src.indexOf('<style'));
    expect(css).toContain('@media (max-width: 759.98px)');
    expect(css).toMatch(/\.bar \{ flex-basis: 100%; \}/);
    expect(css).toMatch(/\.steps li \{ overflow-wrap: anywhere; \}/);
    expect(css).toMatch(/\.failures ul \{[^}]*overflow-wrap: anywhere/);
    expect(css).toMatch(/\.result \{[^}]*flex-wrap: wrap/);
    expect(css).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(|hsla?\(/);
    for (const v of ['--line', '--accent', '--bad', '--ok', '--muted', '--code-bg']) expect(css).toContain(`var(${v})`);
  });

  it('a running run reads the report again on every poll', async () => {
    const c = await open(view(), report());
    vi.advanceTimersByTime(2_000);
    await flushPromises();
    expect(c.calls.filter((m) => m === HOST_TASKS_RUN_REPORT).length).toBe(2);
  });
});
