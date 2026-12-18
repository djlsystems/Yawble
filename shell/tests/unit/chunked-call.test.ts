// @vitest-environment happy-dom
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createChunkedCall, INLINE_CHARS, PIECE_BYTES, type Send } from '../../src/renderer/src/chunkedCall';
import { createRemoteApi } from '../../src/renderer/src/remoteApi';

// The remote view sends a file or long text in pieces. Fakes only: the core is a stand-in that keeps the pieces as
// the real one does (begin, pieces in order, then the request that names the upload), and the socket is a stand-in.

const MiB = 1024 * 1024;
const bytesOf = (n: number) => Uint8Array.from({ length: n }, (_, i) => (i * 31 + 7) & 0xff);
const b64 = (bytes: Uint8Array) => {
  let s = '';
  for (let i = 0; i < bytes.length; i += 0x8000) s += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(s);
};
const unB64 = (text: string) => Uint8Array.from(atob(text), (c) => c.charCodeAt(0));
const coded = (code: string, message = code) => Object.assign(new Error(message), { code });

interface Sent { method: string; params?: Record<string, unknown> }

/** A stand-in core: keeps uploads, and answers a request that names one with the content it stands for. */
function fakeCore(options: { chunkBytes?: number; fail?: (sent: Sent, n: number) => Error | null } = {}) {
  const sent: Sent[] = [];
  const uploads = new Map<string, { size: number; parts: Uint8Array[]; next: number }>();
  let ids = 0;
  const content = (id: unknown) => {
    const u = uploads.get(String(id));
    if (!u) throw coded('bad_params', 'the file being sent is not there any more; send it again');
    uploads.delete(String(id));
    const all = new Uint8Array(u.parts.reduce((n, p) => n + p.length, 0));
    let at = 0;
    for (const p of u.parts) { all.set(p, at); at += p.length; }
    if (all.length !== u.size) throw coded('bad_params', 'the file did not arrive whole');
    return all;
  };
  const send = (async (method: string, params?: Record<string, unknown>) => {
    const record = { method, params: params ? JSON.parse(JSON.stringify(params)) : undefined };
    sent.push(record);
    const failure = options.fail?.(record, sent.length);
    if (failure) throw failure;
    if (method === 'uploads.begin') {
      const id = `u${++ids}`;
      uploads.set(id, { size: params!.size as number, parts: [], next: 0 });
      return { id, chunkBytes: options.chunkBytes ?? 512 * 1024 };
    }
    if (method === 'uploads.chunk') {
      const u = uploads.get(String(params!.id));
      if (!u || params!.index !== u.next) throw coded('bad_params', 'out of order');
      u.parts.push(unB64(params!.base64 as string));
      u.next++;
      return { received: u.parts.reduce((n, p) => n + p.length, 0) };
    }
    if (method === 'uploads.cancel') return { cancelled: uploads.delete(String(params!.id)) };
    // The request the content is for: what it carried, whole or as uploads.
    const p = params ?? {};
    const images = Array.isArray(p.images)
      ? (p.images as Record<string, unknown>[]).map((i) => ({ name: i.name, bytes: i.uploadId ? content(i.uploadId) : unB64(i.base64 as string) }))
      : undefined;
    return { method, got: p.uploadId ? content(p.uploadId) : null, images, params: p };
  }) as Send;
  return { send, sent, uploads, methods: () => sent.map((s) => s.method) };
}

describe('a request with a file or long text, from the remote view', () => {
  it('a small request is sent as it is', async () => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    const params = { teamId: 'tm1', name: 'a.png', base64: b64(bytesOf(100_000)) };
    await call('docs.upload', params);
    expect(core.sent).toEqual([{ method: 'docs.upload', params }]);
  });

  it('a large document goes in pieces, in order, and the request names the upload instead of carrying it', async () => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    const file = bytesOf(PIECE_BYTES * 3 + 1234);
    const params = { teamId: 'tm1', path: 'specs', name: 'big.bin', base64: b64(file) };

    const answer = await call<{ got: Uint8Array; params: Record<string, unknown> }>('docs.upload', params);

    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'uploads.chunk', 'uploads.chunk', 'uploads.chunk', 'docs.upload']);
    expect(core.sent[0].params).toEqual({ size: file.length });
    expect(core.sent.slice(1, 5).map((s) => s.params!.index)).toEqual([0, 1, 2, 3]);
    expect(core.sent.slice(1, 5).map((s) => unB64(s.params!.base64 as string).length)).toEqual([PIECE_BYTES, PIECE_BYTES, PIECE_BYTES, 1234]);
    // The request itself: the same fields, the content replaced by the upload.
    expect(answer.params).toEqual({ teamId: 'tm1', path: 'specs', name: 'big.bin', uploadId: 'u1' });
    expect(answer.got).toEqual(file);
    // No message is large, and the caller's own object is untouched.
    for (const s of core.sent) expect(new TextEncoder().encode(JSON.stringify(s)).length).toBeLessThan(MiB * 0.6);
    expect(Object.keys(params)).toEqual(['teamId', 'path', 'name', 'base64']);
    expect(core.uploads.size).toBe(0);
  });

  it('a piece is never larger than the core says it takes', async () => {
    const core = fakeCore({ chunkBytes: 100_000 });
    const { call } = createChunkedCall(core.send);
    const file = bytesOf(350_000);
    const answer = await call<{ got: Uint8Array }>('docs.upload', { teamId: 'tm1', name: 'f.bin', base64: b64(file) });
    expect(core.sent.filter((s) => s.method === 'uploads.chunk').map((s) => unB64(s.params!.base64 as string).length)).toEqual([100_000, 100_000, 100_000, 50_000]);
    expect(answer.got).toEqual(file);
  });

  it('a large file attached to a backlog item goes in pieces too', async () => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    const file = bytesOf(PIECE_BYTES + 10);
    const answer = await call<{ got: Uint8Array; params: Record<string, unknown> }>('backlog.attach', { id: 3, name: 'shot.png', base64: b64(file) });
    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'uploads.chunk', 'backlog.attach']);
    expect(answer.params).toEqual({ id: 3, name: 'shot.png', uploadId: 'u1' });
    expect(answer.got).toEqual(file);
  });

  it.each([
    ['docs.write', 'text'], ['scripts.write', 'text'], ['scripts.import', 'file'], ['backlog.add', 'body'], ['backlog.edit', 'body'],
  ])('a long text of %s goes in pieces as UTF-8', async (method, field) => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    const text = 'café ☃ 😀 line\n'.repeat(Math.ceil((INLINE_CHARS + 10) / 16));
    const answer = await call<{ got: Uint8Array; params: Record<string, unknown> }>(method, { id: 4, [field]: text });
    expect(new TextDecoder().decode(answer.got)).toBe(text);
    expect(answer.params).toEqual({ id: 4, uploadId: 'u1' });
    expect(core.sent[0]).toEqual({ method: 'uploads.begin', params: { size: new TextEncoder().encode(text).length } });
  });

  it.each(['concierge.send', 'bus.tellManager', 'bus.answer'])('the large images of %s go in pieces, each as its own upload; a small one stays', async (method) => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    const [a, small, c] = [bytesOf(400_000), bytesOf(900), bytesOf(250_000)];
    const params = { teamId: 'tm2', text: 'look', images: [{ name: 'a.png', base64: b64(a) }, { name: 's.png', base64: b64(small) }, { name: 'c.png', base64: b64(c) }] };

    const answer = await call<{ images: { name: string; bytes: Uint8Array }[]; params: Record<string, unknown> }>(method, params);

    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'uploads.chunk', 'uploads.begin', 'uploads.chunk', method]);
    expect(answer.params.images).toEqual([{ name: 'a.png', uploadId: 'u1' }, { name: 's.png', base64: b64(small) }, { name: 'c.png', uploadId: 'u2' }]);
    expect(answer.images.map((i) => [i.name, i.bytes.length])).toEqual([['a.png', a.length], ['s.png', small.length], ['c.png', c.length]]);
    expect(answer.images[0].bytes).toEqual(a);
    expect(answer.images[2].bytes).toEqual(c);
    expect(params.images[0].base64).toBe(b64(a)); // the caller's images are untouched
  });

  it('images that are small together are sent in the request', async () => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    await call('concierge.send', { text: 'hi', images: [{ name: 'a.png', base64: b64(bytesOf(50_000)) }, { name: 'b.png', base64: b64(bytesOf(50_000)) }] });
    expect(core.methods()).toEqual(['concierge.send']);
  });

  it('a request that takes no upload is sent whole, however long', async () => {
    const core = fakeCore();
    const { call } = createChunkedCall(core.send);
    await call('skills.save', { name: 'x', text: 'a'.repeat(INLINE_CHARS * 2), base64: 'b'.repeat(INLINE_CHARS * 2) });
    expect(core.methods()).toEqual(['skills.save']);
  });

  it.each(['unknown_method', 'remote_refused'])('a core that does not take pieces (%s) gets the whole request, and is not asked again until a new connection', async (code) => {
    const core = fakeCore({ fail: (s) => (s.method.startsWith('uploads.') ? coded(code) : null) });
    const chunked = createChunkedCall(core.send);
    const params = { teamId: 'tm1', name: 'big.bin', base64: b64(bytesOf(PIECE_BYTES)) };

    const answer = await chunked.call<{ params: Record<string, unknown> }>('docs.upload', params);
    expect(core.methods()).toEqual(['uploads.begin', 'docs.upload']);
    expect(answer.params).toEqual(params);

    await chunked.call('docs.upload', params);
    expect(core.methods()).toEqual(['uploads.begin', 'docs.upload', 'docs.upload']);

    chunked.reset();
    await chunked.call('docs.upload', params);
    expect(core.methods()).toEqual(['uploads.begin', 'docs.upload', 'docs.upload', 'uploads.begin', 'docs.upload']);
  });

  it('a core that takes pieces but refuses this file says so: the request is not sent whole instead', async () => {
    const core = fakeCore({ fail: (s) => (s.method === 'uploads.begin' ? coded('too_large', 'the file is larger than 25 MB') : null) });
    const { call } = createChunkedCall(core.send);
    const failed = await call('docs.upload', { teamId: 'tm1', name: 'big.bin', base64: b64(bytesOf(PIECE_BYTES)) }).catch((e: Error) => e);
    expect((failed as Error).message).toBe('the file is larger than 25 MB');
    expect(core.methods()).toEqual(['uploads.begin']);
  });

  it('a piece that fails in the middle fails the request: the upload is cancelled and nothing is sent whole', async () => {
    const core = fakeCore({ fail: (s) => (s.method === 'uploads.chunk' && s.params!.index === 1 ? new Error('the connection to the instance closed') : null) });
    const { call } = createChunkedCall(core.send);
    const failed = await call('docs.upload', { teamId: 'tm1', name: 'big.bin', base64: b64(bytesOf(PIECE_BYTES * 3)) }).catch((e: Error) => e);
    expect((failed as Error).message).toBe('the connection to the instance closed');
    await Promise.resolve();
    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'uploads.chunk', 'uploads.cancel']);
    expect(core.sent[3].params).toEqual({ id: 'u1' });
    expect(core.uploads.size).toBe(0);
  });

  it('a second image that fails cancels the first image’s upload too', async () => {
    let begins = 0;
    const core = fakeCore({ fail: (s) => (s.method === 'uploads.begin' && ++begins === 2 ? coded('busy', 'too many files are being sent at once') : null) });
    const { call } = createChunkedCall(core.send);
    const failed = await call('bus.tellManager', {
      teamId: 'tm1', text: 'x', images: [{ name: 'a.png', base64: b64(bytesOf(300_000)) }, { name: 'b.png', base64: b64(bytesOf(300_000)) }],
    }).catch((e: Error) => e);
    expect((failed as Error).message).toBe('too many files are being sent at once');
    await Promise.resolve();
    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'uploads.begin', 'uploads.cancel']);
    expect(core.uploads.size).toBe(0);
  });

  it('a request the core refuses after its pieces arrived fails as itself', async () => {
    const core = fakeCore({ fail: (s) => (s.method === 'docs.upload' ? coded('not_a_folder', "'specs' is not a folder") : null) });
    const { call } = createChunkedCall(core.send);
    const failed = await call('docs.upload', { teamId: 'tm1', path: 'specs', name: 'big.bin', base64: b64(bytesOf(PIECE_BYTES)) }).catch((e) => e);
    expect([(failed as { code: string }).code, (failed as Error).message]).toEqual(['not_a_folder', "'specs' is not a folder"]);
    await Promise.resolve();
    expect(core.methods()).toEqual(['uploads.begin', 'uploads.chunk', 'docs.upload', 'uploads.cancel']);
  });
});

// Through the remote view's own socket: what goes over the wire.
class FakeSocket {
  static OPEN = 1;
  static all: FakeSocket[] = [];
  readyState = 0;
  frames: string[] = [];
  onopen: (() => void) | null = null;
  onmessage: ((m: { data: string }) => void) | null = null;
  onclose: ((e: { reason: string }) => void) | null = null;
  /** What the computer answers to a call; set by the test. */
  static answer: (call: { id: number; method: string; params: Record<string, unknown> }) => Record<string, unknown> = () => ({ result: {} });
  constructor(public url: string) { FakeSocket.all.push(this); }
  send(text: string) {
    this.frames.push(text);
    const call = JSON.parse(text);
    queueMicrotask(() => this.onmessage?.({ data: JSON.stringify({ id: call.id, ...FakeSocket.answer(call) }) }));
  }
  open() { this.readyState = 1; this.onopen?.(); }
  close(reason = '') { this.readyState = 3; this.onclose?.({ reason }); }
}

describe('the remote view’s socket', () => {
  beforeEach(() => {
    FakeSocket.all = [];
    vi.stubGlobal('WebSocket', FakeSocket);
  });
  afterEach(() => vi.unstubAllGlobals());

  it('carries a 3 MB document as messages that are each well under 1 MiB', async () => {
    FakeSocket.answer = (call) => (call.method === 'uploads.begin' ? { result: { id: 'u1', chunkBytes: 512 * 1024 } } : { result: { path: 'big.bin' } });
    const api = createRemoteApi('ws://example.invalid/rpc');
    const socket = FakeSocket.all[0];
    socket.open();

    const answer = await api.call('docs.upload', { teamId: 'tm1', name: 'big.bin', base64: b64(bytesOf(3 * MiB)) });

    expect(answer).toEqual({ path: 'big.bin' });
    const methods = socket.frames.map((f) => JSON.parse(f).method);
    expect(methods).toEqual(['uploads.begin', ...Array(8).fill('uploads.chunk'), 'docs.upload']);
    expect(Math.max(...socket.frames.map((f) => new TextEncoder().encode(f).length))).toBeLessThan(0.6 * MiB);
    expect(JSON.parse(socket.frames[socket.frames.length - 1]).params).toEqual({ teamId: 'tm1', name: 'big.bin', uploadId: 'u1' });
  });

  it('sends the whole document to a computer whose app has no such calls, and asks again after a reconnect', async () => {
    FakeSocket.answer = (call) => (call.method.startsWith('uploads.')
      ? { error: { code: 'remote_refused', message: "'uploads.begin' is not available through the Cloud Link" } }
      : { result: { path: 'big.bin' } });
    vi.useFakeTimers();
    try {
      const api = createRemoteApi('ws://example.invalid/rpc');
      FakeSocket.all[0].open();
      const params = { teamId: 'tm1', name: 'big.bin', base64: b64(bytesOf(MiB)) };
      await api.call('docs.upload', params);
      await api.call('docs.upload', params);
      expect(FakeSocket.all[0].frames.map((f) => JSON.parse(f).method)).toEqual(['uploads.begin', 'docs.upload', 'docs.upload']);
      expect(JSON.parse(FakeSocket.all[0].frames[1]).params).toEqual(params);

      FakeSocket.all[0].close();
      await vi.advanceTimersByTimeAsync(500);
      FakeSocket.all[1].open();
      await api.call('docs.upload', params);
      expect(FakeSocket.all[1].frames.map((f) => JSON.parse(f).method)).toEqual(['uploads.begin', 'docs.upload']);
    } finally {
      vi.useRealTimers();
    }
  });
});
