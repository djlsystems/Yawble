// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import BoardCardItem from '../../src/renderer/src/board/BoardCardItem.vue';
import { retryDeliverables, retryLabel } from '../../src/renderer/src/board/cards';
import NetworkAsks from '../../src/renderer/src/components/NetworkAsks.vue';
import NetworkSettings from '../../src/renderer/src/components/NetworkSettings.vue';
import type { BoardCard, NetworkAsk } from '../../src/shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';

// A tester's verify of the shell side of retry in place and the certificate-check list: the retry chip for every shape
// of "retries", Settings > Guardrails > Network for good, failed and malformed replies, and Needs you counting only pending asks.
// Fakes only, no core.

const at = '2026-12-02T20:00:00Z';
const card = (over: Record<string, unknown> = {}): BoardCard => ({
  id: 7, team: 'payments', teamId: 1, member: 'DeveloperPriya', item: null, title: 'Restore the packages', body: '', status: 'done',
  lane: 'done', placed: false, awaitingManager: false, deliverable: 12, createdAt: at, updatedAt: at, trailCount: 0, ...over,
} as unknown as BoardCard);
const chip = (over: Record<string, unknown>) => {
  const w = mount(BoardCardItem, { props: { card: card(over) } });
  const c = w.find('[data-test=card-retry]');
  const text = c.exists() ? c.text() : null;
  w.unmount();
  return text;
};

describe('the retry chip: every shape of retries', () => {
  it.each([
    ['missing', {}],
    ['undefined', { retries: undefined }],
    ['null', { retries: null }],
    ['[]', { retries: [] }],
    ['a string', { retries: '15' }],
    ['a number', { retries: 15 }],
    ['an object', { retries: { deliverable: 15 } }],
    ['true', { retries: true }],
    ['only bad entries', { retries: [null, undefined, 15, '15', [15], { deliverable: '15' }, { deliverable: null }, { deliverable: 0 },
      { deliverable: -1 }, { deliverable: 2.5 }, { deliverable: NaN }, { deliverable: Infinity }, { deliverable: 2 ** 53 }, { deliverable: true }, {}, { at }]}],
  ])('%s: no chip, the card still shows', (_, over) => {
    expect(chip(over)).toBeNull();
    expect(retryDeliverables(over as { retries?: unknown })).toEqual([]);
    expect(retryLabel(over as { retries?: unknown })).toBeNull();
  });

  it('good entries among bad ones are shown once each, in the core order', () => {
    expect(chip({ retries: [{ deliverable: 21, at }, null, { deliverable: '9' }, { deliverable: 15 }, { deliverable: 21, at }, 'x'] }))
      .toBe('Retried in deliverables 21 and 15');
    expect(chip({ retries: [{ deliverable: 15, at }, { deliverable: 15, at }] })).toBe('Retried in deliverable 15');
    expect(chip({ retries: [{ deliverable: Number.MAX_SAFE_INTEGER }] })).toBe(`Retried in deliverable ${Number.MAX_SAFE_INTEGER}`);
  });

  it('a cyclic entry does not break the card', () => {
    const cyclic: Record<string, unknown> = { deliverable: 33 };
    cyclic.self = cyclic;
    expect(chip({ retries: [cyclic] })).toBe('Retried in deliverable 33');
  });

  it('the chip text is plain text, never markup', () => {
    const w = mount(BoardCardItem, { props: { card: card({ retries: [{ deliverable: 15 }], title: '<img src=x onerror=alert(1)>' }) } });
    expect(w.find('img').exists()).toBe(false);
    w.unmount();
  });
});

// ------------------------------------------------------------------ Settings > Guardrails > Network

function certApi(answer: () => unknown) {
  const calls: string[] = [];
  const api = {
    call: async (method: string) => {
      calls.push(method);
      if (method === 'network.certCheckHosts') return answer();
      throw new Error(`not in this fake: ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}
const settled = async (w: ReturnType<typeof mount>) => {
  await vi.waitFor(() => expect(w.find('[data-test=cert-check-error]').exists() || w.find('[data-test=cert-check-how]').exists()).toBe(true));
  await flushPromises();
};

describe('Settings > Guardrails > Network', () => {
  it('shows the core shape: every pattern, authority, the /pki/ limit, port and methods; read-only', async () => {
    const reply = {
      port: 80, methods: ['GET', 'POST'], hosts: [
        { pattern: '*.lencr.org', authority: "Let's Encrypt", pathPrefix: null },
        { pattern: '*.microsoft.com', authority: 'Microsoft', pathPrefix: '/pki/' },
        { pattern: 'ocsp.msocsp.com', authority: 'Microsoft', pathPrefix: null },
      ],
    };
    const { api, calls } = certApi(() => reply);
    const w = mount(NetworkSettings, { props: { api } });
    await settled(w);
    expect(calls).toEqual(['network.certCheckHosts']);
    expect(w.findAll('[data-test=cert-check-pattern]').map((p) => p.text())).toEqual(['*.lencr.org', '*.microsoft.com', 'ocsp.msocsp.com']);
    expect(w.findAll('[data-test=cert-check-path]').map((p) => p.text())).toEqual(['only /pki/']);
    expect(w.get('[data-test=cert-check-how]').text()).toContain('port 80');
    expect(w.get('[data-test=cert-check-how]').text()).toContain('GET or POST');
    // Read-only: no field and no button, apart from the (i) that explains.
    expect(w.findAll('input, textarea, select, button:not(.infotip-btn)')).toHaveLength(0);
    w.unmount();
  });

  it.each([
    ['a rejected call', () => { throw new Error('core unreachable'); }, 'core unreachable'],
    ['a rejected promise', () => Promise.reject(new Error('timed out')), 'timed out'],
    ['undefined', () => undefined, 'the reply was not a list of hosts'],
    ['null', () => null, 'the reply was not a list of hosts'],
    ['a string', () => 'hosts', 'the reply was not a list of hosts'],
    ['a number', () => 80, 'the reply was not a list of hosts'],
    ['a bare array', () => [{ pattern: '*.lencr.org', authority: 'x', pathPrefix: null }], 'the reply was not a list of hosts'],
    ['hosts missing', () => ({ port: 80, methods: ['GET'] }), 'the reply was not a list of hosts'],
    ['hosts null', () => ({ port: 80, methods: ['GET'], hosts: null }), 'the reply was not a list of hosts'],
    ['hosts an object', () => ({ port: 80, methods: ['GET'], hosts: { pattern: '*.lencr.org' } }), 'the reply was not a list of hosts'],
  ])('%s: one plain error line, no list', async (_, answer, says) => {
    const { api } = certApi(answer);
    const w = mount(NetworkSettings, { props: { api } });
    await settled(w);
    expect(w.get('[data-test=cert-check-error]').text()).toBe(`Could not read the certificate-check hosts: ${says}`);
    expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(false);
    expect(w.find('[data-test=cert-check-how]').exists()).toBe(false);
    w.unmount();
  });

  it('bad port, methods and entries fall back to what the gateway does; markup in a pattern stays text', async () => {
    const { api } = certApi(() => ({
      port: 'eighty', methods: 'GET', hosts: [
        null, 'ocsp.digicert.com', { pattern: 7 }, { pattern: '' }, { pattern: '<b>x</b>', authority: 5, pathPrefix: '' },
        { pattern: 'ocsp.digicert.com', authority: 'DigiCert', pathPrefix: 9 },
      ],
    }));
    const w = mount(NetworkSettings, { props: { api } });
    await settled(w);
    expect(w.find('[data-test=cert-check-error]').exists()).toBe(false);
    expect(w.findAll('[data-test=cert-check-pattern]').map((p) => p.text())).toEqual(['<b>x</b>', 'ocsp.digicert.com']);
    expect(w.find('b').exists()).toBe(false);
    expect(w.findAll('[data-test=cert-check-path]')).toHaveLength(0);
    expect(w.get('[data-test=cert-check-how]').text()).toContain('port 80');
    expect(w.get('[data-test=cert-check-how]').text()).toContain('GET or POST');
    w.unmount();
  });

  it('an empty list says none are built in, never a blank list', async () => {
    const { api } = certApi(() => ({ port: 80, methods: ['GET', 'POST'], hosts: [] }));
    const w = mount(NetworkSettings, { props: { api } });
    await settled(w);
    expect(w.find('[data-test=cert-check-none]').exists()).toBe(true);
    expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(false);
    w.unmount();
  });
});

// ------------------------------------------------------------------ Needs you: pending rows only

function asksApi(rows: () => unknown) {
  const listeners: ((e: CoreEvent) => void)[] = [];
  const api = {
    call: async (method: string) => {
      if (method === 'network.asks') return rows();
      throw new Error(`unexpected ${method}`);
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.push(l); return () => { listeners.splice(listeners.indexOf(l), 1); }; },
  } as unknown as YawbleApi;
  const emit = (event: string) => { for (const l of [...listeners]) l({ event, data: null }); };
  return { api, emit };
}
const ask = (over: Partial<NetworkAsk> = {}): NetworkAsk => ({
  id: 7, at, teamId: 1, team: 'Alpha', member: 'Alpha/Priya', memberName: 'Priya', host: 'api.nuget.org', reason: null, method: 'CONNECT',
  pathSample: null, count: 1, lastSeen: at, hint: null, deliverable: 12, state: 'pending', scope: null, decidedBy: null, decidedAt: null,
  plainHttp: false, choices: ['agent', 'team', 'everywhere', 'deny'], ...over,
} as NetworkAsk);

describe('Needs you: only pending network asks', () => {
  it('each non-pending state, a gateway row, null and junk are no card and no count', async () => {
    let rows: unknown = [
      ask({ id: 1, state: 'allowed' as NetworkAsk['state'] }), ask({ id: 2, state: 'denied' as NetworkAsk['state'] }),
      ask({ id: 3, state: 'closed' as NetworkAsk['state'] }), ask({ id: 4, state: 'PENDING' as NetworkAsk['state'] }),
      ask({ id: 5, state: undefined as unknown as NetworkAsk['state'] }), ask({ id: 6, state: 'cert-check' as NetworkAsk['state'] }),
      { id: 8, kind: 'cert-check', vhost: 'ocsp.digicert.com', status: 200, count: 4 }, null, 7, 'x', [ask({ id: 9 })],
      ask({ id: 10, host: 'registry.npmjs.org' }),
    ];
    const { api, emit } = asksApi(() => rows);
    const w = mount(NetworkAsks, { props: { api, pollMs: 60_000, banner: true } });
    await flushPromises();
    expect(w.findAll('[data-test=network-ask]').map((c) => c.attributes('data-id'))).toEqual(['10']);
    expect(w.emitted('count')?.at(-1)).toEqual([1]);

    for (const bad of [null, undefined, {}, 'pending', 3, { asks: [ask()] }]) {
      rows = bad;
      emit('network.asksChanged');
      await flushPromises();
      expect(w.find('[data-test=network-ask]').exists()).toBe(false);
      expect(w.emitted('count')?.at(-1)).toEqual([0]);
    }

    rows = [ask({ id: 11 })];
    emit('network.asksChanged');
    await flushPromises();
    expect(w.emitted('count')?.at(-1)).toEqual([1]);
    w.unmount();
  });

  it('a failing read shows nothing and counts nothing', async () => {
    const { api } = asksApi(() => { throw new Error('older core'); });
    const w = mount(NetworkAsks, { props: { api, pollMs: 60_000, banner: true } });
    await flushPromises();
    expect(w.find('[data-test=network-ask]').exists()).toBe(false);
    expect(w.emitted('count')?.at(-1)).toEqual([0]);
    w.unmount();
  });
});
