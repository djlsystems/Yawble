// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import BoardView from '../../src/renderer/src/board/BoardView.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// The bell's Needs You row and the Monitor's "Open Needs you" send the Board to a lane. The request is handed back
// once shown, so asking again for the same lane (after a swipe to another one) is a new request. Fakes only.
const lanes = [{ id: 'todo', label: 'To Do' }, { id: 'in-progress', label: 'In Progress' }, { id: 'blocked', label: 'Needs You' }, { id: 'done', label: 'Done' }];
const api = {
  call: async (m: string) => (m === 'board.list' ? { lanes, cards: [], teams: [] } : []),
  onEvent: () => () => {},
} as unknown as YawbleApi;

describe('a lane request on the Board', () => {
  it('is handed back once the lane is shown, so the same lane can be asked for again', async () => {
    const w = mount(BoardView, { props: { api, pollMs: 60_000, lane: 'blocked' } });
    await flushPromises();
    expect(w.emitted('laneShown')).toHaveLength(1);
    // the person swipes away; the owner cleared the request when it was handed back; the bell asks again
    await w.setProps({ lane: null });
    await w.setProps({ lane: 'blocked' });
    await flushPromises();
    expect(w.emitted('laneShown')).toHaveLength(2);
    w.unmount();
  });

  it('with no lane asked for, nothing is handed back', async () => {
    const w = mount(BoardView, { props: { api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.emitted('laneShown')).toBeUndefined();
    w.unmount();
  });
});

