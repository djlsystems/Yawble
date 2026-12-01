// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createRemoteApi } from '../../src/renderer/src/remoteApi';
import {
  ASK_TIMEOUT_MS, askParentForViewToken, parseViewToken, socketUrl, viewSocketUrls, viewTokenFromQuery,
} from '../../src/renderer/src/remoteViewToken';

// The view token of the remote view embedded in the cloud page: the cloud runs the screens in a sandboxed frame with an
// opaque origin (no cookie), so the socket opens with ?view=<token>, and each later connection with a new token asked
// of the cloud page over postMessage. Without a token nothing changes. Fakes only: a stand-in socket and parent window.

const TOKEN = 'AbCdEfGhIjKlMnOpQrStUvWxYz0123456789-_abcde';
const OTHER = 'zyxwvutsrqponmlkjihgfedcba9876543210_-ZYXWV';
const PAGE = 'https://cloud.example/i/i1/ui/remote.html?embed=1&theme=dark&view=' + TOKEN + '#deliverable=3';

class FakeSocket {
  static all: FakeSocket[] = [];
  readyState = 0;
  onopen: (() => void) | null = null;
  onmessage: ((m: { data: string }) => void) | null = null;
  onclose: ((e: { reason: string }) => void) | null = null;
  constructor(public url: string) { FakeSocket.all.push(this); }
  send() { /* not used here */ }
  open() { this.readyState = 1; this.onopen?.(); }
  close(reason = '') { this.readyState = 3; this.onclose?.({ reason }); }
}

/** A frame's window: its parent records what it is sent, and `say` delivers a message as the browser would. */
function frameWindow(href = PAGE, framed = true) {
  const listeners = new Set<(e: Event) => void>();
  const parent = { posted: [] as { msg: unknown; origin: string }[], postMessage(msg: unknown, origin: string) { this.posted.push({ msg, origin }); } };
  const win = {
    location: new URL(href) as unknown as Location,
    parent: parent as unknown as Window,
    addEventListener: (_: string, l: (e: Event) => void) => { listeners.add(l); },
    removeEventListener: (_: string, l: (e: Event) => void) => { listeners.delete(l); },
    setTimeout: (f: () => void, ms: number) => setTimeout(f, ms) as unknown as number,
    clearTimeout: (t: number) => clearTimeout(t),
  };
  if (!framed) win.parent = win as unknown as Window;
  const say = (data: unknown, { origin = 'https://cloud.example', source = parent as unknown }: { origin?: string; source?: unknown } = {}) => {
    for (const l of [...listeners]) l({ data, origin, source } as unknown as Event);
  };
  return { win: win as unknown as Window, parent, say, listening: () => listeners.size };
}

beforeEach(() => {
  FakeSocket.all = [];
  vi.useFakeTimers();
  vi.stubGlobal('WebSocket', FakeSocket);
});
afterEach(() => {
  vi.useRealTimers();
  vi.unstubAllGlobals();
});

describe('the token in the address', () => {
  it('is read from ?view= when it looks like a token, else none', () => {
    expect(viewTokenFromQuery(`?embed=1&view=${TOKEN}`)).toBe(TOKEN);
    expect(viewTokenFromQuery('?embed=1')).toBeNull();
    expect(viewTokenFromQuery('?view=')).toBeNull();
    expect(viewTokenFromQuery('?view=short')).toBeNull();
    expect(viewTokenFromQuery('?view=' + encodeURIComponent('a b<script>x</script>cdefghijklmnop'))).toBeNull();
  });

  it('the socket is rpc next to the page, wss on https, with only the token in its query', () => {
    expect(socketUrl(PAGE, TOKEN)).toBe(`wss://cloud.example/i/i1/ui/rpc?view=${TOKEN}`);
    expect(socketUrl('http://localhost:5280/i/i1/ui/remote.html?embed=1', null)).toBe('ws://localhost:5280/i/i1/ui/rpc');
  });

  it('a page with no token connects as before: no ask, the same address every time', () => {
    expect(viewSocketUrls(frameWindow('https://cloud.example/i/i1/ui/remote.html?embed=1').win as never)).toBeNull();
  });
});

describe('asking the cloud page for a new token', () => {
  it('posts the ask to the parent at the address\'s origin and takes the parent\'s answer at that origin', async () => {
    const f = frameWindow();
    const got = askParentForViewToken(f.win);
    expect(f.parent.posted).toEqual([{ msg: { type: 'yawble.viewToken.ask', version: 1 }, origin: 'https://cloud.example' }]);
    // Not from the parent, not at its origin, or another message: ignored.
    f.say({ type: 'yawble.viewToken', token: OTHER }, { origin: 'null' });
    f.say({ type: 'yawble.viewToken', token: OTHER }, { source: {} });
    f.say({ type: 'yawble.theme', theme: 'dark' });
    f.say({ type: 'yawble.viewToken', token: TOKEN });
    expect(await got).toBe(TOKEN);
    expect(f.listening()).toBe(0);
  });

  it('none given, no answer in time, or no parent: null', async () => {
    const f = frameWindow();
    const refused = askParentForViewToken(f.win);
    f.say({ type: 'yawble.viewToken', token: null });
    expect(await refused).toBeNull();

    const silent = askParentForViewToken(f.win);
    await vi.advanceTimersByTimeAsync(ASK_TIMEOUT_MS);
    expect(await silent).toBeNull();
    expect(f.listening()).toBe(0);

    expect(await askParentForViewToken(frameWindow(PAGE, false).win)).toBeNull();
  });

  it('an answer that is not a token is none', () => {
    expect(parseViewToken({ type: 'yawble.viewToken', token: 'x' })).toBeNull();
    expect(parseViewToken({ type: 'yawble.viewToken', token: 7 })).toBeNull();
    expect(parseViewToken({ type: 'yawble.viewToken', token: TOKEN })).toBe(TOKEN);
    expect(parseViewToken({ type: 'yawble.nav' })).toBeUndefined();
    expect(parseViewToken(null)).toBeUndefined();
  });
});

describe('the socket with a token', () => {
  it('connects first with the address\'s token, and after a close with a new one asked of the cloud page', async () => {
    const f = frameWindow();
    const urls = viewSocketUrls(f.win as never)!;
    const api = createRemoteApi(urls.first, urls.next);
    const events: string[] = [];
    api.onEvent((e) => events.push(e.event));
    expect(FakeSocket.all.map((s) => s.url)).toEqual([`wss://cloud.example/i/i1/ui/rpc?view=${TOKEN}`]);
    FakeSocket.all[0].open();
    FakeSocket.all[0].close('gone');
    expect(f.parent.posted).toHaveLength(0); // the ask waits for the reconnect delay
    await vi.advanceTimersByTimeAsync(500);
    expect(f.parent.posted.map((p) => p.msg)).toEqual([{ type: 'yawble.viewToken.ask', version: 1 }]);
    f.say({ type: 'yawble.viewToken', token: OTHER });
    await vi.advanceTimersByTimeAsync(0);
    expect(FakeSocket.all.map((s) => s.url)).toEqual([`wss://cloud.example/i/i1/ui/rpc?view=${TOKEN}`, `wss://cloud.example/i/i1/ui/rpc?view=${OTHER}`]);
    FakeSocket.all[1].open();
    expect(events).toEqual(['remote.connected', 'remote.disconnected', 'remote.connected']);
  });

  it('no token given: no socket, and the page asks again after a growing wait', async () => {
    const f = frameWindow();
    const urls = viewSocketUrls(f.win as never)!;
    createRemoteApi(urls.first, urls.next);
    FakeSocket.all[0].close();
    await vi.advanceTimersByTimeAsync(500);
    f.say({ type: 'yawble.viewToken', token: null });
    await vi.advanceTimersByTimeAsync(0);
    expect(FakeSocket.all).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(999);
    expect(f.parent.posted).toHaveLength(1);
    await vi.advanceTimersByTimeAsync(1);
    expect(f.parent.posted).toHaveLength(2);
    f.say({ type: 'yawble.viewToken', token: OTHER });
    await vi.advanceTimersByTimeAsync(0);
    expect(FakeSocket.all).toHaveLength(2);
  });

  it('without a next address the socket reconnects to the same one, as the plain remote view does', async () => {
    createRemoteApi('ws://example.invalid/rpc');
    FakeSocket.all[0].close();
    await vi.advanceTimersByTimeAsync(500);
    expect(FakeSocket.all.map((s) => s.url)).toEqual(['ws://example.invalid/rpc', 'ws://example.invalid/rpc']);
  });
});
