// @vitest-environment happy-dom
// The Deliverables page against the phone-remote fake core (tests/e2e/phone/fake-core.ts), which refuses a
// deliverables.list parameter it does not know as the contract's bad_params: the page's own requests (tz included) must
// be ones the fake answers, or every e2e spec on the page sees "unknown parameter" instead of its rows and pane.
import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, describe, expect, it } from 'vitest';
import type { TeamSummary } from '../../src/shared/coreTypes';
import type { YawbleApi } from '../../src/shared/ipc';
import DeliverablesView from '../../src/renderer/src/deliverables/DeliverablesView.vue';
import { createFakeCore } from '../e2e/phone/fake-core';

enableAutoUnmount(afterEach);
afterEach(() => { localStorage.clear(); location.hash = ''; });

const ZONE = Intl.DateTimeFormat().resolvedOptions().timeZone;

function core() {
  const c = createFakeCore();
  c.setAsks(false);
  let id = 0;
  const sent: { method: string; params: any }[] = [];
  const raw = (method: string, params?: unknown): { result?: any; error?: { code: string; message: string } } =>
    JSON.parse(c.answer(JSON.stringify({ id: ++id, method, params }))!);
  const api = {
    call: async (method: string, params?: unknown) => {
      sent.push({ method, params });
      const r = raw(method, params);
      if (r.error) throw Object.assign(new Error(r.error.message), { code: r.error.code });
      return r.result;
    },
  } as unknown as YawbleApi;
  return { c, raw, api, sent };
}
async function page(api: YawbleApi, props: Record<string, unknown> = {}) {
  const w = mount(DeliverablesView, { props: { teams: [{ id: 'tm1', name: 'payments' }] as TeamSummary[], api, pollMs: 600_000, ...props }, attachTo: document.body });
  await flushPromises();
  return w;
}

describe('the fake core answers the Deliverables page as the core does', () => {
  it('deliverables.list takes tz like the core: a zone id is answered, anything but text is bad_params in the core\'s words', () => {
    const { raw } = core();
    expect(raw('deliverables.list', { state: 'open', limit: 500, tz: ZONE }).result.deliverables.length).toBeGreaterThan(0);
    expect(raw('deliverables.list', { state: 'open', tz: 'Europe/London' }).error).toBeUndefined();
    expect(raw('deliverables.list', { state: 'open', tz: 5 }).error).toEqual({ code: 'bad_params', message: 'tz must be an IANA time zone id, like Europe/London' });
    // Still the contract's request: a parameter neither knows stays refused.
    expect(raw('deliverables.list', { state: 'open', zone: ZONE }).error).toEqual({ code: 'bad_params', message: 'unknown parameter zone' });
  });

  it('the page sends tz and shows the fake\'s rows, with no error line', async () => {
    const { api, sent } = core();
    const w = await page(api);
    const list = sent.filter((s) => s.method === 'deliverables.list');
    expect(list.length).toBeGreaterThan(0);
    expect(list.every((s) => s.params.tz === ZONE)).toBe(true);
    expect(w.findAll('[data-test=deliverables-row]').length).toBeGreaterThan(0);
    expect(w.text()).not.toContain('unknown parameter');
  });

  it('a deliverable asked for by id (#deliverable=N) opens its pane from the fake\'s answer', async () => {
    const { api } = core();
    const w = await page(api, { request: { deliverable: 'ENG-D10', seq: 1 } });
    await flushPromises();
    const pane = w.get('[data-test=deliverable-pane]');
    expect(pane.attributes('data-id')).toBe('ENG-D10');
    expect(pane.get('[data-test=deliverable-pane-title]').text()).toBe('Partial refunds');
  });

  it('a row click opens its pane', async () => {
    const { api } = core();
    const w = await page(api);
    expect(w.find('[data-test=deliverable-pane]').exists()).toBe(false);
    await w.get('[data-test=deliverables-row][data-wf="ENG-D10"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=deliverable-pane]').attributes('data-id')).toBe('ENG-D10');
  });
});
