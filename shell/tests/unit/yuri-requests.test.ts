// @vitest-environment happy-dom
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import YuriRequestDialog from '../../src/renderer/src/components/YuriRequestDialog.vue';
import LinkDevicesSection from '../../src/renderer/src/components/LinkDevicesSection.vue';
import { closedYuriIds, devicesOf, paramsText, PARAMS_MAX, visible } from '../../src/renderer/src/linkDevices';
import type { CoreEvent, YawbleApi } from '../../src/shared/ipc';
import type { LinkDevices, LinkYuriRequest } from '../../src/shared/methods';

// Yuri's call signed by a browser key this computer has not approved: the prompt in the window and the list in
// Settings › Cloud Link. The fake core answers like the contract: link.devices carries yuriRequests, the
// link.devicesChanged push the same, and link.answerYuriRequest {id, approve} answers link.devices without the request.

const KID = 'e'.repeat(64);

function yuriOf(id: string, over: Partial<LinkYuriRequest> = {}): LinkYuriRequest {
  const at = Date.now();
  return {
    id, user: 'ana@acme.com', method: 'settings.set', params: '{"key":"power.plan","value":"Balanced"}', kid: KID,
    fingerprint: 'A1B2-C3D4-E5F6-0718', requestedAt: new Date(at).toISOString(), expiresAt: new Date(at + 60_000).toISOString(), ...over,
  };
}

function start(yuriRequests: LinkYuriRequest[] = []): LinkDevices {
  return { signing: 'warn', signingManagedBy: null, people: [], pending: [], yuriRequests, denied: [],
    adminKeys: [], offeredKeys: [], revokedKeys: [], storesFull: false, cloudApprovals: true, keysAt: null, attachOffer: null, notices: [] };
}

const coded = (code: string, message: string) => Object.assign(new Error(message), { code });

function fake(initial: unknown = start(), opts: { remote?: boolean } = {}) {
  let state = structuredClone(initial) as LinkDevices;
  const calls: { method: string; params: any }[] = [];
  const listeners = new Set<(e: CoreEvent) => void>();
  let refuse: Error | null = null;
  /** When set, the next answer waits for this promise. */
  let hold: Promise<void> | null = null;
  const api = {
    ...(opts.remote ? { remote: true } : {}),
    call: async (method: string, params?: any) => {
      calls.push({ method, params });
      if (hold) { const h = hold; hold = null; await h; }
      if (refuse) { const e = refuse; refuse = null; throw e; }
      switch (method) {
        case 'link.devices': break;
        case 'link.answerYuriRequest': state = { ...state, yuriRequests: state.yuriRequests.filter((r) => r.id !== params.id) }; break;
        default: throw new Error(`unexpected ${method}`);
      }
      return structuredClone(state) as any;
    },
    onEvent: (l: (e: CoreEvent) => void) => { listeners.add(l); return () => listeners.delete(l); },
  } as unknown as YawbleApi;
  const push = (next: Partial<LinkDevices>) => {
    state = { ...state, ...next };
    for (const l of listeners) l({ event: 'link.devicesChanged', data: structuredClone(state) });
  };
  return {
    api, calls, push, listeners,
    refuseNext: (e: Error) => { refuse = e; },
    holdNext: () => { let release!: () => void; hold = new Promise<void>((r) => { release = r; }); return () => release(); },
  };
}

const prompt = (w: ReturnType<typeof mount>) => w.find('[data-test=yuri-request]');
const title = () => document.querySelector('.modal h2')?.textContent ?? '';

beforeEach(() => { closedYuriIds.value = new Set(); document.body.innerHTML = ''; });
afterEach(() => { vi.useRealTimers(); });

describe('the Yuri prompt in the window', () => {
  it('shows nothing until the push brings a request, then the prompt with the design text', async () => {
    const f = fake();
    const w = mount(YuriRequestDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    expect(f.calls.map((c) => c.method)).toEqual(['link.devices']);
    expect(prompt(w).exists()).toBe(false);

    f.push({ yuriRequests: [yuriOf('y1')] });
    await flushPromises();
    expect(prompt(w).attributes('data-id')).toBe('y1');
    expect(title()).toBe('ana@acme.com wants to run an action on this computer through Yuri');
    expect(w.get('[data-test=yuri-request-method]').text()).toBe('settings.set');
    expect(w.get('[data-test=yuri-request-fingerprint]').text()).toBe('A1B2-C3D4-E5F6-0718');
    expect(w.text()).toContain('From a browser with key A1B2-C3D4-E5F6-0718');
    expect(w.get('[data-test=yuri-request-explain]').text())
      .toBe('Approving lets this browser run actions as ana@acme.com on this computer, as the remote view does.');
    // Not now first, the primary Approve this browser and run second; both real buttons (keyboard reachable).
    const buttons = w.findAll('.buttons button');
    expect(buttons.map((b) => b.text())).toEqual(['Not now', 'Approve this browser and run']);
    expect(buttons[1].classes()).toContain('primary');
    // The focus starts on Not now: Enter never approves by accident.
    expect(document.activeElement?.getAttribute('data-test')).toBe('yuri-request-decline');
    w.unmount();
  });

  it('shows a request link.devices already has when it mounts', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).attributes('data-id')).toBe('y1');
  });

  it('Approve this browser and run sends link.answerYuriRequest {id, approve: true} and closes', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=yuri-request-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerYuriRequest', params: { id: 'y1', approve: true } });
    expect(prompt(w).exists()).toBe(false);
  });

  it('Not now sends link.answerYuriRequest {id, approve: false}, then shows the next request', async () => {
    const f = fake(start([yuriOf('y1'), yuriOf('y2', { user: 'bo@acme.com' })]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    await w.get('[data-test=yuri-request-decline]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerYuriRequest', params: { id: 'y1', approve: false } });
    expect(prompt(w).attributes('data-id')).toBe('y2');
  });

  it('an answer whose request is gone says so, and closes', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('not_found', 'no such request'));
    await w.get('[data-test=yuri-request-approve]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=yuri-request-error]').text()).toBe('This request is no longer waiting: it expired or was answered. Nothing was run.');
    expect(w.find('[data-test=yuri-request-approve]').exists()).toBe(false);
    expect(f.calls.at(-1)?.method).toBe('link.devices');
    await w.get('[data-test=yuri-request-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('the gone note closes by itself after a few seconds', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('not_found', 'no such request'));
    await w.get('[data-test=yuri-request-decline]').trigger('click');
    await flushPromises();
    expect(w.find('[data-test=yuri-request-error]').exists()).toBe(true);
    vi.advanceTimersByTime(6100);
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('another refusal stays in the prompt with both buttons', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    f.refuseNext(coded('link_off', 'Cloud Link is off.'));
    await w.get('[data-test=yuri-request-approve]').trigger('click');
    await flushPromises();
    expect(w.get('[data-test=yuri-request-error]').text()).toContain('Cloud Link is off.');
    expect(w.find('[data-test=yuri-request-approve]').exists()).toBe(true);
  });

  it('Escape and ✕ do nothing while an answer is on its way; ✕ then closes it unanswered', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    const release = f.holdNext();
    f.refuseNext(coded('link_off', 'Cloud Link is off.'));
    await w.get('[data-test=yuri-request-approve]').trigger('click');
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
    await w.get('[data-test=modal-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(true);
    expect(w.get('[data-test=yuri-request-approve]').attributes('disabled')).toBeDefined();
    release();
    await flushPromises();
    expect(w.find('[data-test=yuri-request-error]').exists()).toBe(true);
    await w.get('[data-test=modal-close]').trigger('click');
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    // Closed, not answered.
    expect(f.calls.filter((c) => c.method === 'link.answerYuriRequest')).toHaveLength(1);
    expect(closedYuriIds.value.has('y1')).toBe(true);
    w.unmount();
  });

  it('closes when the push drops the request (answered elsewhere) and never shows an expired one', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    f.push({ yuriRequests: [] });
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    f.push({ yuriRequests: [yuriOf('old', { expiresAt: new Date(Date.now() - 1000).toISOString() })] });
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('closes when the request shown reaches its expiresAt', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'Date'] });
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).exists()).toBe(true);
    vi.advanceTimersByTime(61_000);
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });
});

describe('the details, as text', () => {
  it('show details reveals the params as pretty JSON, with aria-expanded', async () => {
    const f = fake(start([yuriOf('y1')]));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    const toggle = w.get('[data-test=yuri-request-details]');
    expect(w.find('[data-test=yuri-request-params]').exists()).toBe(false);
    expect(toggle.attributes('aria-expanded')).toBe('false');
    await toggle.trigger('click');
    expect(toggle.attributes('aria-expanded')).toBe('true');
    expect(w.get('[data-test=yuri-request-params]').text()).toBe('{\n  "key": "power.plan",\n  "value": "Balanced"\n}');
  });

  it('markup in the params, method and user is text, never elements', async () => {
    const f = fake(start([yuriOf('y1', {
      user: '<b>x</b>@acme.com', method: '<img src=x onerror=alert(1)>', params: '{"html":"<script>alert(1)</script>"}',
    })]));
    const w = mount(YuriRequestDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=yuri-request-details]').trigger('click');
    const box = w.get('[data-test=yuri-request]').element;
    expect(box.querySelector('img, script, b')).toBeNull();
    expect(w.get('[data-test=yuri-request-method]').text()).toBe('<img src=x onerror=alert(1)>');
    expect(w.get('[data-test=yuri-request-params]').text()).toContain('"html": "<script>alert(1)</script>"');
    expect(title()).toBe('<b>x</b>@acme.com wants to run an action on this computer through Yuri');
    w.unmount();
  });

  it('control and bidi characters are shown as their codes, in the params, method and title', async () => {
    const rlo = String.fromCharCode(0x202e);
    const bell = String.fromCharCode(0x07);
    const zw = String.fromCharCode(0x200b);
    const f = fake(start([yuriOf('y1', {
      user: `ana${rlo}moc.emca@`, method: `settings${zw}.set`, params: JSON.stringify({ name: `a${rlo}b`, raw: `x${bell}y` }),
    })]));
    const w = mount(YuriRequestDialog, { props: { api: f.api }, attachTo: document.body });
    await flushPromises();
    await w.get('[data-test=yuri-request-details]').trigger('click');
    const shown = w.get('[data-test=yuri-request-params]').text();
    expect(shown).toContain('"name": "a\\u202Eb"');
    // JSON's own escape for the bell stays as JSON wrote it.
    expect(shown).toContain('"raw": "x\\u0007y"');
    expect(shown).not.toContain(rlo);
    expect(w.get('[data-test=yuri-request-method]').text()).toBe('settings\\u200B.set');
    expect(title()).toContain('ana\\u202Emoc.emca@');
    expect(title()).not.toContain(rlo);
    w.unmount();
  });

  it('params that are not JSON are shown as sent, made visible; long params are capped and counted', () => {
    const rli = String.fromCharCode(0x2067);
    expect(paramsText(`not json ${rli}`)).toBe('not json \\u2067');
    const long = JSON.stringify({ blob: 'x'.repeat(PARAMS_MAX * 2) });
    const shown = paramsText(long);
    expect(shown.length).toBeLessThan(PARAMS_MAX + 60);
    expect(shown).toMatch(/… \(\d+ more characters\)$/);
    expect(visible('tab\tand\nnewline')).toBe('tab\tand\nnewline');
  });
});

describe('an older core and the remote view', () => {
  it('an older core without yuriRequests: no prompt, no error, and the lists read as []', async () => {
    const f = fake({ signing: 'warn', people: [], pending: [] });
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
    expect(devicesOf({ signing: 'warn', people: [], pending: [] }).yuriRequests).toEqual([]);
    expect(devicesOf(undefined).yuriRequests).toEqual([]);
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(s.find('[data-test=link-yuri]').exists()).toBe(false);
    expect(s.find('[data-test=link-devices-error]').exists()).toBe(false);
  });

  it('a core without link.devices at all: nothing shown', async () => {
    const f = fake();
    f.refuseNext(coded('unknown_method', 'Unknown method link.devices'));
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    expect(prompt(w).exists()).toBe(false);
  });

  it('in a remote view the prompt asks nothing, listens to nothing and shows nothing', async () => {
    const f = fake(start([yuriOf('y1')]), { remote: true });
    const w = mount(YuriRequestDialog, { props: { api: f.api } });
    await flushPromises();
    expect(f.calls).toEqual([]);
    expect(f.listeners.size).toBe(0);
    expect(prompt(w).exists()).toBe(false);
  });
});

describe('the window mounts the prompt, a remote view does not (App.vue)', { timeout: 30_000 }, () => {
  function appApi(remote: boolean, calls: string[]): YawbleApi {
    return {
      ...(remote ? { remote: true } : { platform: 'win32' }),
      getInfo: async () => { throw new Error('no'); },
      getAvailableBackends: async () => [],
      call: async (method: string) => {
        calls.push(method);
        switch (method) {
          case 'app.overview': return { slots: { running: 0, limit: 8, queued: 0 }, teams: [] } as any;
          case 'link.status': return { state: 'off', viewers: [] } as any;
          case 'link.devices': return start([yuriOf('y1')]) as any;
          default: return [] as any;
        }
      },
      onEvent: () => () => {},
      openTerminal: async () => {},
    } as unknown as YawbleApi;
  }

  async function app(remote: boolean) {
    vi.resetModules();
    vi.stubGlobal('matchMedia', () => ({ matches: false, addEventListener: () => {}, removeEventListener: () => {} }));
    (window as any).yawble = remote ? { remote: true } : { setTheme: () => {} };
    const calls: string[] = [];
    const App = (await import('../../src/renderer/src/App.vue')).default;
    const w = mount(App, { props: { api: appApi(remote, calls), pollMs: 60_000 }, attachTo: document.body });
    for (let i = 0; i < 20 && !document.querySelector('[data-test=yuri-request]'); i++) {
      await flushPromises();
      await new Promise((r) => setTimeout(r, 10));
    }
    return { w, calls };
  }

  afterEach(() => { document.body.innerHTML = ''; delete (window as any).yawble; vi.unstubAllGlobals(); });

  it('the window shows the prompt from link.devices', async () => {
    const { w } = await app(false);
    expect(document.querySelector('[data-test=yuri-request]')).not.toBeNull();
    w.unmount();
  });

  it('a remote view never shows it', async () => {
    const { w } = await app(true);
    expect(document.querySelector('[data-test=yuri-request]')).toBeNull();
    w.unmount();
  });
});

describe('Settings › Cloud Link lists the waiting Yuri requests', () => {
  it('lists each with the same two answers, and a closed prompt stays listed', async () => {
    const f = fake(start([yuriOf('y1'), yuriOf('y2', { user: 'bo@acme.com', method: 'files.write' })]));
    closedYuriIds.value = new Set(['y1']);
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    const rows = s.findAll('[data-test=link-yuri-row]');
    expect(rows.map((r) => r.attributes('data-id'))).toEqual(['y1', 'y2']);
    expect(rows[0].text()).toContain('ana@acme.com wants to run settings.set on this computer through Yuri');
    expect(rows[0].text()).toContain('From a browser with key A1B2-C3D4-E5F6-0718');
    expect(rows[0].findAll('button').map((b) => b.text())).toEqual(['Not now', 'Approve this browser and run']);

    await rows[0].get('[data-test=link-yuri-approve]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerYuriRequest', params: { id: 'y1', approve: true } });
    expect(s.findAll('[data-test=link-yuri-row]').map((r) => r.attributes('data-id'))).toEqual(['y2']);

    await s.get('[data-test=link-yuri-decline]').trigger('click');
    await flushPromises();
    expect(f.calls.at(-1)).toEqual({ method: 'link.answerYuriRequest', params: { id: 'y2', approve: false } });
    expect(s.find('[data-test=link-yuri]').exists()).toBe(false);
  });

  it('follows the push, and a gone request says so', async () => {
    const f = fake();
    const s = mount(LinkDevicesSection, { props: { api: f.api } });
    await flushPromises();
    expect(s.find('[data-test=link-yuri]').exists()).toBe(false);
    f.push({ yuriRequests: [yuriOf('y1')] });
    await flushPromises();
    expect(s.findAll('[data-test=link-yuri-row]')).toHaveLength(1);
    f.refuseNext(coded('not_found', 'no such request'));
    await s.get('[data-test=link-yuri-approve]').trigger('click');
    await flushPromises();
    expect(s.get('[data-test=link-devices-error]').text()).toBe('This request is no longer waiting: it expired or was answered. Nothing was run.');
  });
});
