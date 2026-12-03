// @vitest-environment happy-dom
// The remote view's signed calls (remoteApi.ts with deviceEnrol.ts) and its Enrol banner (DeviceEnrolBanner.vue),
// against documents/cloud-link-signing-design.md: unsigned until device.status says "enrolled", then every call goes
// out with `sig` and no outer params; an "unknown key" refusal asks device.status again and falls back to unsigned with
// the banner; a remote_unsigned refusal shows the banner; Enrol waits for the person's answer on the computer, asking
// every 3 s for at most 10 minutes.
// Fakes only: the socket is a stand-in, WebCrypto is Node's, the key is made with an in-memory IndexedDB.
import { createHash, createPublicKey, verify } from 'node:crypto';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createRemoteApi } from '../../src/renderer/src/remoteApi';
import { createDeviceSigning, POLL_LIMIT_MS, POLL_MS, type DeviceSigning } from '../../src/renderer/src/deviceEnrol';
import { loadDeviceKey, type DeviceKey } from '../../src/renderer/src/deviceKey';
import DeviceEnrolBanner from '../../src/renderer/src/components/DeviceEnrolBanner.vue';
import { asLoose } from './loose-call';
import { FakeIndexedDB } from './fake-indexeddb';

interface Sent { id: number; method: string; params?: unknown; sig?: { v: number; kid: string; nonce: string; ts: number; p: string; s: string } }

class FakeSocket {
  static OPEN = 1;
  static all: FakeSocket[] = [];
  readyState = 0;
  sent: Sent[] = [];
  onopen: (() => void) | null = null;
  onmessage: ((m: { data: string }) => void) | null = null;
  onclose: ((e: { reason: string }) => void) | null = null;
  /** Answers each sent call as it arrives, when set. */
  reply: ((m: Sent) => { result?: unknown; error?: { code: string; message: string } } | undefined) | null = null;
  constructor(public url: string) { FakeSocket.all.push(this); }
  send(text: string) {
    const m = JSON.parse(text) as Sent;
    this.sent.push(m);
    const r = this.reply?.(m);
    if (r) queueMicrotask(() => this.onmessage?.({ data: JSON.stringify({ id: m.id, ...r }) }));
  }
  open() { this.readyState = 1; this.onopen?.(); }
}
const sock = () => FakeSocket.all[FakeSocket.all.length - 1];
const subtle = globalThis.crypto.subtle;
const fromB64url = (s: string) => Buffer.from(s.replace(/-/g, '+').replace(/_/g, '/'), 'base64');

/** Waits (real time) until `cond` holds. */
async function until(cond: () => boolean, ms = 2000): Promise<void> {
  const end = Date.now() + ms;
  while (!cond()) {
    if (Date.now() > end) throw new Error('timed out waiting');
    await new Promise((r) => setTimeout(r, 5));
  }
}

let key: DeviceKey;
beforeEach(async () => {
  FakeSocket.all = [];
  vi.stubGlobal('WebSocket', FakeSocket);
  key ??= await loadDeviceKey(new FakeIndexedDB().asFactory(), subtle);
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

/** A remote view of computer inst-7 whose device.status answers `status()`; other calls answer {ok: method}. */
function view(status: () => string | Error, instanceId: string | null = 'inst-7') {
  const device = createDeviceSigning({ instanceId, loadKey: async () => key, subtle, userAgent: 'Mozilla/5.0 (Windows NT 10.0) Chrome/131.0 Safari/537.36' });
  const api = createRemoteApi('ws://example.invalid/i/inst-7/ui/rpc', undefined, device.signer);
  device.attach(asLoose(api.call));
  sock().reply = (m) => {
    if (m.method === 'device.status') {
      const s = status();
      return s instanceof Error ? { error: { code: 'remote_refused', message: s.message } } : { result: { state: s } };
    }
    return { result: { ok: m.method } };
  };
  sock().open();
  return { device, api: asLoose(api.call) };
}

describe('signing the calls', () => {
  it('unenrolled: calls go out unsigned with their params, and the banner shows', async () => {
    const { device, api } = view(() => 'unknown');
    await device.check();
    expect(device.view.phase).toBe('unknown');
    expect(device.view.show).toBe(true);
    expect(sock().sent.find((m) => m.method === 'device.status')).toMatchObject({ params: { kid: key.kid } });
    expect(sock().sent.find((m) => m.method === 'device.status')!.sig).toBeUndefined();

    expect(await api('teams.list', { all: true })).toEqual({ ok: 'teams.list' });
    const sent = sock().sent.find((m) => m.method === 'teams.list')!;
    expect(sent.params).toEqual({ all: true });
    expect(sent.sig).toBeUndefined();
  });

  it('enrolled: every call goes out with sig and no outer params, signed for this computer and verifiable', async () => {
    const { device, api } = view(() => 'enrolled');
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.show).toBe(false);

    const answers = await Promise.all([api('teams.list', { teamId: 3 }), api('core.getInfo'), api('bus.answer', { id: 1 })]);
    expect(answers.map((a) => (a as { ok: string }).ok)).toEqual(['teams.list', 'core.getInfo', 'bus.answer']);
    const signed = sock().sent.filter((m) => !m.method.startsWith('device.'));
    // In the order they were made.
    expect(signed.map((m) => m.method)).toEqual(['teams.list', 'core.getInfo', 'bus.answer']);
    for (const m of signed) {
      expect(Object.keys(m).sort()).toEqual(['id', 'method', 'sig']);
      expect(m.sig!.kid).toBe(key.kid);
    }
    expect(signed[0].sig!.p).toBe('{"teamId":3}');
    expect(signed[1].sig!.p).toBe('{}');

    const s = signed[0].sig!;
    const text = ['yawble-call/1', 'inst-7', 'teams.list', createHash('sha256').update(s.p).digest('hex'), s.nonce, String(s.ts)].join('\n');
    const pub = createPublicKey({ key: fromB64url(key.publicKey), format: 'der', type: 'spki' });
    expect(verify('sha256', Buffer.from(text), { key: pub, dsaEncoding: 'ieee-p1363' }, fromB64url(s.s))).toBe(true);

    // device.status and device.enroll stay unsigned.
    await device.check();
    const status = sock().sent.filter((m) => m.method === 'device.status');
    expect(status.every((m) => m.sig === undefined && (m.params as { kid: string }).kid === key.kid)).toBe(true);
  });

  it('a view that does not know its computer never signs and shows no banner', async () => {
    const { device, api } = view(() => 'enrolled', null);
    await device.check();
    expect(device.view.phase).toBe('no-instance');
    expect(device.view.show).toBe(false);
    await api('teams.list', { a: 1 });
    expect(sock().sent.map((m) => m.method)).toEqual(['teams.list']);
    expect(sock().sent[0].sig).toBeUndefined();
  });

  it('a computer that refuses device.status (an older app) gets unsigned calls and no banner', async () => {
    const { device, api } = view(() => new Error('This method is not available over the Cloud Link.'));
    await device.check();
    expect(device.view.phase).toBe('unsupported');
    expect(device.view.show).toBe(false);
    await api('teams.list');
    expect(sock().sent.find((m) => m.method === 'teams.list')!.params).toBeNull();
  });

  it('a page with no key storage sends unsigned and shows why only when the computer refuses an unsigned call', async () => {
    const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: () => Promise.reject(new Error('SecurityError')), subtle });
    const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
    device.attach(asLoose(api.call));
    sock().reply = (m) => ({ error: { code: 'remote_unsigned', message: `refused ${m.method}` } });
    sock().open();
    await device.check();
    expect(device.view.phase).toBe('no-storage');
    expect(device.view.show).toBe(false);
    expect(sock().sent).toEqual([]); // nothing to ask device.status about
    await expect(asLoose(api.call)('teams.list')).rejects.toMatchObject({ code: 'remote_unsigned' });
    expect(device.view.show).toBe(true);
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.get('[data-test=device-enrol-lead]').text()).toBe('This view cannot sign its calls');
    expect(w.find('[data-test=device-enrol-submit]').exists()).toBe(false);
  });
});

describe('refusals', () => {
  it('"unknown key": asks device.status again, falls back to unsigned, and shows the banner', async () => {
    let state = 'enrolled';
    const { device, api } = view(() => state);
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    // The person removed the key on the computer.
    state = 'unknown';
    sock().reply = ((orig) => (m: Sent) => m.sig
      ? { error: { code: 'remote_bad_signature', message: "This call's signature was refused (unknown key)." } }
      : orig!(m))(sock().reply);

    await expect(api('teams.list', { x: 1 })).rejects.toMatchObject({ code: 'remote_bad_signature' });
    await until(() => sock().sent.filter((m) => m.method === 'device.status').length === 2 && device.view.phase === 'unknown');
    expect(device.view.show).toBe(true);

    expect(await api('teams.list', { x: 1 })).toEqual({ ok: 'teams.list' });
    const last = sock().sent[sock().sent.length - 1];
    expect(last).toMatchObject({ method: 'teams.list', params: { x: 1 } });
    expect(last.sig).toBeUndefined();
  });

  it('another bad_signature reason (stale) keeps signing and does not show the banner', async () => {
    const { device, api } = view(() => 'enrolled');
    await device.check();
    sock().reply = ((orig) => (m: Sent) => m.method === 'teams.list'
      ? { error: { code: 'remote_bad_signature', message: "This call's signature was refused (stale)." } }
      : orig!(m))(sock().reply);
    await expect(api('teams.list')).rejects.toThrow(/stale/);
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.show).toBe(false);
  });

  it('remote_unsigned shows the banner again after Not now', async () => {
    const { device, api } = view(() => 'unknown');
    await device.check();
    device.dismiss();
    expect(device.view.show).toBe(false);
    sock().reply = ((orig) => (m: Sent) => m.method === 'board.move'
      ? { error: { code: 'remote_unsigned', message: 'This device is not enrolled on this computer.' } }
      : orig!(m))(sock().reply);
    await expect(api('board.move', { id: 1 })).rejects.toMatchObject({ code: 'remote_unsigned' });
    expect(device.view.show).toBe(true);
  });
});

describe('enrolling', () => {
  /** A view whose computer answers device.enroll with `enrolState` and device.status from `states` in turn. */
  function enrolView(enrolState: string, states: string[]): { device: DeviceSigning; sent: () => Sent[] } {
    const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: async () => key, subtle, userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) Safari/604.1' });
    const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
    device.attach(asLoose(api.call));
    let first = true;
    sock().reply = (m) => {
      if (m.method === 'device.enroll') return { result: { kid: key.kid, fingerprint: key.fingerprint, state: enrolState } };
      if (m.method === 'device.status') {
        if (first) { first = false; return { result: { state: 'unknown' } }; }
        return { result: { state: states.length > 1 ? states.shift() : states[0] } };
      }
      return { result: null };
    };
    sock().open();
    return { device, sent: () => sock().sent };
  }

  it('the banner: name from the browser, the fingerprint, Enrol sends the key, then waits for approval polling every 3 s', async () => {
    vi.useFakeTimers();
    const { device, sent } = enrolView('pending', ['pending', 'pending', 'enrolled']);
    await device.check();
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.get('[data-test=device-enrol-lead]').text()).toBe('This device is not enrolled on this computer');
    expect(w.get('[data-test=device-enrol-fingerprint]').text()).toBe(key.fingerprint);
    expect(key.fingerprint).toMatch(/^[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}-[0-9A-F]{4}$/);
    expect((w.get('[data-test=device-enrol-name]').element as HTMLInputElement).value).toBe('Safari on iOS');

    await w.get('[data-test=device-enrol-name]').setValue('  My phone ');
    await w.get('form').trigger('submit');
    await flushPromises();
    const enrol = sent().find((m) => m.method === 'device.enroll')!;
    expect(enrol.params).toEqual({ deviceName: 'My phone', publicKey: key.publicKey });
    expect(enrol.sig).toBeUndefined();
    expect(device.view.phase).toBe('pending');
    expect(w.get('[data-test=device-enrol-pending]').text()).toBe(`Approve it in the Yawble window on the computer; check the fingerprint ${key.fingerprint}`);

    const statusCount = () => sent().filter((m) => m.method === 'device.status').length;
    expect(statusCount()).toBe(1);
    await vi.advanceTimersByTimeAsync(POLL_MS - 1);
    expect(statusCount()).toBe(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(statusCount()).toBe(2);
    await vi.advanceTimersByTimeAsync(POLL_MS * 2);
    expect(statusCount()).toBe(4);
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.show).toBe(false);
    await flushPromises();
    expect(w.find('[data-test=device-enrol]').exists()).toBe(false);
    // Nothing more is asked.
    await vi.advanceTimersByTimeAsync(POLL_MS * 5);
    expect(statusCount()).toBe(4);
  });

  it('denied on the computer: the banner says so and offers Enrol again', async () => {
    vi.useFakeTimers();
    const { device } = enrolView('pending', ['denied']);
    await device.check();
    await device.enrol('Laptop');
    await vi.advanceTimersByTimeAsync(POLL_MS);
    expect(device.view.phase).toBe('denied');
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.find('[data-test=device-enrol-denied]').exists()).toBe(true);
    expect(w.find('[data-test=device-enrol-submit]').exists()).toBe(true);
  });

  it('not approved within 10 minutes: expired, and polling stops', async () => {
    vi.useFakeTimers();
    const { device, sent } = enrolView('pending', ['pending']);
    await device.check();
    await device.enrol('Laptop');
    await vi.advanceTimersByTimeAsync(POLL_LIMIT_MS + POLL_MS);
    expect(device.view.phase).toBe('expired');
    const n = sent().filter((m) => m.method === 'device.status').length;
    expect(n).toBeLessThanOrEqual(POLL_LIMIT_MS / POLL_MS + 1);
    await vi.advanceTimersByTimeAsync(POLL_MS * 10);
    expect(sent().filter((m) => m.method === 'device.status').length).toBe(n);
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.find('[data-test=device-enrol-expired]').exists()).toBe(true);
  });

  it('a pending request the computer forgets reads as expired', async () => {
    vi.useFakeTimers();
    const { device } = enrolView('pending', ['unknown']);
    await device.check();
    await device.enrol('Laptop');
    await vi.advanceTimersByTimeAsync(POLL_MS);
    expect(device.view.phase).toBe('expired');
  });

  it('an already enrolled key is enrolled at once; a bad name is not sent', async () => {
    const { device, sent } = enrolView('enrolled', ['enrolled']);
    await device.check();
    await device.enrol('   ');
    expect(device.view.message).toMatch(/name/);
    expect(sent().some((m) => m.method === 'device.enroll')).toBe(false);
    await device.enrol('Laptop');
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.show).toBe(false);
  });

  it('a refused enrolment (too many requests) shows its message', async () => {
    const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: async () => key, subtle });
    const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
    device.attach(asLoose(api.call));
    sock().reply = (m) => m.method === 'device.enroll'
      ? { error: { code: 'too_many_requests', message: 'Too many devices are waiting for approval.' } }
      : { result: { state: 'unknown' } };
    sock().open();
    await device.check();
    await device.enrol('Laptop');
    expect(device.view.phase).toBe('error');
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.get('[data-test=device-enrol-message]').text()).toBe('Too many devices are waiting for approval.');
  });
});
