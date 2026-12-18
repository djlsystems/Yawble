// @vitest-environment happy-dom
// The remote view's signed calls (remoteApi.ts with deviceEnrol.ts) and its Enrol banner (DeviceEnrolBanner.vue),
// as the computer expects them: unsigned until device.status says "enrolled", then every call goes
// out with `sig` and no outer params; an "unknown key" refusal asks device.status again and falls back to unsigned with
// the banner; a remote_unsigned refusal shows the banner; Enrol waits for the person's answer on the computer, asking
// every 3 s for at most 10 minutes.
// Fakes only: the socket is a stand-in, WebCrypto is Node's, the key is made with an in-memory IndexedDB.
import { createHash, createPublicKey, verify } from 'node:crypto';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createRemoteApi } from '../../src/renderer/src/remoteApi';
import { clockTime, createDeviceSigning, POLL_LIMIT_MS, POLL_MS, type DeviceSigning } from '../../src/renderer/src/deviceEnrol';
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

/** The computer refuses a call of this view for want of an enrolled key (what raises the banner). */
const refuse = (device: DeviceSigning) => device.signer.refused('remote_unsigned', 'This device is not enrolled on this computer.', 'teams.list');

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
  device.attach(api.call);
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
  it('unenrolled: calls go out unsigned with their params, and the banner waits for a refusal', async () => {
    const { device, api } = view(() => 'unknown');
    await device.check();
    expect(device.view.phase).toBe('unknown');
    expect(device.view.show).toBe(false);
    refuse(device);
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
    device.attach(api.call);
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

  it('stale (the clocks differ) keeps signing; Required shows its own clock message, not the enrol one; Warn and Off show nothing', async () => {
    for (const [signing, shown] of [['required', true], ['warn', false], ['off', false]] as const) {
      const { device, api } = statusView(() => ({ state: 'enrolled', signing }));
      await device.check();
      sock().reply = (m) => m.method === 'device.status'
        ? { result: { state: 'enrolled', signing } }
        : { error: { code: 'remote_bad_signature', message: "This call's signature was refused (stale)." } };
      await expect(api('teams.list')).rejects.toThrow(/stale/);
      expect(device.view.phase).toBe('enrolled');
      expect(device.view.show).toBe(shown);
      const w = mount(DeviceEnrolBanner, { props: { device } });
      if (shown) {
        expect(device.view.problem).toBe('clock');
        expect(w.get('[data-test=device-enrol-lead]').text()).toBe("This device's clock differs from this computer");
        expect(w.find('[data-test=device-enrol-clock]').exists()).toBe(true);
        expect(w.find('[data-test=device-enrol-submit]').exists()).toBe(false);
      } else expect(w.find('[data-test=device-enrol]').exists()).toBe(false);
      w.unmount();
    }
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
    device.attach(api.call);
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
    refuse(device);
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
    refuse(device);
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
    refuse(device);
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

  it('denied by an older computer (no retryAt): the plain line, Enrol at once, and no polling', async () => {
    vi.useFakeTimers();
    const { device, sent } = enrolView('pending', ['denied']);
    await device.check();
    refuse(device);
    await device.enrol('Laptop');
    await vi.advanceTimersByTimeAsync(POLL_MS);
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.get('[data-test=device-enrol-denied]').text()).toBe('The request was denied on the computer.');
    expect((w.get('[data-test=device-enrol-submit]').element as HTMLButtonElement).disabled).toBe(false);
    const n = sent().filter((m) => m.method === 'device.status').length;
    await vi.advanceTimersByTimeAsync(POLL_MS * 5);
    expect(sent().filter((m) => m.method === 'device.status').length).toBe(n);
  });

  it('a refused enrolment (too many requests) shows its message', async () => {
    const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: async () => key, subtle });
    const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
    device.attach(api.call);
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

/** A view whose computer answers device.status with `status()` and device.enroll with `enroll()` (kid and fingerprint added). */
function statusView(status: () => Record<string, unknown>, enroll: () => Record<string, unknown> = () => ({ state: 'pending' })) {
  const device = createDeviceSigning({ instanceId: 'inst-7', loadKey: async () => key, subtle });
  const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
  device.attach(api.call);
  sock().reply = (m) => {
    if (m.method === 'device.status') return { result: status() };
    if (m.method === 'device.enroll') return { result: { kid: key.kid, fingerprint: key.fingerprint, ...enroll() } };
    return { result: null };
  };
  sock().open();
  const count = (method: string) => sock().sent.filter((m) => m.method === method).length;
  return { device, count, api: asLoose(api.call) };
}

describe('denied with a time to ask again', () => {
  const DENIED_AT = '2026-12-02T09:58:00Z';
  const RETRY_AT = '2026-12-02T10:08:00Z';
  const local = (iso: string) => new Date(iso).toLocaleTimeString(undefined, { hour: 'numeric', minute: '2-digit' });

  it('clockTime gives the time of day in the browser\'s own zone, and the text as sent when it does not parse', () => {
    expect(clockTime(DENIED_AT)).toBe(local(DENIED_AT));
    expect(clockTime(DENIED_AT)).toMatch(/\d{1,2}\D\d{2}/);
    // Not the UTC hour unless the zone is UTC: the hour shown is the local one.
    const h = new Date(DENIED_AT).getHours();
    expect(clockTime(DENIED_AT)).toMatch(new RegExp(`(^|\\D)0?(${h}|${h % 12 === 0 ? 12 : h % 12})\\D`));
    expect(clockTime('soon')).toBe('soon');
  });

  it('the banner says when it was denied and when to ask again (local times); Enrol is disabled until retryAt, then the line clears and Enrol works', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-02T09:59:00Z'));
    const { device, count } = statusView(() => (Date.now() < Date.parse(RETRY_AT)
      ? { state: 'denied', deniedAt: DENIED_AT, retryAt: RETRY_AT, signing: 'required' }
      : { state: 'unknown', signing: 'required' }));
    await device.check();
    refuse(device);
    expect(device.view.phase).toBe('denied');
    expect(device.view.retryAt).toBe(RETRY_AT);
    const w = mount(DeviceEnrolBanner, { props: { device } });
    expect(w.get('[data-test=device-enrol-denied]').text())
      .toBe(`The request was denied on the computer at ${local(DENIED_AT)}. You can ask again after ${local(RETRY_AT)}.`);
    const submit = () => w.get('[data-test=device-enrol-submit]').element as HTMLButtonElement;
    expect(submit().disabled).toBe(true);
    // Enrol does nothing meanwhile, even called directly.
    await w.get('form').trigger('submit');
    await device.enrol('Laptop');
    await flushPromises();
    expect(count('device.enroll')).toBe(0);

    // At retryAt (9 minutes on): the line clears, Enrol works.
    await vi.advanceTimersByTimeAsync(9 * 60_000 - 1000);
    expect(device.view.phase).toBe('denied');
    await vi.advanceTimersByTimeAsync(1000);
    expect(device.view.phase).toBe('unknown');
    expect(device.view.show).toBe(true);
    expect(device.view.retryAt).toBeNull();
    await flushPromises();
    expect(w.find('[data-test=device-enrol-denied]').exists()).toBe(false);
    expect(submit().disabled).toBe(false);
    // The denial poll has stopped.
    const n = count('device.status');
    await vi.advanceTimersByTimeAsync(POLL_MS * 5);
    expect(count('device.status')).toBe(n);
    await w.get('form').trigger('submit');
    await flushPromises();
    expect(count('device.enroll')).toBe(1);
  });

  it('a retryAt already passed reads as not enrolled', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-02T10:09:00Z'));
    const { device } = statusView(() => ({ state: 'denied', deniedAt: DENIED_AT, retryAt: RETRY_AT }));
    await device.check();
    refuse(device);
    expect(device.view.phase).toBe('unknown');
    expect(device.view.show).toBe(true);
  });

  it('while denied the view asks device.status every 3 s and turns signing on when it reads enrolled, with no second Enrol', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-02T09:57:00Z'));
    let state: Record<string, unknown> = { state: 'unknown', signing: 'warn' };
    const { device, count } = statusView(() => state);
    await device.check();
    await device.enrol('Laptop');
    expect(device.view.phase).toBe('pending');
    // Denied on the computer: the pending poll reads it.
    state = { state: 'denied', deniedAt: DENIED_AT, retryAt: RETRY_AT, signing: 'warn' };
    await vi.advanceTimersByTimeAsync(POLL_MS);
    expect(device.view.phase).toBe('denied');
    const atDenied = count('device.status');
    await vi.advanceTimersByTimeAsync(POLL_MS - 1);
    expect(count('device.status')).toBe(atDenied);
    await vi.advanceTimersByTimeAsync(1);
    expect(count('device.status')).toBe(atDenied + 1);
    await vi.advanceTimersByTimeAsync(POLL_MS * 3);
    expect(count('device.status')).toBe(atDenied + 4);
    expect(device.signer.active('teams.list')).toBe(false);

    // "Allow it after all" on the computer.
    state = { state: 'enrolled', signing: 'warn' };
    await vi.advanceTimersByTimeAsync(POLL_MS);
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.show).toBe(false);
    expect(device.signer.active('teams.list')).toBe(true);
    expect(count('device.enroll')).toBe(1);
    const n = count('device.status');
    await vi.advanceTimersByTimeAsync(POLL_MS * 5);
    expect(count('device.status')).toBe(n);
  });

  it('Not now stays hidden while the denial polls go on', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-02T09:59:00Z'));
    const { device, count } = statusView(() => ({ state: 'denied', deniedAt: DENIED_AT, retryAt: RETRY_AT, signing: 'warn' }));
    await device.check();
    device.dismiss();
    await vi.advanceTimersByTimeAsync(POLL_MS * 3);
    expect(count('device.status')).toBe(4);
    expect(device.view.show).toBe(false);
  });
});

describe('the banner and the computer\'s signing mode', () => {
  it('the status check alone never shows the banner, in any mode', async () => {
    for (const signing of ['off', 'warn', 'required'] as const) {
      const { device } = statusView(() => ({ state: 'unknown', signing }));
      await device.check();
      expect(device.view.signing).toBe(signing);
      expect(device.view.phase).toBe('unknown');
      expect(device.view.show).toBe(false);
    }
  });

  it('Required plus a refusal shows the banner; Warn and Off never do, even after a refusal', async () => {
    for (const [signing, shown] of [['off', false], ['warn', false], ['required', true]] as const) {
      const { device } = statusView(() => ({ state: 'unknown', signing }));
      await device.check();
      refuse(device);
      expect(device.view.show).toBe(shown);
      const w = mount(DeviceEnrolBanner, { props: { device } });
      expect(w.find('[data-test=device-enrol]').exists()).toBe(shown);
      if (shown) expect(w.get('[data-test=device-enrol-lead]').text()).toBe('This device is not enrolled on this computer');
      w.unmount();
    }
  });

  it('a refusal for a bad signature, a replay or a malformed call is a fault, not an enrolment: no banner', async () => {
    const { device } = statusView(() => ({ state: 'unknown', signing: 'required' }));
    await device.check();
    for (const why of ['bad signature', 'replay', 'malformed']) {
      device.signer.refused('remote_bad_signature', `This call's signature was refused (${why}).`, 'teams.list');
      expect(device.view.show).toBe(false);
    }
  });

  it('another person\'s key in Required is refused as not enrolled: the banner shows', async () => {
    const { device } = statusView(() => ({ state: 'unknown', signing: 'required' }));
    await device.check();
    device.signer.refused('remote_bad_signature', "This call's signature was refused (another person's key).", 'teams.list');
    expect(device.view.show).toBe(true);
  });

  it('an older computer that sends no signing: a refusal shows the banner (only Required refuses), a check alone does not', async () => {
    const { device } = statusView(() => ({ state: 'unknown' }));
    await device.check();
    expect(device.view.signing).toBeNull();
    expect(device.view.show).toBe(false);
    refuse(device);
    expect(device.view.show).toBe(true);
  });

  it('signing turned down from Required while denied hides the banner at the next poll', async () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date('2026-12-02T09:59:00Z'));
    let signing = 'required';
    const { device } = statusView(() => ({ state: 'denied', deniedAt: '2026-12-02T09:58:00Z', retryAt: '2026-12-02T10:08:00Z', signing }));
    await device.check();
    refuse(device);
    expect(device.view.show).toBe(true);
    signing = 'warn';
    await vi.advanceTimersByTimeAsync(POLL_MS);
    expect(device.view.show).toBe(false);
  });

  it('reads who sets the mode: signingManagedBy from device.status, null when the computer decides, kept when an answer omits it', async () => {
    let answer: Record<string, unknown> = { state: 'unknown', signing: 'required', signingManagedBy: { org: 'Acme', version: 4 } };
    const { device } = statusView(() => answer);
    await device.check();
    expect(device.view.managedBy).toEqual({ org: 'Acme', version: 4 });
    answer = { state: 'unknown', signing: 'warn', signingManagedBy: null };
    await device.check();
    expect(device.view.managedBy).toBeNull();
    answer = { state: 'unknown', signing: 'warn' };
    await device.check();
    expect(device.view.managedBy).toBeNull();
  });
});
