// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import AlertBell from '../../src/renderer/src/components/AlertBell.vue';
import { remoteAccess } from '../../src/renderer/src/remoteAccess';
import type { TeamAlert } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';

// A "card" row of the bell: why each card was left out of Done, and Move to Done for all it names. Fakes only.
const alert = (cards?: TeamAlert['cards'], over: Partial<TeamAlert> = {}): TeamAlert =>
  ({ kind: 'card', title: 'Cards were left', team: 'payments', teamId: 'tm-pay', at: null, id: 'payments/ENG-D1', cards, ...over });
const one = [{ id: 'ENG-3', why: 'Nobody started it.' }];
const two = [...one, { id: 'ENG-4', why: "TesterWren's run was cut off before it finished." }];

function fakeApi(refuse: Record<string, string> = {}, gate?: Promise<void>) {
  const calls: [string, unknown][] = [];
  const api = {
    call: async (m: string, p: { id: string }) => {
      calls.push([m, p]);
      await gate;
      if (refuse[p.id]) throw new Error(refuse[p.id]);
      return {};
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}

async function open(a: TeamAlert, api: YawbleApi = fakeApi().api) {
  const w = mount(AlertBell, { props: { alerts: [a], api }, attachTo: document.body });
  await w.get('[data-test=alert-bell-button]').trigger('click');
  return w;
}
const whys = (w: Awaited<ReturnType<typeof open>>) => w.findAll('[data-test=alert-card-why]').map((e) => e.text());
const moved = (id: string) => ['board.move', { id, lane: 'done', note: 'Left out when its deliverable completed' }];

afterEach(() => { remoteAccess.value = 'full'; document.body.innerHTML = ''; });

describe('a card left out of Done, under the bell', () => {
  it('says why; with several cards, each card with its why', async () => {
    const single = await open(alert(one));
    expect(whys(single)).toEqual(['Nobody started it.']);
    single.unmount();
    const several = await open(alert(two));
    expect(whys(several)).toEqual(['Card ENG-3: Nobody started it.', "Card ENG-4: TesterWren's run was cut off before it finished."]);
    several.unmount();
  });

  it('a click on the why opens the alert, as the rest of the row', async () => {
    const a = alert(one);
    const w = await open(a);
    await w.get('[data-test=alert-card-why]').trigger('click');
    expect(w.emitted('open')).toEqual([[a]]);
    w.unmount();
  });

  it('Move to Done moves the one card with a note, then asks for the overview again', async () => {
    const f = fakeApi();
    const w = await open(alert(one), f.api);
    const button = w.get('[data-test=alert-card-done]');
    expect(button.element.tagName).toBe('BUTTON');
    expect(button.text()).toBe('Move to Done');
    await button.trigger('click');
    await flushPromises();
    expect(f.calls).toEqual([moved('ENG-3')]);
    expect(w.emitted('changed')).toHaveLength(1);
    expect(w.emitted('open')).toBeUndefined();
    w.unmount();
  });

  it('moves every card the row names, busy meanwhile and only once', async () => {
    let release!: () => void;
    const f = fakeApi({}, new Promise<void>((r) => { release = r; }));
    const w = await open(alert(two), f.api);
    const button = w.get('[data-test=alert-card-done]');
    await button.trigger('click');
    expect(button.attributes('aria-busy')).toBe('true');
    expect(button.attributes('disabled')).toBeDefined();
    expect(button.text()).toContain('Moving…');
    await button.trigger('click');
    release();
    await flushPromises();
    expect(f.calls).toEqual([moved('ENG-3'), moved('ENG-4')]);
    expect(w.emitted('changed')).toHaveLength(1);
    expect(button.attributes('aria-busy')).toBe('false');
    w.unmount();
  });

  it('shows a refusal of the second card on the row, the first stays moved and the overview is read again', async () => {
    const f = fakeApi({ 'ENG-4': 'the card is in that lane already' });
    const w = await open(alert(two), f.api);
    await w.get('[data-test=alert-card-done]').trigger('click');
    await flushPromises();
    expect(f.calls).toEqual([moved('ENG-3'), moved('ENG-4')]);
    expect(w.findAll('[data-test=alert-card-error]').map((e) => e.text())).toEqual(['Card ENG-4: the card is in that lane already']);
    expect(w.emitted('changed')).toHaveLength(1);
    // the overview read again names only the card left; the refusal stays on its row
    await w.setProps({ alerts: [alert(two.slice(1), { title: 'One card was left' })] });
    expect(whys(w)).toEqual(["TesterWren's run was cut off before it finished."]);
    expect(w.find('[data-test=alert-card-error]').exists()).toBe(true);
    w.unmount();
  });

  it('a read-only view says why and has no button', async () => {
    remoteAccess.value = 'read';
    const w = await open(alert(two));
    expect(whys(w)).toHaveLength(2);
    expect(w.find('[data-test=alert-card-done]').exists()).toBe(false);
    w.unmount();
  });

  it('an older core without cards, and any other kind, look as before', async () => {
    for (const a of [alert(undefined), alert(null), alert(null, { kind: 'question' })]) {
      const w = await open(a);
      expect(whys(w)).toEqual([]);
      expect(w.find('[data-test=alert-card-done]').exists()).toBe(false);
      expect(w.get('[data-test=alert-title]').text()).toBe('Cards were left');
      w.unmount();
    }
  });
});
