// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, expect, it, vi } from 'vitest';
import ExportTeamDialog from '../../src/renderer/src/components/ExportTeamDialog.vue';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// The export file name carries the LOCAL date: 23:30 on 20 December in New York is 04:30 UTC on the 21st, and the file is still the 20th.
const oldTz = process.env.TZ;
beforeEach(() => { process.env.TZ = 'America/New_York'; vi.useFakeTimers({ toFake: ['Date'] }); vi.setSystemTime(new Date('2026-12-21T04:30:00Z')); });
afterEach(() => { vi.useRealTimers(); if (oldTz === undefined) delete process.env.TZ; else process.env.TZ = oldTz; document.body.innerHTML = ''; });

it('names the file after the local date at 23:30 in New York', async () => {
  expect(new Date().getDate()).toBe(20);
  const names: string[] = [];
  const api = {
    call: async (method: string) => { if (method === 'teams.exportStart') return { opId: 'op', path: '' }; throw new Error('no'); },
    onEvent: () => () => {},
    pickSaveFile: async (name: string) => { names.push(name); return `C:\\out\\${name}`; },
    remote: false,
  } as unknown as YawbleApi;
  const w = mount(ExportTeamDialog, { props: { teams: [{ id: 'tm1', name: 'Alpha' } as TeamSummary], selected: ['tm1'], api }, attachTo: document.body });
  await flushPromises();
  await w.get('[data-test=export-start]').trigger('click');
  await flushPromises();
  expect(names).toEqual(['Alpha-2026-12-20.yawble-team']);
  w.unmount();
});
