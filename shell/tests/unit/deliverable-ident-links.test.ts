// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { ref } from 'vue';
import TeamDeliverables from '../../src/renderer/src/components/TeamDeliverables.vue';
import { useHoverItem } from '../../src/renderer/src/monitor/hoverItem';
import type { YawbleApi } from '../../src/shared/ipc';

// Deliverables are named by their identifier ("ENG-D12"), a team by its uid: the backlog link of a row and the Monitor's hover panel
// find the item by that identifier, and a click hands the identifier on.

const item = (label: string) => ({ id: 'ENG-B7', label, title: 'The backlog item', type: 'feature' });
const summary = (id: string, lastAt = '2026-11-11T12:00:00Z') => ({ id, title: `Title of ${id}`, owner: 'Manager', state: 'open', undeclared: false, busy: [], ending: null, startedAt: '', lastAt, messages: 1, time: null });

function fakeApi(asked: { method: string; p: any }[]): YawbleApi {
  return {
    call: async (method: string, p?: any) => {
      asked.push({ method, p });
      if (method === 'bus.deliverables') return [summary('ENG-D13'), summary('ENG-D12', '2026-11-11T13:00:00Z')] as any;
      if (method === 'deliverables.list') return { deliverables: [{ ...summary('ENG-D12'), item: item('ENG-B7') }], counts: { all: 2, open: 2 }, truncated: false, backlog: true, now: '' } as any;
      return [] as any;
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
}

describe('a team tile\'s deliverables, keyed by identifier', () => {
  it('shows the backlog link of the deliverable whose identifier the list names, and opens by that identifier', async () => {
    const asked: { method: string; p: any }[] = [];
    const w = mount(TeamDeliverables, { props: { teamId: 'tmeng01', api: fakeApi(asked), pollMs: 60_000 } });
    for (let i = 0; i < 4; i++) await flushPromises();
    const rows = w.findAll('[data-test=team-deliverable]');
    expect(rows.map((r) => r.attributes('data-id'))).toEqual(['ENG-D12', 'ENG-D13']);
    expect(rows[0]!.find('.item-link, [data-test=item-link]').exists() || rows[0]!.text().includes('ENG-B7')).toBe(true);
    expect(rows[1]!.text()).not.toContain('ENG-B7');
    await rows[1]!.trigger('click');
    expect(w.emitted('open')![0]).toEqual(['ENG-D13']);
    expect(asked.find((a) => a.method === 'deliverables.list')!.p.teamId).toBe('tmeng01');
    w.unmount();
  });
});

describe('the Monitor hover panel\'s backlog item', () => {
  it('looks the item up once by the identifier and returns it for that deliverable only', async () => {
    const asked: { method: string; p: any }[] = [];
    const hovered = ref<{ id: string } | null>(null);
    const { hoverItem } = useHoverItem(fakeApi(asked), hovered);
    expect(hoverItem.value).toBeNull();
    hovered.value = { id: 'ENG-D12' };
    await flushPromises();
    expect(hoverItem.value?.label).toBe('ENG-B7');
    expect(asked.filter((a) => a.method === 'deliverables.list').map((a) => a.p.q)).toEqual(['ENG-D12']);
    hovered.value = { id: 'ENG-D13' };
    await flushPromises();
    expect(hoverItem.value).toBeNull();
    hovered.value = { id: 'ENG-D12' };
    await flushPromises();
    expect(hoverItem.value?.label).toBe('ENG-B7');
    expect(asked.filter((a) => a.method === 'deliverables.list' && a.p.q === 'ENG-D12')).toHaveLength(1);
  });

  it('looks an old integer id up as "#12"', async () => {
    const asked: { method: string; p: any }[] = [];
    const hovered = ref<{ id: string | number } | null>(null);
    useHoverItem(fakeApi(asked), hovered as never);
    hovered.value = { id: 12 };
    await flushPromises();
    expect(asked.filter((a) => a.method === 'deliverables.list').map((a) => a.p.q)).toEqual(['#12']);
  });
});

describe('a team tile\'s deliverables, with an old integer id', () => {
  it('shows "#12" on the row', async () => {
    const api = {
      call: async (method: string) => (method === 'bus.deliverables' ? [summary('12')] : method === 'deliverables.list' ? { deliverables: [], counts: { all: 1, open: 1 }, truncated: false, backlog: false, now: '' } : []),
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(TeamDeliverables, { props: { teamId: 'tmeng01', api, pollMs: 60_000 } });
    for (let i = 0; i < 4; i++) await flushPromises();
    expect(w.get('[data-test=team-deliverable] .twf-id').text()).toBe('#12');
    w.unmount();
  });
});
