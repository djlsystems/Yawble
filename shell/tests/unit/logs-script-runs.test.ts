// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import LogsDialog from '../../src/renderer/src/components/LogsDialog.vue';
import type { LogSourceInfo } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The Script runs log as core/src/Yawble.Core/Logs/LogSources.cs gives it (id "scripts"), beside the activity log.
// A fake core only: the scripts and runs below are made up here.
const col = (key: string, label: string, kind: 'time' | 'text' | 'number' = 'text', filter = false) => ({ key, label, kind, filter });
const base = { team: true, member: true, defaultDays: null, retentionDays: null };
const activity: LogSourceInfo = {
  ...base, id: 'activity', title: 'All activity', group: 'Activity', about: 'Everything that happened.', prunable: false, loss: null,
  keptBecause: 'it is read from the other logs', columns: [col('at', 'Time', 'time'), col('event', 'Event')],
};
const board: LogSourceInfo = {
  ...base, id: 'board', title: 'Board history', group: 'Work history', about: 'What happened to each card.', prunable: false, loss: null,
  keptBecause: "each card's history on the board is built from it", columns: [col('at', 'Time', 'time'), col('text', 'Text')],
};
const scriptRuns: LogSourceInfo = {
  ...base, id: 'scripts', title: 'Script runs', group: 'Work history', about: 'Each run of a script, and each Test run.', prunable: false, loss: null,
  keptBecause: "a script's page lists its runs from them; they go with the script",
  columns: [col('at', 'Started', 'time'), col('team', 'Team', 'text', true), col('script', 'Script', 'text', true), col('startedBy', 'Started by'),
    col('ran', 'Ran', 'text', true), col('status', 'Outcome', 'text', true), col('reason', 'Reason'), col('exit', 'Exit', 'number'),
    col('duration', 'Seconds', 'number'), col('ended', 'Ended', 'time'), col('run', 'Script run', 'number')],
};
const runs = [
  { _id: '43', at: '2026-11-24T12:10:00Z', team: 'Photos', script: 'Weekly report', startedBy: 'person', ran: 'working files', status: 'running', reason: null, exit: null, duration: null, ended: null, run: 43 },
  { _id: '42', at: '2026-11-24T11:55:00Z', team: 'Photos', script: 'Photo sorter', startedBy: 'trigger:9', ran: 'version 0123abcd', status: 'failed', reason: 'main.js:14 TypeError: files is not iterable', exit: 1, duration: 2.4, ended: '2026-11-24T11:55:02Z', run: 42 },
  { _id: '41', at: '2026-11-24T11:50:00Z', team: 'Photos', script: 'Photo sorter', startedBy: 'trigger:9', ran: 'version 0123abcd', status: 'succeeded', reason: null, exit: 0, duration: 1.1, ended: '2026-11-24T11:50:01Z', run: 41 },
];

function fakeApi() {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      switch (method) {
        case 'logs.sources': return structuredClone([activity, board, scriptRuns]) as any;
        case 'logs.who': return { teams: ['Photos'], members: [{ team: 'Photos', name: 'Photo sorter', key: 'Photos/Photo sorter' }] } as any;
        case 'logs.values': return (params?.column === 'status' ? ['failed', 'running', 'succeeded'] : params?.column === 'script' ? ['Photo sorter', 'Weekly report'] : []) as any;
        case 'logs.query': {
          if (params?.source !== 'scripts') return { rows: [], total: 0, asOf: '2026-11-24T12:30:00Z', next: null } as any;
          const wanted = (params?.filters as Record<string, string> | undefined)?.status;
          const rows = runs.filter((r) => !wanted || r.status === wanted);
          return { rows: structuredClone(rows), total: rows.length, asOf: '2026-11-24T12:30:00Z', next: null } as any;
        }
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}

afterEach(() => { document.body.innerHTML = ''; });

describe('Logs: Script runs', () => {
  it('IsOfferedUnderWorkHistory_AndShowsEachRunWithItsTeamScriptStartOutcomeAndReason', async () => {
    const { api, calls } = fakeApi();
    const w = mount(LogsDialog, { props: { api, page: true }, attachTo: document.body });
    await flushPromises();
    const group = w.findAll('[data-test=logs-source] optgroup').find((g) => g.attributes('label') === 'Work history')!;
    expect(group.findAll('option').map((o) => o.text())).toEqual(['Board history', 'Script runs']);

    await w.get('[data-test=logs-source]').setValue('scripts');
    await flushPromises();
    expect(w.get('[data-test=logs-about]').text()).toContain('Each run of a script');
    expect(w.findAll('thead th').map((t) => t.text())).toEqual(['Started▼', 'Team', 'Script', 'Started by', 'Ran', 'Outcome', 'Reason', 'Exit', 'Seconds', 'Ended', 'Script run']);
    expect(calls.filter((c) => c.method === 'logs.query').at(-1)!.params).toMatchObject({ source: 'scripts', sort: 'at', descending: true, offset: 0 });
    const rows = w.findAll('[data-test=logs-row]');
    expect(rows).toHaveLength(3);
    const failed = rows[1].findAll('td').map((t) => t.text());
    expect(failed.slice(1, 8)).toEqual(['Photos', 'Photo sorter', 'trigger:9', 'version 0123abcd', 'failed', 'main.js:14 TypeError: files is not iterable', '1']);
    expect(failed[10]).toBe('42');
    // A run still going has no reason, exit, seconds or end yet.
    expect(rows[0].findAll('td').map((t) => t.text()).slice(5, 10)).toEqual(['running', '', '', '', '']);
    expect(w.get('[data-test=logs-count]').text()).toContain('3 entries');

    // A row opens to show every field.
    await rows[1].trigger('click');
    const detail = w.get('[data-test=logs-detail]');
    expect(detail.findAll('dt').map((d) => d.text())).toContain('Reason');
    expect(detail.text()).toContain('main.js:14 TypeError: files is not iterable');
    w.unmount();
  });

  it('FiltersByOutcome_AndByScript', async () => {
    const { api, calls } = fakeApi();
    const w = mount(LogsDialog, { props: { api, source: 'scripts', page: true }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=logs-source]').element).toHaveProperty('value', 'scripts');
    // The Team column is the Team filter above; the log's own filter columns follow.
    expect(w.find('[data-test=logs-team]').exists()).toBe(true);
    for (const key of ['script', 'ran', 'status']) expect(w.find(`[data-test=logs-filter-${key}]`).exists()).toBe(true);
    expect(w.find('[data-test=logs-filter-reason]').exists()).toBe(false);
    expect(w.find('[data-test=logs-level]').exists()).toBe(false);
    expect(w.get('[data-test=logs-filter-status]').findAll('option').map((o) => o.text())).toEqual(['All', 'failed', 'running', 'succeeded']);

    await w.get('[data-test=logs-filter-status]').setValue('failed');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'logs.query').at(-1)!.params).toMatchObject({ source: 'scripts', filters: { status: 'failed' } });
    expect(w.findAll('[data-test=logs-row]')).toHaveLength(1);
    expect(w.get('[data-test=logs-row]').text()).toContain('files is not iterable');

    await w.get('[data-test=logs-filter-script]').setValue('Photo sorter');
    await flushPromises();
    expect(calls.filter((c) => c.method === 'logs.query').at(-1)!.params.filters).toEqual({ status: 'failed', script: 'Photo sorter' });
    w.unmount();
  });

  it('IsKept_NoPrune_AndRetentionNamesItAsKeptForGoodWithWhy', async () => {
    const { api } = fakeApi();
    const w = mount(LogsDialog, { props: { api, source: 'scripts', page: true }, attachTo: document.body });
    await flushPromises();
    expect(w.find('[data-test=logs-prune-open]').exists()).toBe(false);
    await w.get('[data-test=logs-retention-open]').trigger('click');
    const retention = w.get('[data-test=logs-retention]');
    expect(retention.find('[data-test=logs-keep-select-scripts]').exists()).toBe(false);
    expect(retention.text()).toContain("Script runs (a script's page lists its runs from them; they go with the script)");
    w.unmount();
  });
});
