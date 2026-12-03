// @vitest-environment happy-dom
// The remote view in the cloud site's frame asks the site's page to sign (parentSigner.ts), against
// documents/cloud-link-signing-design.md, "In the cloud: the site's page signs for its frame": yawble.deviceKey.ask once
// at start (2 s), yawble.sign.ask per call (5 s), ids matched, answers taken only from window.parent at location.origin,
// posted to location.origin. The parent's sig goes out unchanged with no outer params; a sign error or timeout sends that
// call unsigned; no key answer (an older site) or an error means unsigned. Outside the frame: the local key, and with no
// IndexedDB unsigned, never asking any window.
// Fakes only: the frame and its parent are stand-ins, the socket is a stand-in, WebCrypto is Node's.
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createRemoteApi } from '../../src/renderer/src/remoteApi';
import { createDeviceSigning } from '../../src/renderer/src/deviceEnrol';
import { loadDeviceKey, signCall, type CallSig, type DeviceKey } from '../../src/renderer/src/deviceKey';
import { chooseSigner, inSiteFrame, KEY_ASK_MS, SIGN_ASK_MS, type FrameWin } from '../../src/renderer/src/parentSigner';
import { asLoose } from './loose-call';
import { FakeIndexedDB } from './fake-indexeddb';

interface Sent { id: number; method: string; params?: unknown; sig?: CallSig }

class FakeSocket {
  static OPEN = 1;
  static all: FakeSocket[] = [];
  readyState = 0;
  sent: Sent[] = [];
  onopen: (() => void) | null = null;
  onmessage: ((m: { data: string }) => void) | null = null;
  onclose: ((e: { reason: string }) => void) | null = null;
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

const SITE = 'https://cloud.example';
type Msg = Record<string, unknown>;

/** A window that only posts (the parent, an opener, a stranger). */
class FakeOther {
  posts: { msg: Msg; target: string }[] = [];
  answer: ((msg: Msg) => void) | null = null;
  postMessage(msg: Msg, target: string) {
    this.posts.push({ msg: JSON.parse(JSON.stringify(msg)) as Msg, target });
    this.answer?.(msg);
  }
}

/** The remote view's own window. */
class FakeFrame {
  listeners = new Set<(e: Event) => void>();
  parent: unknown;
  opener: FakeOther = new FakeOther();
  indexedDB?: IDBFactory;
  location: { origin: string; search: string; pathname: string; href: string };
  constructor(path: string, search: string, parent: FakeOther | 'self') {
    this.parent = parent === 'self' ? this : parent;
    this.location = { origin: SITE, search, pathname: path, href: `${SITE}${path}${search}` };
  }
  addEventListener(type: string, l: (e: Event) => void) { if (type === 'message') this.listeners.add(l); }
  removeEventListener(type: string, l: (e: Event) => void) { this.listeners.delete(l); }
  setTimeout = (f: () => void, ms: number) => setTimeout(f, ms) as unknown as number;
  clearTimeout = (t: number) => clearTimeout(t);
  deliver(source: unknown, origin: string, data: unknown) {
    for (const l of [...this.listeners]) l({ source, origin, data } as unknown as Event);
  }
  get win() { return this as unknown as FrameWin & { indexedDB?: IDBFactory }; }
}

let siteKey: DeviceKey;
let localKey: DeviceKey;
beforeEach(async () => {
  FakeSocket.all = [];
  vi.stubGlobal('WebSocket', FakeSocket);
  siteKey ??= await loadDeviceKey(new FakeIndexedDB().asFactory(), globalThis.crypto.subtle);
  localKey ??= await loadDeviceKey(new FakeIndexedDB().asFactory(), globalThis.crypto.subtle);
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

/**
 * The site's page: answers yawble.deviceKey.ask with its key (or `keyAnswer`), and yawble.sign.ask with a sig it makes
 * for its own instance id "site-inst" (or `signAnswer`); undefined = no answer. Answers arrive as messages from the
 * parent at the site's origin.
 */
function site(frame: FakeFrame, parent: FakeOther, opts: {
  keyAnswer?: (ask: Msg) => Msg | undefined;
  signAnswer?: (ask: Msg, n: number) => Promise<Msg | undefined> | Msg | undefined;
} = {}) {
  const sigs: CallSig[] = [];
  let n = 0;
  parent.answer = (msg) => {
    if (msg.type === 'yawble.deviceKey.ask') {
      const a = opts.keyAnswer ? opts.keyAnswer(msg)
        : { type: 'yawble.deviceKey', id: msg.id, publicKey: siteKey.publicKey, kid: siteKey.kid, fingerprint: siteKey.fingerprint };
      if (a) queueMicrotask(() => frame.deliver(parent, SITE, a));
    } else if (msg.type === 'yawble.sign.ask') {
      const mine = ++n;
      void (async () => {
        let a: Msg | undefined;
        if (opts.signAnswer) a = await opts.signAnswer(msg, mine);
        else {
          const sig = await signCall(siteKey, 'site-inst', msg.method as string, msg.params);
          sigs.push(sig);
          a = { type: 'yawble.sign', id: msg.id, sig };
        }
        if (a) frame.deliver(parent, SITE, a);
      })();
    }
  };
  return { sigs };
}

/** A view in the site frame whose computer answers device.status with `status`, other calls {ok: method}. */
function frameView(status = 'enrolled', siteOpts: Parameters<typeof site>[2] = {}) {
  const parent = new FakeOther();
  const frame = new FakeFrame('/i/frame-inst/ui/remote.html', '?embed=1&view=AAAAAAAAAAAAAAAAAAAA', parent);
  const s = site(frame, parent, siteOpts);
  const device = createDeviceSigning({ loadSigner: chooseSigner(frame.win) });
  const api = createRemoteApi('ws://example.invalid/i/frame-inst/ui/rpc', undefined, device.signer);
  device.attach(asLoose(api.call));
  sock().reply = (m) => {
    if (m.method === 'device.status') return { result: { state: status } };
    if (m.method === 'device.enroll') return { result: { state: 'pending' } };
    if (m.method === 'board.move' && !m.sig) return { error: { code: 'remote_unsigned', message: 'This device is not enrolled on this computer.' } };
    return { result: { ok: m.method } };
  };
  sock().open();
  return { parent, frame, device, api: asLoose(api.call), sigs: s.sigs };
}

const asks = (p: FakeOther, type: string) => p.posts.filter((x) => x.msg.type === type);

describe('in the site frame', () => {
  it('asks for the key once, enrols with the site key, and sends the parent\'s sig unchanged with no params', async () => {
    const { parent, device, api, sigs } = frameView('unknown');
    await device.check();
    expect(device.view.phase).toBe('unknown');
    expect(device.view.fingerprint).toBe(siteKey.fingerprint);
    const keyAsk = asks(parent, 'yawble.deviceKey.ask');
    expect(keyAsk).toHaveLength(1);
    expect(Object.keys(keyAsk[0].msg).sort()).toEqual(['id', 'type', 'version']);
    expect(keyAsk[0].msg.version).toBe(1);
    expect(keyAsk[0].msg.id).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
    expect(keyAsk[0].target).toBe(SITE);
    expect(sock().sent.find((m) => m.method === 'device.status')).toMatchObject({ params: { kid: siteKey.kid } });

    await device.enrol('Laptop');
    expect(sock().sent.find((m) => m.method === 'device.enroll')!.params).toEqual({ deviceName: 'Laptop', publicKey: siteKey.publicKey });
    device.stop();

    // Now enrolled (as the computer says on the next check).
    sock().reply = ((orig) => (m: Sent) => m.method === 'device.status' ? { result: { state: 'enrolled' } } : orig!(m))(sock().reply);
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    expect(asks(parent, 'yawble.deviceKey.ask')).toHaveLength(1);

    expect(await api('teams.list', { teamId: 3 })).toEqual({ ok: 'teams.list' });
    expect(await api('core.getInfo')).toEqual({ ok: 'core.getInfo' });
    const signAsks = asks(parent, 'yawble.sign.ask');
    expect(signAsks).toHaveLength(2);
    for (const a of signAsks) {
      expect(Object.keys(a.msg).sort()).toEqual(['id', 'method', 'params', 'type', 'version']);
      expect(a.msg.version).toBe(1);
      expect(a.target).toBe(SITE);
      expect(a.msg.id).toMatch(/^[A-Za-z0-9_-]{1,64}$/);
    }
    expect(new Set([keyAsk[0].msg.id, ...signAsks.map((a) => a.msg.id)]).size).toBe(3);
    expect(signAsks[0].msg).toMatchObject({ method: 'teams.list', params: { teamId: 3 } });

    const out = sock().sent.filter((m) => !m.method.startsWith('device.'));
    expect(out.map((m) => m.method)).toEqual(['teams.list', 'core.getInfo']);
    for (const [i, m] of out.entries()) {
      expect(Object.keys(m).sort()).toEqual(['id', 'method', 'sig']);
      expect(m.sig).toEqual(sigs[i]);
    }
    // device.status / device.enroll never go to the site to sign.
    expect(signAsks.some((a) => String(a.msg.method).startsWith('device.'))).toBe(false);
  });

  it('ignores answers from another window or another origin, and answers to an id it did not ask', async () => {
    const stranger = new FakeOther();
    const refs: { frame?: FakeFrame; parent?: FakeOther } = {};
    const fake: CallSig = { v: 1, kid: 'f'.repeat(64), nonce: 'n', ts: 1, p: '{}', s: 'forged' };
    const { device, api, frame, parent, sigs } = frameView('enrolled', {
      keyAnswer: (ask) => {
        const good = { type: 'yawble.deviceKey', id: ask.id, publicKey: siteKey.publicKey, kid: siteKey.kid, fingerprint: siteKey.fingerprint };
        const bad = { ...good, publicKey: localKey.publicKey, kid: localKey.kid, fingerprint: localKey.fingerprint };
        queueMicrotask(() => {
          refs.frame!.deliver(stranger, SITE, bad); // not the parent
          refs.frame!.deliver(refs.parent, 'null', bad); // the parent's window, wrong origin
          refs.frame!.deliver(refs.parent, 'https://evil.example', bad);
          refs.frame!.deliver(refs.parent, SITE, { ...bad, id: 'not-asked' });
          refs.frame!.deliver(refs.parent, SITE, { ...bad, type: 'yawble.sign' }); // wrong answer type
          refs.frame!.deliver(refs.parent, SITE, good);
        });
        return undefined;
      },
      signAnswer: async (ask) => {
        const sig = await signCall(siteKey, 'site-inst', ask.method as string, ask.params);
        refs.frame!.deliver(stranger, SITE, { type: 'yawble.sign', id: ask.id, sig: fake });
        refs.frame!.deliver(refs.parent, 'https://evil.example', { type: 'yawble.sign', id: ask.id, sig: fake });
        refs.frame!.deliver(refs.parent, SITE, { type: 'yawble.sign', id: 'other', sig: fake });
        return { type: 'yawble.sign', id: ask.id, sig };
      },
    });
    refs.frame = frame;
    refs.parent = parent;
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    expect(device.view.fingerprint).toBe(siteKey.fingerprint);
    expect(sock().sent.find((m) => m.method === 'device.status')!.params).toEqual({ kid: siteKey.kid });
    await api('teams.list', { a: 1 });
    const out = sock().sent.find((m) => m.method === 'teams.list')!;
    expect(out.sig!.s).not.toBe('forged');
    expect(out.sig!.kid).toBe(siteKey.kid);
    expect(sigs).toEqual([]); // the site fake made its sig inline above
  });

  it('no answer to yawble.deviceKey.ask (an older site) within 2 s: unsigned, no banner until remote_unsigned', async () => {
    vi.useFakeTimers();
    const { parent, device, api } = frameView('enrolled', { keyAnswer: () => undefined });
    const checked = device.check();
    await vi.advanceTimersByTimeAsync(KEY_ASK_MS - 1);
    expect(device.view.phase).toBe('checking');
    await vi.advanceTimersByTimeAsync(1);
    await checked;
    expect(device.view.phase).toBe('no-storage');
    expect(device.view.show).toBe(false);
    expect(sock().sent).toEqual([]);

    expect(await api('teams.list', { a: 1 })).toEqual({ ok: 'teams.list' });
    expect(sock().sent[0]).toMatchObject({ method: 'teams.list', params: { a: 1 } });
    expect(sock().sent[0].sig).toBeUndefined();
    await expect(api('board.move', { id: 1 })).rejects.toMatchObject({ code: 'remote_unsigned' });
    expect(device.view.show).toBe(true);

    // Asked once only: a later check does not ask again.
    await device.check();
    expect(asks(parent, 'yawble.deviceKey.ask')).toHaveLength(1);
    expect(asks(parent, 'yawble.sign.ask')).toHaveLength(0);
  });

  it('an error answer to yawble.deviceKey.ask (no key on the site) means unsigned', async () => {
    const { device, api } = frameView('enrolled', { keyAnswer: (ask) => ({ type: 'yawble.deviceKey', id: ask.id, error: 'no-key' }) });
    await device.check();
    expect(device.view.phase).toBe('no-storage');
    await api('teams.list');
    expect(sock().sent.map((m) => m.method)).toEqual(['teams.list']);
    expect(sock().sent[0].sig).toBeUndefined();
  });

  it('a sign error sends that call unsigned and the next call asks again', async () => {
    const { parent, device, api } = frameView('enrolled', {
      signAnswer: async (ask, n) => n === 1
        ? { type: 'yawble.sign', id: ask.id, error: 'busy' }
        : { type: 'yawble.sign', id: ask.id, sig: await signCall(siteKey, 'site-inst', ask.method as string, ask.params) },
    });
    await device.check();
    expect(device.view.phase).toBe('enrolled');
    expect(await api('teams.list', { a: 1 })).toEqual({ ok: 'teams.list' });
    expect(await api('teams.list', { a: 2 })).toEqual({ ok: 'teams.list' });
    const [first, second] = sock().sent.filter((m) => m.method === 'teams.list');
    expect(first).toEqual({ id: first.id, method: 'teams.list', params: { a: 1 } });
    expect(Object.keys(second).sort()).toEqual(['id', 'method', 'sig']);
    expect(second.sig!.p).toBe('{"a":2}');
    expect(asks(parent, 'yawble.sign.ask')).toHaveLength(2);
    expect(device.view.phase).toBe('enrolled');
  });

  it('a sign request unanswered within 5 s sends that call unsigned; a late answer is ignored', async () => {
    vi.useFakeTimers();
    const hold: { late?: () => void; frame?: FakeFrame; parent?: FakeOther } = {};
    const { parent, frame, device, api } = frameView('enrolled', {
      signAnswer: async (ask, n) => {
        if (n === 1) {
          // Set at once (not after WebCrypto): the answer comes only after the 5 s have passed.
          const lateSig: CallSig = { v: 1, kid: siteKey.kid, nonce: 'late', ts: 1, p: '{"a":1}', s: 'late' };
          hold.late = () => hold.frame!.deliver(hold.parent, SITE, { type: 'yawble.sign', id: ask.id, sig: lateSig });
          return undefined;
        }
        return { type: 'yawble.sign', id: ask.id, sig: await signCall(siteKey, 'site-inst', ask.method as string, ask.params) };
      },
    });
    hold.frame = frame;
    hold.parent = parent;
    await device.check();
    const first = api('teams.list', { a: 1 });
    await vi.advanceTimersByTimeAsync(SIGN_ASK_MS - 1);
    expect(sock().sent.filter((m) => m.method === 'teams.list')).toHaveLength(0);
    await vi.advanceTimersByTimeAsync(1);
    expect(await first).toEqual({ ok: 'teams.list' });
    hold.late!();
    const [one] = sock().sent.filter((m) => m.method === 'teams.list');
    expect(one.params).toEqual({ a: 1 });
    expect(one.sig).toBeUndefined();

    await api('teams.list', { a: 2 });
    const all = sock().sent.filter((m) => m.method === 'teams.list');
    expect(all).toHaveLength(2);
    expect(all[1].sig!.p).toBe('{"a":2}');
    expect(asks(parent, 'yawble.sign.ask')).toHaveLength(2);
  });
});

describe('outside the site frame', () => {
  it('top-level cloud remote.html with no IndexedDB: unsigned and never posts to any window', async () => {
    for (const search of ['', '?embed=1']) {
      FakeSocket.all = [];
      const frame = new FakeFrame('/i/inst-7/ui/remote.html', search, 'self');
      Object.defineProperty(frame, 'indexedDB', { get() { throw new DOMException('denied', 'SecurityError'); } });
      const spy = vi.fn();
      (frame as unknown as { postMessage: unknown }).postMessage = spy;
      expect(inSiteFrame(frame.win)).toBe(false);
      const device = createDeviceSigning({ loadSigner: chooseSigner(frame.win) });
      const api = createRemoteApi('ws://example.invalid/rpc', undefined, device.signer);
      device.attach(asLoose(api.call));
      sock().reply = (m) => ({ result: { ok: m.method } });
      sock().open();
      await device.check();
      expect(device.view.phase).toBe('no-storage');
      expect(device.view.show).toBe(false);
      await asLoose(api.call)('teams.list', { a: 1 });
      expect(sock().sent).toEqual([{ id: 1, method: 'teams.list', params: { a: 1 } }]);
      expect(spy).not.toHaveBeenCalled();
      expect(frame.opener.posts).toEqual([]);
      expect(frame.listeners.size).toBe(0);
    }
  });

  it('a frame without embed=1 does not ask its parent', () => {
    const parent = new FakeOther();
    const frame = new FakeFrame('/i/inst-7/ui/remote.html', '?view=AAAAAAAAAAAAAAAAAAAA', parent);
    expect(inSiteFrame(frame.win)).toBe(false);
  });

  it('the plain remote view (no /i/<id>/ui/ in its address) knows no computer: no signer', () => {
    const frame = new FakeFrame('/remote.html', '', 'self');
    expect(chooseSigner(frame.win)).toBeNull();
  });

  it('with IndexedDB the local key signs for the computer in the address', async () => {
    const frame = new FakeFrame('/i/inst-7/ui/remote.html', '', 'self');
    frame.indexedDB = new FakeIndexedDB().asFactory();
    const load = chooseSigner(frame.win)!;
    const signer = await load();
    expect(signer.kid).toMatch(/^[0-9a-f]{64}$/);
    const sig = (await signer.sign('teams.list', { a: 1 }))!;
    expect(sig).toMatchObject({ v: 1, kid: signer.kid, p: '{"a":1}' });
  });
});
