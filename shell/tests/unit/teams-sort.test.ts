// @vitest-environment happy-dom
import { flushPromises } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { isTeamsSort, reloadTeamsSort, setTeamsSort, syncTeamsSort, teamsSort, TEAMS_SORT_KEYS, type TeamsSort } from '../../src/renderer/src/teamsSort';
import { teamsCompare } from '../../src/renderer/src/teamsOrder';
import { CORE_METHODS } from '../../src/shared/methods';
import type { YawbleApi } from '../../src/shared/ipc';

const KEY = 'yawble.teamsSort';

/** A core that keeps the Teams sort like the computer does (none by default), recording every call. */
function sortCore(opts: { failRead?: boolean; failSet?: boolean; throwSet?: boolean; kept?: TeamsSort; answer?: unknown } = {}) {
  let sort: TeamsSort = opts.kept ?? null;
  const calls: { method: string; params: unknown }[] = [];
  const api = {
    call: (method: string, params?: unknown) => {
      calls.push({ method, params });
      if (method === 'app.setTeamsSort' && opts.throwSet) throw new Error('no bridge');
      return (async () => {
        if (method === 'app.teamsSort') {
          if (opts.failRead) throw new Error('no such method');
          return 'answer' in opts ? opts.answer : { sort };
        }
        if (method === 'app.setTeamsSort') {
          if (opts.failSet) throw new Error('read-only: a Visitor may not change this');
          sort = (params as { sort: TeamsSort }).sort;
          return { sort };
        }
        throw new Error(`unexpected ${method}`);
      })();
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls, kept: () => sort, sets: () => calls.filter((c) => c.method === 'app.setTeamsSort').map((c) => c.params) };
}

describe('teamsSort: the Teams table sort, kept on the computer', () => {
  beforeEach(() => { localStorage.clear(); reloadTeamsSort(); });
  afterEach(() => { vi.unstubAllGlobals(); });

  it('none at first: null, with nothing kept in this window', () => {
    expect(teamsSort.value).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('the core methods are declared, with the table\'s own column keys', () => {
    expect(CORE_METHODS).toHaveProperty('app.teamsSort');
    expect(CORE_METHODS).toHaveProperty('app.setTeamsSort');
    expect([...TEAMS_SORT_KEYS]).toEqual(['name', 'state', 'running', 'queued', 'last']);
    // The same keys TeamsTable.vue's headers sort by, and the shared comparers order by.
    const table = readFileSync(join(__dirname, '../../src/renderer/src/components/TeamsTable.vue'), 'utf8');
    const headers = [...table.matchAll(/data-test="teams-sort-([a-z]+)"/g)].map((m) => m[1]);
    expect(headers.sort()).toEqual([...TEAMS_SORT_KEYS].sort());
    expect(Object.keys(teamsCompare).sort()).toEqual([...TEAMS_SORT_KEYS].sort());
  });

  it('localStorage is the first guess: a kept sort shows before the computer answers', () => {
    localStorage.setItem(KEY, JSON.stringify({ key: 'running', dir: 'desc' }));
    reloadTeamsSort();
    expect(teamsSort.value).toEqual({ key: 'running', dir: 'desc' });
  });

  it.each([
    ['not JSON', '{name'],
    ['an unknown key', JSON.stringify({ key: 'activity', dir: 'asc' })],
    ['a bad dir', JSON.stringify({ key: 'name', dir: 'up' })],
    ['upper case', JSON.stringify({ key: 'NAME', dir: 'asc' })],
    ['an array', JSON.stringify(['name', 'asc'])],
    ['a text', JSON.stringify('name asc')],
  ])('a first guess that is %s reads as none', (_, text) => {
    localStorage.setItem(KEY, text);
    reloadTeamsSort();
    expect(teamsSort.value).toBeNull();
  });

  it('setTeamsSort keeps it here and, once the list has a core, on the computer; null forgets it', async () => {
    const core = sortCore();
    await syncTeamsSort(core.api);
    setTeamsSort({ key: 'state', dir: 'asc' });
    expect(teamsSort.value).toEqual({ key: 'state', dir: 'asc' });
    expect(JSON.parse(localStorage.getItem(KEY)!)).toEqual({ key: 'state', dir: 'asc' });
    await flushPromises();
    expect(core.kept()).toEqual({ key: 'state', dir: 'asc' });

    setTeamsSort(null);
    expect(teamsSort.value).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
    await flushPromises();
    expect(core.sets()).toEqual([{ sort: { key: 'state', dir: 'asc' } }, { sort: null }]);
    expect(core.kept()).toBeNull();
  });

  it('only key and dir are sent and kept', async () => {
    const core = sortCore();
    await syncTeamsSort(core.api);
    setTeamsSort({ key: 'last', dir: 'desc', extra: 1 } as unknown as TeamsSort);
    await flushPromises();
    expect(core.sets()).toEqual([{ sort: { key: 'last', dir: 'desc' } }]);
    expect(JSON.parse(localStorage.getItem(KEY)!)).toEqual({ key: 'last', dir: 'desc' });
  });

  it('a sort that is not one is ignored: nothing shown, kept or sent', async () => {
    const core = sortCore();
    await syncTeamsSort(core.api);
    setTeamsSort({ key: 'name', dir: 'asc' });
    for (const bad of [{ key: 'activity', dir: 'asc' }, { key: 'name', dir: 'ASC' }, { key: 'name' }, 'name', undefined])
      setTeamsSort(bad as unknown as TeamsSort);
    expect(teamsSort.value).toEqual({ key: 'name', dir: 'asc' });
    await flushPromises();
    expect(core.sets()).toEqual([{ sort: { key: 'name', dir: 'asc' } }]);
  });

  it('before the list has a core, a change is shown and kept here only', () => {
    setTeamsSort({ key: 'queued', dir: 'desc' });
    expect(teamsSort.value).toEqual({ key: 'queued', dir: 'desc' });
    expect(JSON.parse(localStorage.getItem(KEY)!)).toEqual({ key: 'queued', dir: 'desc' });
  });

  it('syncTeamsSort shows what the computer keeps, over this window\'s guess, and keeps it here', async () => {
    localStorage.setItem(KEY, JSON.stringify({ key: 'name', dir: 'asc' }));
    reloadTeamsSort();
    const core = sortCore({ kept: { key: 'last', dir: 'desc' } });
    await syncTeamsSort(core.api);
    expect(teamsSort.value).toEqual({ key: 'last', dir: 'desc' });
    expect(JSON.parse(localStorage.getItem(KEY)!)).toEqual({ key: 'last', dir: 'desc' });
    expect(core.calls.map((c) => c.method)).toEqual(['app.teamsSort']);
  });

  it('a computer that keeps none clears this window\'s guess', async () => {
    localStorage.setItem(KEY, JSON.stringify({ key: 'name', dir: 'asc' }));
    reloadTeamsSort();
    await syncTeamsSort(sortCore().api);
    expect(teamsSort.value).toBeNull();
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it('each sync reads the computer again (each time the list is shown)', async () => {
    const core = sortCore({ kept: { key: 'state', dir: 'desc' } });
    await syncTeamsSort(core.api);
    await syncTeamsSort(core.api);
    expect(core.calls.filter((c) => c.method === 'app.teamsSort')).toHaveLength(2);
  });

  it('a failed read keeps the sort shown, with no error', async () => {
    setTeamsSort({ key: 'running', dir: 'asc' });
    await expect(syncTeamsSort(sortCore({ failRead: true }).api)).resolves.toBeUndefined();
    expect(teamsSort.value).toEqual({ key: 'running', dir: 'asc' });
    expect(JSON.parse(localStorage.getItem(KEY)!)).toEqual({ key: 'running', dir: 'asc' });
  });

  it.each([
    ['nothing', undefined],
    ['null', null],
    ['an answer without sort', { view: 'tiles' }],
    ['an unknown key', { sort: { key: 'activity', dir: 'asc' } }],
    ['a bad dir', { sort: { key: 'name', dir: 'up' } }],
    ['a text sort', { sort: 'name asc' }],
  ])('an answer that is %s keeps the sort shown', async (_, answer) => {
    setTeamsSort({ key: 'queued', dir: 'desc' });
    await syncTeamsSort(sortCore({ answer }).api);
    expect(teamsSort.value).toEqual({ key: 'queued', dir: 'desc' });
  });

  it('a refused change (a Visitor) keeps the sort shown, with no error', async () => {
    const core = sortCore({ failSet: true, kept: { key: 'name', dir: 'asc' } });
    await syncTeamsSort(core.api);
    expect(() => setTeamsSort({ key: 'state', dir: 'desc' })).not.toThrow();
    await flushPromises();
    expect(teamsSort.value).toEqual({ key: 'state', dir: 'desc' });
    expect(core.kept()).toEqual({ key: 'name', dir: 'asc' });
  });

  it('a call that throws at once is no error either', async () => {
    const core = sortCore({ throwSet: true });
    await syncTeamsSort(core.api);
    expect(() => setTeamsSort({ key: 'name', dir: 'desc' })).not.toThrow();
    expect(teamsSort.value).toEqual({ key: 'name', dir: 'desc' });
  });

  it('a read that started before a change never undoes it', async () => {
    let answer!: (v: unknown) => void;
    const api = { call: (method: string) => (method === 'app.teamsSort' ? new Promise((r) => { answer = r; }) : Promise.resolve({ sort: null })) } as unknown as YawbleApi;
    const reading = syncTeamsSort(api);
    setTeamsSort({ key: 'last', dir: 'asc' });
    answer({ sort: { key: 'name', dir: 'desc' } });
    await reading;
    expect(teamsSort.value).toEqual({ key: 'last', dir: 'asc' });
  });

  it('a read from a core the list has since left is not shown', async () => {
    let answer!: (v: unknown) => void;
    const old = { call: () => new Promise((r) => { answer = r; }) } as unknown as YawbleApi;
    const reading = syncTeamsSort(old);
    await syncTeamsSort(sortCore({ kept: { key: 'state', dir: 'asc' } }).api);
    answer({ sort: { key: 'name', dir: 'desc' } });
    await reading;
    expect(teamsSort.value).toEqual({ key: 'state', dir: 'asc' });
  });

  it('localStorage that throws: the sort still shows and syncs', async () => {
    const broken = { getItem: () => { throw new Error('denied'); }, setItem: () => { throw new Error('denied'); }, removeItem: () => { throw new Error('denied'); } };
    vi.stubGlobal('localStorage', broken);
    reloadTeamsSort();
    expect(teamsSort.value).toBeNull();
    setTeamsSort({ key: 'name', dir: 'asc' });
    expect(teamsSort.value).toEqual({ key: 'name', dir: 'asc' });
    await syncTeamsSort(sortCore({ kept: { key: 'running', dir: 'desc' } }).api);
    expect(teamsSort.value).toEqual({ key: 'running', dir: 'desc' });
  });

  it('isTeamsSort takes null and exact { key, dir } only', () => {
    expect(isTeamsSort(null)).toBe(true);
    for (const key of TEAMS_SORT_KEYS) for (const dir of ['asc', 'desc']) expect(isTeamsSort({ key, dir })).toBe(true);
    for (const bad of [undefined, 0, '', 'name asc', [], {}, { key: 'name' }, { dir: 'asc' }, { key: ' name', dir: 'asc' }, { key: 'name', dir: 'Desc' }])
      expect(isTeamsSort(bad)).toBe(false);
  });
});
