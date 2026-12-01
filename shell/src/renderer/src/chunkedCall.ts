import { base64Bytes } from './base64';

/** One request to the core and its answer: the remote view's own way of asking (remoteApi.ts). */
export type Send = <T>(method: string, params?: Record<string, unknown>) => Promise<T>;

/** A request whose parameters are longer than this (as JSON text) has its file or long text sent in pieces. */
export const INLINE_CHARS = 256 * 1024;

/** The bytes in one piece. As base64 inside its request a piece is about 512 KiB of text. */
export const PIECE_BYTES = 384 * 1024;

/** A field shorter than this stays in the request: sending it in pieces would save nothing. */
const FIELD_CHARS = 16 * 1024;

// The requests that carry a file or a long text, and the field it is in (the core's Uploads/UploadRpc.cs has the
// same lists). A request that is not here is always sent whole.
const FILE_FIELDS: Record<string, string> = { 'docs.upload': 'base64', 'backlog.attach': 'base64' };
const TEXT_FIELDS: Record<string, string> = {
  'docs.write': 'text', 'scripts.write': 'text', 'scripts.import': 'file', 'backlog.add': 'body', 'backlog.edit': 'body',
};
const IMAGE_REQUESTS = new Set(['concierge.send', 'bus.tellManager', 'bus.answer']);

/** A large field of a request: its bytes, and the same request with the field named by an upload instead. */
interface Large { bytes(): Uint8Array; replace(params: Record<string, unknown>, id: string): void }

function largeFields(method: string, params: Record<string, unknown>): Large[] {
  const long = (v: unknown): v is string => typeof v === 'string' && v.length > FIELD_CHARS;
  const swap = (field: string, bytes: () => Uint8Array): Large => ({
    bytes,
    replace: (p, id) => { delete p[field]; p.uploadId = id; },
  });
  const file = FILE_FIELDS[method];
  if (file) { const v = params[file]; return long(v) ? [swap(file, () => base64Bytes(v))] : []; }
  const text = TEXT_FIELDS[method];
  if (text) { const v = params[text]; return long(v) ? [swap(text, () => new TextEncoder().encode(v))] : []; }
  if (!IMAGE_REQUESTS.has(method) || !Array.isArray(params.images)) return [];
  return params.images.flatMap((image: unknown, i: number): Large[] => {
    const data = (image as { base64?: unknown } | null)?.base64;
    if (!long(data)) return [];
    return [{
      // A pasted image may arrive as a data: URL; the bytes are what follows its comma.
      bytes: () => base64Bytes(data.startsWith('data:') && data.includes(',') ? data.slice(data.indexOf(',') + 1) : data),
      replace: (p, id) => {
        const images = [...(p.images as Record<string, unknown>[])];
        const { base64: _, ...rest } = images[i];
        images[i] = { ...rest, uploadId: id };
        p.images = images;
      },
    }];
  });
}

function toBase64(bytes: Uint8Array): string {
  let binary = '';
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}

/** The core does not take files in pieces: an older one has no such method, and a read-only viewer may not send any. */
const notOffered = (e: unknown) => ['unknown_method', 'remote_refused'].includes((e as { code?: string } | null)?.code ?? '');

/**
 * Wraps the remote view's requests so that none is large: a file or long text in a request (a document added or
 * edited, images attached to a message, a script's file, a backlog item's text) goes to the core in pieces first
 * (uploads.begin, then uploads.chunk for each piece in order), and the request then names the upload ("uploadId")
 * where the content was. The core puts the content back before it runs the request, so the answer is the same.
 *
 * A small request is sent as it is. A core that does not take pieces gets the whole request, and is not asked
 * again until `reset` (a new connection: the computer may run another version by then). When a piece or the
 * request itself fails, the uploads begun for it are cancelled and the failure is the caller's.
 *
 * Only the remote view uses this (the app's own window talks to its core directly), so the upload methods are
 * sent through `send` and are not among the methods the window may use.
 */
export function createChunkedCall(send: Send): { call: Send; reset(): void } {
  let offered = true;

  const call = async <T>(method: string, params?: Record<string, unknown>): Promise<T> => {
    if (!offered || !params) return send<T>(method, params);
    const large = largeFields(method, params);
    if (large.length === 0 || JSON.stringify(params).length <= INLINE_CHARS) return send<T>(method, params);

    const begun: string[] = [];
    const next = { ...params };
    try {
      for (const field of large) {
        const bytes = field.bytes();
        let upload: { id: string; chunkBytes?: number };
        try {
          upload = await send<{ id: string; chunkBytes?: number }>('uploads.begin', { size: bytes.length });
        } catch (e) {
          if (begun.length > 0 || !notOffered(e)) throw e;
          offered = false;
          return await send<T>(method, params);
        }
        begun.push(upload.id);
        const piece = Math.max(1, Math.min(PIECE_BYTES, upload.chunkBytes ?? PIECE_BYTES));
        for (let at = 0, index = 0; at < bytes.length; at += piece, index++)
          await send('uploads.chunk', { id: upload.id, index, base64: toBase64(bytes.subarray(at, at + piece)) });
        field.replace(next, upload.id);
      }
      return await send<T>(method, next);
    } catch (e) {
      // Best effort: an upload the core already used or dropped is simply not there.
      for (const id of begun) void send('uploads.cancel', { id }).catch(() => undefined);
      throw e;
    }
  };

  return { call, reset: () => { offered = true; } };
}
