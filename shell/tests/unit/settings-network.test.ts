// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import SettingsView from '../../src/renderer/src/components/SettingsView.vue';
import NetworkSettings from '../../src/renderer/src/components/NetworkSettings.vue';
import type { YawbleApi } from '../../src/shared/ipc';

// Settings > Guardrails > Network: the built-in certificate-check hosts (network.certCheckHosts), read-only. The reply is
// the core's shape (Gateway/CertCheckHosts.cs ToJson): { port: 80, methods: ["GET","POST"], hosts: [{ pattern,
// authority, pathPrefix }] }, pathPrefix null = any path. A fake API only.
const reply = {
  port: 80, methods: ['GET', 'POST'], hosts: [
    { pattern: '*.lencr.org', authority: "Let's Encrypt", pathPrefix: null },
    { pattern: 'ocsp.digicert.com', authority: 'DigiCert', pathPrefix: null },
    { pattern: '*.microsoft.com', authority: 'Microsoft', pathPrefix: '/pki/' },
    { pattern: 'ocsp.msocsp.com', authority: 'Microsoft', pathPrefix: null },
  ],
};
function fakeApi(answer: () => unknown) {
  const calls: { method: string; params: unknown }[] = [];
  const api = {
    call: async (method: string, params?: unknown) => {
      calls.push({ method, params });
      if (method === 'network.certCheckHosts') return answer();
      throw new Error(`not in this fake: ${method}`);
    },
    onEvent: () => () => {},
  } as unknown as YawbleApi;
  return { api, calls };
}
const hosts = (w: ReturnType<typeof mount>) => w.findAll('[data-test=cert-check-host]').map((h) => ({
  pattern: h.get('[data-test=cert-check-pattern]').text(),
  authority: h.get('[data-test=cert-check-authority]').text(),
  path: h.find('[data-test=cert-check-path]').exists() ? h.get('[data-test=cert-check-path]').text() : null,
}));

describe('Settings > Guardrails > Network: the certificate-check hosts', () => {
  it('lists each host with its pattern, authority and path limit; says plain http port 80, GET or POST; read-only', async () => {
    const { api, calls } = fakeApi(() => reply);
    const w = mount(NetworkSettings, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(true));
    expect(calls).toEqual([{ method: 'network.certCheckHosts', params: undefined }]);
    expect(hosts(w)).toEqual([
      { pattern: '*.lencr.org', authority: "Let's Encrypt", path: null },
      { pattern: 'ocsp.digicert.com', authority: 'DigiCert', path: null },
      { pattern: '*.microsoft.com', authority: 'Microsoft', path: 'only /pki/' },
      { pattern: 'ocsp.msocsp.com', authority: 'Microsoft', path: null },
    ]);
    const how = w.get('[data-test=cert-check-how]').text();
    expect(how).toContain('Plain http on port 80 only');
    expect(how).toContain('GET or POST');
    // Nothing to change: no field, no button (an (i) only explains).
    expect(w.findAll('input, textarea, select, button:not(.infotip-btn)')).toHaveLength(0);
    w.unmount();
  });

  it('states the known gap: oneocsp.microsoft.com is not listed', async () => {
    const { api } = fakeApi(() => reply);
    const w = mount(NetworkSettings, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(true));
    expect(w.get('[data-test=cert-check-gap]').text()).toContain('oneocsp.microsoft.com');
    expect(w.get('[data-test=cert-check-gap]').text()).toContain('is not listed');
    expect(hosts(w).map((h) => h.pattern)).not.toContain('oneocsp.microsoft.com');
    w.unmount();
  });

  it.each([
    ['the call fails', () => { throw new Error('unknown method network.certCheckHosts'); }, 'unknown method network.certCheckHosts'],
    ['the reply is null', () => null, 'the reply was not a list of hosts'],
    ['the hosts are not a list', () => ({ port: 80, methods: ['GET'], hosts: 'all' }), 'the reply was not a list of hosts'],
  ])('when %s: a plain line, never an empty list', async (_, answer, says) => {
    const { api } = fakeApi(answer);
    const w = mount(NetworkSettings, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-error]').exists()).toBe(true));
    expect(w.get('[data-test=cert-check-error]').text()).toBe(`Could not read the certificate-check hosts: ${says}`);
    expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(false);
    expect(w.find('[data-test=cert-check-none]').exists()).toBe(false);
    // The gap is still said: it does not depend on the reply.
    expect(w.find('[data-test=cert-check-gap]').exists()).toBe(true);
    w.unmount();
  });

  it('skips a malformed host entry and keeps the rest', async () => {
    const { api } = fakeApi(() => ({ ...reply, hosts: [null, 7, { authority: 'Nobody' }, { pattern: '', authority: 'x' }, reply.hosts[2]] }));
    const w = mount(NetworkSettings, { props: { api } });
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(true));
    expect(hosts(w)).toEqual([{ pattern: '*.microsoft.com', authority: 'Microsoft', path: 'only /pki/' }]);
    w.unmount();
  });

  it('is under Settings > Guardrails > Network, not a Settings tab of its own', async () => {
    const doc = {
      filesystem: { grantableRoots: [], readonly: [], readwrite: [], denied: [] }, network: { allowHosts: [] },
      compute: { wallTimeoutSec: 3600, idleTimeoutSec: 600 }, ui: { clipboard: 'none' }, app: { maxConcurrentAgents: 4, backend: 'sandbox' },
    };
    const api = {
      call: async (method: string) => {
        if (method === 'network.certCheckHosts') return reply;
        if (method === 'policy.getGlobal') return doc;
        if (method === 'guardrail.get') return { state: 'none', error: null };
        throw new Error(`not in this fake: ${method}`);
      },
      onEvent: () => () => {},
    } as unknown as YawbleApi;
    const w = mount(SettingsView, { props: { api, tab: 'globalPolicy', teams: [] } });
    expect(w.find('[data-test=open-network]').exists()).toBe(false);
    await vi.waitFor(() => expect(w.find('[data-test=guardrails-tab-network]').exists()).toBe(true));
    await w.get('[data-test=guardrails-tab-network]').trigger('click');
    await vi.waitFor(() => expect(w.find('[data-test=cert-check-hosts]').exists()).toBe(true));
    expect(w.get('[data-test=settings-network]').text()).toContain('Certificate checks');
    await flushPromises();
    w.unmount();
  });
});
