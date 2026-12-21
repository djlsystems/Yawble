// @vitest-environment happy-dom
// The Test runs list: one row per ended run, newest first, with the "reused" marker only when the core says it, and Run anyway.
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import { openRunId } from '../../src/renderer/src/hostRuns';
import { afterEach, describe, expect, it } from 'vitest';
import TestRunsList from '../../src/renderer/src/components/TestRunsList.vue';
import { applyRemoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TestRunRow } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answers: Record<string, (p: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api = {
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      const a = answers[method];
      if (!a) throw new Error(`unexpected ${method}`);
      return a(params);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

const row = (n: number, extra: Partial<TestRunRow> = {}): TestRunRow => ({
  id: `ENG-T${n}`, run: `ENG-T${n}`, task: 'core-tests', teamId: 'tm3', state: 'done', startedAt: '2026-12-20T10:00:00Z', endedAt: '2026-12-20T10:01:05Z',
  commit: 'abcdef1234567890abcdef1234567890abcdef12', headAfter: null, definitionHash: null, filesHash: null, program: 'dotnet', exitCode: 0, timedOut: false,
  killedBy: null, outputBytes: 10, truncated: false, logPath: null, dirtyAfter: null, askId: null, requestedBy: null, missingEnv: null,
  deliverable: 'ENG-D29702', inputHash: 'h1', testedCommit: 'abcdef1234567890abcdef1234567890abcdef12', result: 'passed', durationMs: 65_000,
  testsPassed: 10, testsFailed: 0, ...extra,
} as unknown as TestRunRow);

const mountList = (api: YawbleApi, teamId: string | null = 'tm3') => mount(TestRunsList, { props: { api, teamId: teamId as any } });
afterEach(() => applyRemoteAccess('full'));

describe('Test runs list', () => {
  it('asks tasks.testRuns for the team and shows one row per run in the order given, with the seven columns', async () => {
    const { api, calls } = fakeApi({ 'tasks.testRuns': () => [row(12, { result: 'failed', durationMs: 42_000, deliverable: null }), row(11)] });
    const w = mountList(api);
    await flushPromises();
    expect(calls[0]).toEqual({ method: 'tasks.testRuns', params: { teamId: 'tm3', limit: 30 } });
    const rows = w.findAll('tbody tr');
    expect(rows.map((r) => r.attributes('data-test'))).toEqual(['test-run-ENG-T12', 'test-run-ENG-T11']);
    const cell = (i: number, k: string) => rows[i]!.find(`[data-test=test-run-${k}]`).text();
    expect(cell(0, 'number')).toBe('ENG-T12');
    expect(cell(0, 'program')).toBe('core-tests');
    expect(cell(0, 'commit')).toBe('abcdef12');
    expect(cell(0, 'result')).toBe('failed');
    expect(cell(0, 'duration')).toBe('42 s');
    expect(cell(0, 'deliverable')).toBe('');
    expect(cell(1, 'duration')).toBe('1 min 5 s');
    expect(cell(1, 'deliverable')).toBe('ENG-D29702');
    expect(cell(1, 'result')).toBe('passed');
    expect(rows[0]!.find('[data-test=test-run-started]').text()).not.toBe('');
  });

  it('a click on a row, or on its number, opens that run in the host run dialog; Run anyway does not', async () => {
    const { api } = fakeApi({ 'tasks.testRuns': () => [row(12), row(11)], 'tasks.runNow': () => ({ kind: 'started', text: 'ok' }) });
    const w = mountList(api);
    await flushPromises();
    openRunId.value = null;
    await w.find('[data-test="test-run-ENG-T12"]').trigger('click');
    expect(openRunId.value).toBe('ENG-T12');
    openRunId.value = null;
    await w.find('[data-test="test-run-ENG-T11"] [data-test="test-run-open"]').trigger('click');
    expect(openRunId.value).toBe('ENG-T11');
    openRunId.value = null;
    await w.find('[data-test="test-run-ENG-T12"] [data-test="test-run-anyway"]').trigger('click');
    expect(openRunId.value).toBeNull();
  });

  it('phone width: Deliverable and Started drop out under 760px by class, theme variables only', () => {
    const src = readFileSync(resolve(__dirname, '../../src/renderer/src/components/TestRunsList.vue'), 'utf8');
    expect((src.match(/class="[^"]*hide-sm/g) ?? []).length).toBe(4);
    expect(src).toMatch(/@media \(max-width: 759\.98px\) \{\s*\.hide-sm \{ display: none; \}/);
    expect(src.slice(src.indexOf('<style'))).not.toMatch(/#[0-9a-fA-F]{3,8}\b|rgba?\(/);
  });

  it('shows "reused" only when the row says reused: true', async () => {
    const { api } = fakeApi({ 'tasks.testRuns': () => [row(3, { reused: true }), row(2, { reused: false }), row(1)] });
    const w = mountList(api);
    await flushPromises();
    const marks = w.findAll('tbody tr').map((r) => r.find('[data-test=test-run-reused]').exists());
    expect(marks).toEqual([true, false, false]);
    expect(w.find('[data-test=test-run-reused]').text()).toContain('reused');
  });

  it('says so when there are no runs, and shows the core\'s error when the read fails', async () => {
    const none = mountList(fakeApi({ 'tasks.testRuns': () => [] }).api);
    await flushPromises();
    expect(none.find('[data-test=test-runs-empty]').text()).toBe('No test runs yet.');
    const bad = mountList(fakeApi({ 'tasks.testRuns': () => { throw new Error('boom'); } }).api);
    await flushPromises();
    expect(bad.find('[data-test=test-runs-error]').text()).toContain('boom');
    expect(bad.find('[data-test=test-runs-empty]').exists()).toBe(false);
  });

  it('Run anyway starts a real run of that row\'s program with its values and runAnyway: true, shows the answer and reloads', async () => {
    const { api, calls } = fakeApi({
      'tasks.testRuns': () => [row(5, { task: 'e2e', values: { commit: 'abc' } })],
      'tasks.runNow': () => ({ kind: 'started', text: 'Started run ENG-T6.', askId: null, runId: 'ENG-T6', precondition: null }),
    });
    const w = mountList(api);
    await flushPromises();
    await w.find('[data-test=test-run-anyway]').trigger('click');
    await flushPromises();
    expect(calls.find((c) => c.method === 'tasks.runNow')!.params).toEqual({ teamId: 'tm3', name: 'e2e', values: { commit: 'abc' }, runAnyway: true });
    expect(w.find('[data-test=test-runs-notice]').text()).toBe('Started run ENG-T6.');
    expect(calls.filter((c) => c.method === 'tasks.testRuns')).toHaveLength(2);
  });

  it('a refused Run anyway shows why; a read-only view cannot press it', async () => {
    const { api } = fakeApi({
      'tasks.testRuns': () => [row(5)],
      'tasks.runNow': () => ({ kind: 'refused', text: 'It cannot run now.', askId: null, runId: null, precondition: null }),
    });
    const w = mountList(api);
    await flushPromises();
    await w.find('[data-test=test-run-anyway]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=test-runs-error]').text()).toBe('It cannot run now.');
    applyRemoteAccess('read');
    await flushPromises();
    expect(w.find('[data-test=test-run-anyway]').attributes('disabled')).toBeDefined();
  });

  it('asks nothing without a team', async () => {
    const { api, calls } = fakeApi({});
    mountList(api, null);
    await flushPromises();
    expect(calls).toEqual([]);
  });
});
