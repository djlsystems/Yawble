// @vitest-environment happy-dom
import { mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamsTable from '../../src/renderer/src/components/TeamsTable.vue';
import type { TeamSummary } from '../../src/shared/coreTypes';

const mk = (id: number, name: string, over: Partial<TeamSummary> = {}): TeamSummary =>
  ({ id, name, repoPath: null, members: 2, running: 0, queued: 0, paused: false, archived: false, ...over });

describe('Moved to mark on the Teams table', () => {
  it('shows the other computer on an archived team that moved, and nothing on a team that did not', () => {
    const w = mount(TeamsTable, { props: { teams: [mk(1, 'Alpha', { archived: true, movedTo: 'Other PC' }), mk(2, 'Beta', { archived: true }), mk(3, 'Gamma', { movedTo: 'Stale PC' })], selected: [] } });
    const marks = w.findAll('[data-test=teams-moved-to]');
    expect(marks).toHaveLength(1);
    expect(marks[0].text()).toBe('Moved to Other PC');
  });
});
