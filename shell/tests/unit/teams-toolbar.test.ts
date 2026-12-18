// @vitest-environment happy-dom
import { flushPromises, mount, type VueWrapper } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import TeamsToolbar from '../../src/renderer/src/components/TeamsToolbar.vue';
import { NOTHING_SELECTED, REASONS, joinNames, toolbarState } from '../../src/renderer/src/teamsToolbar';
import type { YawbleApi } from '../../src/shared/ipc';
import type { TeamSummary } from '../../src/shared/coreTypes';

const mk = (n: number, name: string, over: Partial<TeamSummary> = {}): TeamSummary =>
  ({ id: `tm${n}`, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, ...over });

type Call = { method: string; params: Record<string, unknown> };
function fakeApi(fail: Record<string, string> = {}) {
  const calls: Call[] = [];
  const api = {
    call: async (method: string, params: Record<string, unknown>) => {
      calls.push({ method, params });
      const id = params.teamId as string;
      if (fail[id]) throw new Error(fail[id]);
      return method === 'teams.delete' ? { deleted: String(params.confirm), left: [] } : { ok: true };
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}
function mountBar(selected: TeamSummary[], opts: { fail?: Record<string, string>; archivedView?: boolean } = {}) {
  const { api, calls } = fakeApi(opts.fail);
  const refresh = vi.fn(async () => {});
  const w = mount(TeamsToolbar, { props: { selected, api, refresh, archivedView: opts.archivedView } });
  return { w, calls, refresh };
}
const btn = (w: Pick<VueWrapper, 'get'>, action: string) => w.get(`[data-test=teams-tb-${action}]`);
const ACTING = ['export', 'pause', 'resume', 'archive', 'unarchive', 'delete'];

describe('toolbarState: which buttons apply to the selection', () => {
  it('nothing selected: every acting button is disabled with "Select a team first"', () => {
    const s = toolbarState([]);
    for (const a of ACTING) expect(s[a as keyof typeof s]).toEqual({ enabled: false, reason: NOTHING_SELECTED });
  });

  it('one running team: pause, archive and delete apply; resume and unarchive say why not', () => {
    const s = toolbarState([mk(1, 'A')]);
    expect(s.pause.enabled).toBe(true);
    expect(s.archive.enabled).toBe(true);
    expect(s.delete.enabled).toBe(true);
    expect(s.resume).toEqual({ enabled: false, reason: REASONS.resume });
    expect(s.unarchive).toEqual({ enabled: false, reason: REASONS.unarchive });
  });

  it('several unpaused teams: pause and archive apply; Settings is not a toolbar action (each row has its own)', () => {
    const s = toolbarState([mk(1, 'A'), mk(2, 'B')]);
    expect(Object.keys(s).sort()).toEqual([...ACTING].sort());
    expect(Object.values(REASONS)).not.toContain('Settings needs exactly one team');
    expect(s.pause.enabled).toBe(true);
    expect(s.archive.enabled).toBe(true);
  });

  it('mixed paused and unpaused: neither pause nor resume applies', () => {
    const s = toolbarState([mk(1, 'A'), mk(2, 'B', { paused: true })]);
    expect(s.pause).toEqual({ enabled: false, reason: REASONS.pause });
    expect(s.resume).toEqual({ enabled: false, reason: REASONS.resume });
    expect(s.archive.enabled).toBe(true);
    expect(s.delete.enabled).toBe(true);
  });

  it('all paused: resume applies, pause does not', () => {
    const s = toolbarState([mk(1, 'A', { paused: true }), mk(2, 'B', { paused: true })]);
    expect(s.resume.enabled).toBe(true);
    expect(s.pause.enabled).toBe(false);
  });

  it('archived teams: only unarchive and delete apply; a mix of archived and live allows neither archive nor unarchive', () => {
    const s = toolbarState([mk(1, 'A', { archived: true }), mk(2, 'B', { archived: true, paused: true })]);
    expect(s.unarchive.enabled).toBe(true);
    expect(s.delete.enabled).toBe(true);
    expect(s.archive).toEqual({ enabled: false, reason: REASONS.archive });
    expect(s.pause.enabled).toBe(false);
    expect(s.resume.enabled).toBe(false);
    const mixed = toolbarState([mk(1, 'A', { archived: true }), mk(2, 'B')]);
    expect(mixed.archive.enabled).toBe(false);
    expect(mixed.unarchive.enabled).toBe(false);
  });

  it('joins names as a sentence', () => {
    expect(joinNames(['A'])).toBe('A');
    expect(joinNames(['A', 'B'])).toBe('A and B');
    expect(joinNames(['A', 'B', 'C'])).toBe('A, B and C');
  });
});

describe('TeamsToolbar', () => {
  it('every button has a tooltip and an aria-label; nothing selected disables them all', () => {
    const { w } = mountBar([]);
    for (const a of ACTING) {
      expect(btn(w, a).attributes('disabled')).toBeDefined();
      expect(btn(w, a).attributes('title')).toBe(NOTHING_SELECTED);
      expect(btn(w, a).attributes('aria-label')).toBeTruthy();
    }
  });

  it('shows the reason tooltips for a mixed selection, and what an enabled button will do', () => {
    const { w } = mountBar([mk(1, 'A'), mk(2, 'B', { paused: true })]);
    expect(btn(w, 'pause').attributes('title')).toBe(REASONS.pause);
    expect(btn(w, 'resume').attributes('title')).toBe(REASONS.resume);
    expect(btn(w, 'unarchive').attributes('title')).toBe(REASONS.unarchive);
    expect(btn(w, 'archive').attributes('disabled')).toBeUndefined();
    expect(btn(w, 'archive').attributes('title')).toBe('Archive 2 teams');
  });

  it('Export applies to any selection, calls no core method itself and tells the page which teams', async () => {
    const { w, calls } = mountBar([mk(1, 'A', { archived: true }), mk(2, 'B', { paused: true })]);
    expect(btn(w, 'export').attributes('disabled')).toBeUndefined();
    expect(btn(w, 'export').attributes('title')).toBe('Export 2 teams');
    await btn(w, 'export').trigger('click');
    expect(w.emitted('export')).toEqual([[['tm1', 'tm2']]]);
    expect(calls).toEqual([]);
  });

  it('one team: the tooltip names it', () => {
    const { w } = mountBar([mk(1, 'Alpha')]);
    expect(btn(w, 'pause').attributes('title')).toBe('Pause Alpha');
  });

  it('no New team (it is in the page head) and no Settings button, with one team selected or several', async () => {
    const { w, calls } = mountBar([mk(1, 'A')]);
    expect(w.find('[data-test=teams-tb-new-team]').exists()).toBe(false);
    expect(w.find('[data-test=teams-tb-settings]').exists()).toBe(false);
    expect(w.findAll('[role=toolbar] button').map((b) => b.attributes('data-test'))).toEqual(ACTING.map((a) => `teams-tb-${a}`));
    expect(w.emitted('settings')).toBeUndefined();
    expect(calls).toEqual([]);
    const several = mountBar([mk(1, 'A'), mk(2, 'B')]).w;
    expect(several.find('[data-test=teams-tb-settings]').exists()).toBe(false);
  });

  it('an action on several teams calls the method once per team, refreshes once, then emits done', async () => {
    const { w, calls, refresh } = mountBar([mk(1, 'A'), mk(2, 'B'), mk(3, 'C')]);
    await btn(w, 'pause').trigger('click');
    await flushPromises();
    expect(calls).toEqual(['tm1', 'tm2', 'tm3'].map((teamId) => ({ method: 'teams.pause', params: { teamId } })));
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(w.emitted('done')).toHaveLength(1);
    expect(w.find('[data-test=teams-tb-error]').exists()).toBe(false);
  });

  it('resume, archive and unarchive call their methods', async () => {
    for (const [action, sel, method] of [
      ['resume', [mk(1, 'A', { paused: true })], 'teams.resume'],
      ['archive', [mk(1, 'A')], 'teams.archive'],
      ['unarchive', [mk(1, 'A', { archived: true })], 'teams.unarchive'],
    ] as const) {
      const { w, calls } = mountBar([...sel]);
      await btn(w, action).trigger('click');
      await flushPromises();
      expect(calls).toEqual([{ method, params: { teamId: 'tm1' } }]);
    }
  });

  it('a partial failure goes on with the rest and lists only the failed team', async () => {
    const { w, calls, refresh } = mountBar([mk(1, 'A'), mk(2, 'B'), mk(3, 'C')], { fail: { tm2: 'Error: team is busy' } });
    await btn(w, 'archive').trigger('click');
    await flushPromises();
    expect(calls.map((c) => c.params.teamId)).toEqual(['tm1', 'tm2', 'tm3']);
    const lines = w.findAll('[data-test=teams-tb-failure]').map((f) => f.text());
    expect(lines).toEqual(['B: team is busy']);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(w.emitted('done')).toHaveLength(1);
  });

  it('a disabled button does nothing when clicked', async () => {
    const { w, calls } = mountBar([mk(1, 'A', { paused: true })]);
    await btn(w, 'pause').trigger('click');
    await flushPromises();
    expect(calls).toEqual([]);
  });

  it('Delete asks once, naming the teams; Cancel calls nothing', async () => {
    const { w, calls, refresh } = mountBar([mk(1, 'A'), mk(2, 'B'), mk(3, 'C')]);
    await btn(w, 'delete').trigger('click');
    expect(calls).toEqual([]);
    expect(w.get('[data-test=teams-tb-delete-question]').text()).toBe('Delete A, B and C?');
    expect(w.get('[data-test=teams-tb-delete-yes]').text()).toBe('Delete');
    await w.get('[data-test=teams-tb-delete-no]').trigger('click');
    await flushPromises();
    expect(calls).toEqual([]);
    expect(refresh).not.toHaveBeenCalled();
    expect(w.find('[data-test=teams-tb-delete-question]').exists()).toBe(false);
    expect(w.find('[data-test=teams-tb-delete]').exists()).toBe(true);
  });

  it('Delete confirmed deletes each team with its name as confirm', async () => {
    const { w, calls, refresh } = mountBar([mk(1, 'A'), mk(2, 'B')]);
    await btn(w, 'delete').trigger('click');
    await w.get('[data-test=teams-tb-delete-yes]').trigger('click');
    await flushPromises();
    expect(calls).toEqual([
      { method: 'teams.delete', params: { teamId: 'tm1', confirm: 'A' } },
      { method: 'teams.delete', params: { teamId: 'tm2', confirm: 'B' } },
    ]);
    expect(refresh).toHaveBeenCalledTimes(1);
    expect(w.emitted('done')).toHaveLength(1);
    expect(w.find('[data-test=teams-tb-delete-question]').exists()).toBe(false);
  });

  it('a new selection drops a pending Delete question', async () => {
    const { w } = mountBar([mk(1, 'A')]);
    await btn(w, 'delete').trigger('click');
    expect(w.find('[data-test=teams-tb-delete-question]').exists()).toBe(true);
    await w.setProps({ selected: [mk(2, 'B')] });
    expect(w.find('[data-test=teams-tb-delete-question]').exists()).toBe(false);
  });

  it('holds every button while an action runs and shows the spinner on the one clicked', async () => {
    let release!: () => void;
    const api = { call: vi.fn(() => new Promise((r) => { release = () => r({ ok: true }); })), onEvent: () => () => {} } as unknown as YawbleApi;
    const w = mount(TeamsToolbar, { props: { selected: [mk(1, 'A')], api, refresh: async () => {} } });
    await btn(w, 'pause').trigger('click');
    expect(w.get('[data-test=teams-tb-pause]').find('[data-test=btn-spinner]').exists()).toBe(true);
    expect(w.get('[data-test=teams-tb-pause]').attributes('title')).toBe('Pausing…');
    expect(w.get('[data-test=teams-tb-archive]').attributes('disabled')).toBeDefined();
    await w.get('[data-test=teams-tb-archive]').trigger('click');
    expect(api.call).toHaveBeenCalledTimes(1);
    release();
    await flushPromises();
    expect(w.get('[data-test=teams-tb-archive]').attributes('disabled')).toBeUndefined();
  });

  it('the archived view shows only the buttons that can apply to archived teams', () => {
    const { w } = mountBar([mk(1, 'A', { archived: true })], { archivedView: true });
    for (const a of ['pause', 'resume', 'archive']) expect(w.find(`[data-test=teams-tb-${a}]`).exists()).toBe(false);
    expect(w.find('[data-test=teams-tb-settings]').exists()).toBe(false);
    for (const a of ['unarchive', 'delete']) expect(w.find(`[data-test=teams-tb-${a}]`).exists()).toBe(true);
    expect(btn(w, 'unarchive').attributes('disabled')).toBeUndefined();
  });
});
