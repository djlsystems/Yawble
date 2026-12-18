// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import StallLine from '../../src/renderer/src/components/StallLine.vue';
import TeamsList from '../../src/renderer/src/components/TeamsList.vue';
import TeamsTable from '../../src/renderer/src/components/TeamsTable.vue';
import DeliverablesTable from '../../src/renderer/src/deliverables/DeliverablesTable.vue';
import { alertKindSays } from '../../src/renderer/src/teamAlerts';
import { stallText, stallTip } from '../../src/renderer/src/stall';
import type { DeliverableRow, DeliverableStall, TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import { mountPane, paneCore, paneRow } from './deliverable-pane-fake';

// The stall line: a deliverable the stall watcher nudged (or raised) with nothing in motion says "stalled since HH:MM,
// nudged automatically" in local time, on its row, in its pane and on its team's tile and table row; nothing when the
// core says stall: null or leaves it out (an older core). Fakes only.

const since = '2026-12-08T09:05:00Z';
/** HH:MM of `since` in this machine's local time, as the line shows it. */
const local = (() => { const d = new Date(since); return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`; })();
const stall: DeliverableStall = { stalledSince: since, nudges: 1, raised: false };
const line = `stalled since ${local}, nudged automatically`;
const quietApi = { call: () => new Promise(() => {}), onEvent: () => () => {} } as unknown as YawbleApi;

describe('the stall line', () => {
  it('says since when in local time, and that it was nudged automatically', () => {
    expect(stallText(stall)).toBe(line);
    expect(stallText({ ...stall, nudges: 2, raised: true })).toBe(`${line}, raised to you`);
    // Raised with no nudge (a team with no Manager): it does not claim a nudge.
    expect(stallText({ stalledSince: since, nudges: 0, raised: true })).toBe(`stalled since ${local}, raised to you`);
    expect(stallText({ stalledSince: null, nudges: 1, raised: false })).toBe('stalled, nudged automatically');
    expect(stallText({ stalledSince: 'not a time', nudges: 1, raised: false })).toBe('stalled, nudged automatically');
    expect(stallTip({ ...stall, nudges: 2 })).toContain('nudged 2 times in the last 2 hours');
    expect(stallTip(stall)).toContain('nudged once');
  });

  it('is nothing when there is no stall', () => {
    expect(stallText(null)).toBeNull();
    expect(stallText(undefined)).toBeNull();
    expect(stallTip(null)).toBeUndefined();
    expect(mount(StallLine, { props: { stall: null } }).find('[data-test=stall-line]').exists()).toBe(false);
    expect(mount(StallLine, { props: {} }).find('[data-test=stall-line]').exists()).toBe(false);
    const shown = mount(StallLine, { props: { stall } });
    expect(shown.get('[data-test=stall-line]').text()).toBe(line);
    expect(shown.get('[data-test=stall-line]').attributes('title')).toContain('nudged once');
  });

  it("names a raise in the bell as a stalled deliverable", () => {
    expect(alertKindSays('stalled')).toBe('Stalled deliverable');
  });
});

describe('the team row', () => {
  const base = { repoPath: null, members: 2, running: 0, queued: 0 };
  const teams = [
    { id: 'tm1', name: 'Stuck', ...base, stall: { ...stall, deliverable: 'ENG-D42', count: 1 } },
    { id: 'tm2', name: 'Fine', ...base, stall: null },
    { id: 'tm3', name: 'Older', ...base },
  ] as TeamSummary[];

  it('shows the line on a stalled team tile only', () => {
    const w = mount(TeamsList, { props: { teams, archived: [], api: quietApi, pollMs: 60_000, refresh: async () => {} }, attachTo: document.body });
    const cards = w.findAll('[data-test=team-card]');
    expect(cards.map((c) => c.find('[data-test=stall-line]').exists())).toEqual([true, false, false]);
    expect(cards[0].get('[data-test=stall-line]').text()).toBe(line);
    w.unmount();
  });

  it('shows the line in the Details table on a stalled team only', () => {
    const w = mount(TeamsTable, { props: { teams, selected: [] } });
    const rows = w.findAll('[data-test=teams-row]');
    expect(rows.map((r) => r.find('[data-test=stall-line]').exists())).toEqual([true, false, false]);
    expect(rows[0].get('[data-test=stall-line]').text()).toBe(line);
  });
});

describe('the deliverable', () => {
  const rows: DeliverableRow[] = [paneRow({ id: 'ENG-D42', stall }), paneRow({ id: 'ENG-D43', stall: null }), paneRow({ id: 'ENG-D44' })];

  it('shows the line on a stalled deliverable row only', () => {
    const w = mount(DeliverablesTable, { props: {
      rows, q: '', chip: 'all', sort: { key: 'last', desc: true }, selected: null, cursor: null, fresh: new Set(), picked: new Set(),
      allPicked: false, somePicked: false, api: quietApi, backlog: true, goals: [], narrow: false, loading: false, loaded: true, filteredOut: false,
    } as any });
    const shown = w.findAll('[data-test=deliverables-row]');
    expect(shown.map((r) => r.find('[data-test=stall-line]').exists())).toEqual([true, false, false]);
    expect(shown[0].get('[data-test=stall-line]').text()).toBe(line);
  });

  it('shows the line in the pane of a stalled deliverable only', async () => {
    const f = paneCore(() => rows);
    const stalled = await mountPane(rows[0], f.api);
    expect(stalled.get('[data-test=deliverable-pane]').get('[data-test=stall-line]').text()).toBe(line);
    stalled.unmount();
    for (const r of rows.slice(1)) {
      const pane = await mountPane(r, f.api);
      await flushPromises();
      expect(pane.find('[data-test=stall-line]').exists()).toBe(false);
      pane.unmount();
    }
  });
});
