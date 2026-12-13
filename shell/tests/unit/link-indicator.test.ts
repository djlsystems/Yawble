// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { readFileSync } from 'node:fs';
import path from 'node:path';
import { beforeEach, describe, expect, it } from 'vitest';
import { screensLoaded } from './screens-loaded';
import App from '../../src/renderer/src/App.vue';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { LinkStatus } from '../../src/shared/coreTypes';

beforeEach(screensLoaded);

// The Cloud Link indicator in the top bar per link state (orange while awaiting an Org Admin, green connected, red
// offline, dim off), the awaiting view it opens with Cancel request, and the ended notice.

const OFF: LinkStatus = {
  state: 'off', url: null, defaultUrl: 'https://cloud.yawble.ai/', code: null, codeExpiresAt: null, awaiting: null, ended: null,
  instanceId: null, instanceName: null, org: null, workgroup: null, viewers: [], error: null,
};
const AWAITING: LinkStatus = { ...OFF, state: 'awaiting', url: 'https://cloud.yawble.ai/', awaiting: { org: 'Acme', workgroup: 'Platform', requestedBy: 'pat@example.com', expiresAt: '2026-12-12T18:00:00Z' } };

function fakeCore(start: LinkStatus) {
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let link: LinkStatus = { ...start };
  const api: YawbleApi = {
    getInfo: async () => { throw new Error('no'); },
    getAvailableBackends: async () => [],
    call: async (method: string, params?: Record<string, unknown>) => {
      calls.push({ method, params });
      switch (method) {
        case 'app.overview': return { slots: { running: 0, limit: 4, queued: 0 }, teams: [] } as any;
        case 'link.status': return link as any;
        case 'link.cancel': link = { ...OFF, ended: { outcome: 'cancelled', reason: 'You cancelled the request.', rule: null, at: null } }; return link as any;
        case 'link.dismissEnded': link = { ...link, ended: null }; return link as any;
        case 'agents.detect': return [] as any;
        case 'concierge.list': return [] as any;
        default: throw new Error(`unexpected ${method}`);
      }
    },
    onEvent: (l) => { listeners.add(l); return () => listeners.delete(l); },
    openTerminal: async () => {},
    pickFolder: async () => null,
    platform: 'win32',
  } as YawbleApi;
  const push = (s: Partial<LinkStatus>) => { link = { ...link, ...s }; for (const l of listeners) l({ event: 'link.state', data: link }); };
  return { api, calls, push, methods: () => calls.map((c) => c.method).filter((m) => ['link.status', 'link.cancel', 'link.dismissEnded', 'link.pair', 'link.forget'].includes(m)) };
}

const appCss = readFileSync(path.join(__dirname, '../../src/renderer/src/App.vue'), 'utf8');
const themeCss = readFileSync(path.join(__dirname, '../../src/renderer/src/styles.css'), 'utf8');

describe('the Cloud Link indicator per state', () => {
  it('takes the state as its class and says it in its title', async () => {
    const core = fakeCore(OFF);
    const w = mount(App, { props: { api: core.api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    const ind = () => w.get('[data-test=cloud-link-indicator]');
    expect(ind().classes()).toContain('off');
    for (const [state, title] of [
      ['starting', 'waiting for the attach request on the site'],
      ['awaiting', 'Waiting for an Org Admin of Acme to approve (requested by pat@example.com'],
      ['connecting', 'connecting'],
      ['connected', 'connected to https://cloud.yawble.ai/'],
      ['offline', 'not connected, retrying'],
      ['off', 'Cloud Link: off'],
    ] as const) {
      core.push(state === 'awaiting' ? AWAITING : { ...OFF, state, url: 'https://cloud.yawble.ai/' });
      await flushPromises();
      expect(ind().classes(), state).toContain(state);
      expect(ind().attributes('title'), state).toContain(title);
    }
    w.unmount();
  });

  it('colours: orange (theme warn) while awaiting, green connected, red offline, dim off; warn is set in light and dark', () => {
    const rule = (sel: string) => new RegExp(`${sel.replace(/\./g, '\\.')}\\s*\\{[^}]*\\}`).exec(appCss)?.[0] ?? '';
    expect(rule('.cloud-ind.awaiting')).toContain('color: var(--warn)');
    expect(rule('.cloud-ind.awaiting .cdot')).toContain('background: var(--warn)');
    expect(rule('.cloud-ind.connected')).toContain('color: var(--dot-ok)');
    expect(rule('.cloud-ind.offline .cdot')).toContain('background: var(--dot-bad)');
    expect(rule('.cloud-ind.off')).toContain('opacity');
    expect(appCss).not.toMatch(/\.cloud-ind\.(pairing|confirm)/);
    // --warn is a theme colour with its own light and dark value.
    const warns = [...themeCss.matchAll(/--warn:\s*(#[0-9a-f]{6})/gi)].map((m) => m[1]);
    expect(warns.length).toBe(2);
    expect(warns[0]).not.toBe(warns[1]);
  });

  it('restart while awaiting: the first link.status gives the orange icon, and a click opens the awaiting view with Cancel request', async () => {
    const core = fakeCore(AWAITING);
    const w = mount(App, { props: { api: core.api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=cloud-link-indicator]').classes()).toContain('awaiting');
    await w.get('[data-test=cloud-link-indicator]').trigger('click');
    await flushPromises();
    expect(document.querySelector('[data-test=link-awaiting-text]')!.textContent).toContain('Waiting for an Org Admin of Acme to approve');
    (document.querySelector('[data-test=link-cancel-request]') as HTMLButtonElement).click();
    await flushPromises();
    expect(core.methods()).toContain('link.cancel');
    // The dialog's answer reaches the window: the icon is off again, and the ended reason shows as a notice.
    expect(w.get('[data-test=cloud-link-indicator]').classes()).toContain('off');
    expect(w.get('[data-test=link-ended-notice]').text()).toContain('You cancelled the request.');
    w.unmount();
  });
});

describe('the ended notice', () => {
  it('shows the reason with its rule, opens the Cloud Link, and Dismiss calls link.dismissEnded', async () => {
    const core = fakeCore({ ...OFF, ended: { outcome: 'refused', reason: 'The plan allows 3 computers', rule: 'computer-limit', at: null } });
    const w = mount(App, { props: { api: core.api, pollMs: 60_000 }, attachTo: document.body });
    await flushPromises();
    expect(w.get('[data-test=link-ended-notice]').text()).toContain('Cloud Link: The plan allows 3 computers (rule: computer-limit)');
    await w.get('[data-test=link-ended-dismiss]').trigger('click');
    await flushPromises();
    expect(core.methods()).toEqual(['link.status', 'link.dismissEnded']);
    expect(w.find('[data-test=link-ended-notice]').exists()).toBe(false);
    w.unmount();
  });

  it('a pushed ended shows at once; none in a browser view', async () => {
    const core = fakeCore(AWAITING);
    const w = mount(App, { props: { api: core.api, pollMs: 60_000 } });
    await flushPromises();
    expect(w.find('[data-test=link-ended-notice]').exists()).toBe(false);
    core.push({ ...OFF, ended: { outcome: 'denied', reason: 'Robin denied the request', rule: null, at: null } });
    await flushPromises();
    expect(w.get('[data-test=link-ended-notice]').text()).toContain('Robin denied the request');
    w.unmount();

    const remote = fakeCore({ ...OFF, ended: { outcome: 'denied', reason: 'Robin denied the request', rule: null, at: null } });
    const v = mount(App, { props: { api: { ...remote.api, remote: true } as YawbleApi, pollMs: 60_000 } });
    await flushPromises();
    expect(v.find('[data-test=link-ended-notice]').exists()).toBe(false);
    v.unmount();
  });
});
