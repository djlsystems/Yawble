// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import TeamView from '../../src/renderer/src/components/TeamView.vue';
import type { YawbleApi } from '../../src/shared/ipc';

function fakeApi(answers: Record<string, (params: any) => unknown>) {
  const calls: { method: string; params: any }[] = [];
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      const answer = answers[method];
      if (!answer) throw new Error(`unexpected ${method}`);
      return answer(params) as any;
    },
    onEvent: () => () => {},
    openTerminal: async () => {},
    pickFolder: async () => null,
  };
  return { api, calls };
}
const team = { id: 'tm-3', name: 'hello-world', repoPath: null, members: 3, running: 1, queued: 0, paused: false, archived: false } as any;
const base = { 'teams.agents': () => [], 'bus.decisions': () => [], 'integrations.asks': () => [], 'teams.syncToBase': () => ({ on: false, note: null, behind: null }) };
const rows = [{ id: 'ENG-D5', title: 'Five', state: 'open' }, { id: 'ENG-D6', title: 'Six', state: 'ended' }, { id: 'ENG-D7', title: 'Seven', state: 'open' }];

async function tellWith(w: any, text: string) {
  await w.get('[data-test=tell-text]').setValue(text);
  await w.get('[data-test=tell-send]').trigger('click');
  await flushPromises();
}

describe('Tell Manager Add to select', () => {
  it('lists open deliverables plus a new one, and sends deliverableId', async () => {
    const { api, calls } = fakeApi({ ...base, 'bus.deliverables': () => rows, 'bus.tellManager': (p) => ({ deliverable: p.deliverableId }) });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    const opts = w.findAll('[data-test=tell-target] option').map((o) => o.text());
    expect(opts).toEqual(['A new deliverable', 'ENG-D5 Five', 'ENG-D7 Seven']);
    await w.get('[data-test=tell-target]').setValue((w.get('[data-test=tell-target]').findAll('option')[2]!.element as HTMLOptionElement).value);
    await tellWith(w, 'hi');
    expect(calls.find((c) => c.method === 'bus.tellManager')!.params).toEqual({ teamId: 'tm-3', text: 'hi', deliverableId: 'ENG-D7' });
    expect(w.text()).toContain('Added to the Manager · deliverable ENG-D7');
    w.unmount();
  });

  it('an old integer id reads "#12" in the option', async () => {
    const { api } = fakeApi({ ...base, 'bus.deliverables': () => [{ id: 12, title: 'Twelve', state: 'open' }], 'bus.tellManager': () => ({}) });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    expect(w.findAll('[data-test=tell-target] option').map((o) => o.text())).toEqual(['A new deliverable', '#12 Twelve']);
    w.unmount();
  });

  it('no selection starts a new deliverable (no deliverableId)', async () => {
    const { api, calls } = fakeApi({ ...base, 'bus.deliverables': () => rows, 'bus.tellManager': () => ({ deliverable: 'ENG-D9' }) });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    await tellWith(w, 'hi');
    expect(calls.find((c) => c.method === 'bus.tellManager')!.params).toEqual({ teamId: 'tm-3', text: 'hi' });
    expect(w.text()).toContain('Sent to the Manager · deliverable ENG-D9');
    w.unmount();
  });

  it('empty list hides the select; a failing list read still lets tells go', async () => {
    for (const bd of [() => [], () => { throw new Error('unknown method'); }, () => []]) {
      const { api, calls } = fakeApi({ ...base, 'bus.deliverables': bd, 'bus.tellManager': () => ({ deliverable: 1 }) });
      const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
      await flushPromises();
      expect(w.find('[data-test=tell-target]').exists()).toBe(false);
      await tellWith(w, 'x');
      expect(calls.some((c) => c.method === 'bus.tellManager')).toBe(true);
      w.unmount();
    }
  });

  it.each([['deliverable_not_open', 'has ended'], ['no_such_deliverable', 'not one of this team']])('refusal %s reloads the list and shows the text', async (code, words) => {
    let list = rows;
    const { api, calls } = fakeApi({ ...base, 'bus.deliverables': () => list, 'bus.tellManager': () => { list = [rows[0]!]; throw Object.assign(new Error('refused'), { code }); } });
    const w = mount(TeamView, { props: { team, api, pollMs: 60_000 } });
    await flushPromises();
    await w.get('[data-test=tell-target]').setValue((w.get('[data-test=tell-target]').findAll('option')[2]!.element as HTMLOptionElement).value);
    const before = calls.filter((c) => c.method === 'bus.deliverables').length;
    await tellWith(w, 'hi');
    expect(calls.filter((c) => c.method === 'bus.deliverables').length).toBeGreaterThan(before);
    expect(w.text()).toContain(words);
    expect(w.text()).toContain('ENG-D7');
    expect(w.findAll('[data-test=tell-target] option').map((o) => o.text())).toEqual(['A new deliverable', 'ENG-D5 Five']);
    expect((w.get('[data-test=tell-target]').element as HTMLSelectElement).value).toBe('');
    w.unmount();
  });
});

