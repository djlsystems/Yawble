// This browser's device key for signed Cloud Link calls (documents/cloud-link-signing-design.md, "Device keys" and
// "Signing a call"). One non-extractable ECDSA P-256 key per browser origin, kept as a CryptoKeyPair in IndexedDB
// (database yawble-device, store keys, key device), so loading the page again uses the same key. The computer knows it
// by its kid (lowercase hex SHA-256 of the SPKI DER); people compare its fingerprint (the first 8 bytes of that hash,
// uppercase hex in 4 groups), which the Yawble window on the computer shows too.

export const DEVICE_DB = 'yawble-device';
export const DEVICE_STORE = 'keys';
export const DEVICE_KEY = 'device';

/** The first line of every signed text. */
export const SIGNED_TEXT_VERSION = 'yawble-call/1';

export interface DeviceKey {
  keys: CryptoKeyPair;
  /** The public key as SPKI DER. */
  spki: Uint8Array;
  /** The SPKI DER, base64url without padding: device.enroll's publicKey. */
  publicKey: string;
  /** Lowercase hex SHA-256 of the SPKI DER (64 chars). */
  kid: string;
  /** e.g. A1B2-C3D4-E5F6-0718. */
  fingerprint: string;
}

/** A signed call's `sig` (no outer params go with it: the params are the JSON text p). */
export interface CallSig {
  v: 1;
  kid: string;
  nonce: string;
  ts: number;
  p: string;
  s: string;
}

const utf8 = (text: string): Uint8Array => new TextEncoder().encode(text);

export function hex(bytes: Uint8Array): string {
  let out = '';
  for (const b of bytes) out += b.toString(16).padStart(2, '0');
  return out;
}

export function base64url(bytes: Uint8Array): string {
  let bin = '';
  for (const b of bytes) bin += String.fromCharCode(b);
  return btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

async function sha256(subtle: SubtleCrypto, bytes: Uint8Array): Promise<Uint8Array> {
  return new Uint8Array(await subtle.digest('SHA-256', bytes as BufferSource));
}

/** The kid of an SPKI DER public key. */
export async function kidOf(spki: Uint8Array, subtle: SubtleCrypto = crypto.subtle): Promise<string> {
  return hex(await sha256(subtle, spki));
}

/** The fingerprint people compare, from a kid: its first 8 bytes in uppercase hex, 4 groups of 4. */
export function fingerprintOf(kid: string): string {
  const h = kid.slice(0, 16).toUpperCase();
  return `${h.slice(0, 4)}-${h.slice(4, 8)}-${h.slice(8, 12)}-${h.slice(12, 16)}`;
}

/** The text a call's signature covers: six lines joined with \n, no trailing newline. */
export function signedText(instanceId: string, method: string, pSha256Hex: string, nonce: string, ts: number): string {
  return [SIGNED_TEXT_VERSION, instanceId, method, pSha256Hex, nonce, String(ts)].join('\n');
}

// ------------------------------------------------------------------------------------------------ IndexedDB

function request<T>(r: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    r.onsuccess = () => resolve(r.result);
    r.onerror = () => reject(r.error ?? new Error('IndexedDB request failed'));
  });
}

function finished(tx: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    tx.oncomplete = () => resolve();
    tx.onerror = () => reject(tx.error ?? new Error('IndexedDB transaction failed'));
    tx.onabort = () => reject(tx.error ?? new Error('IndexedDB transaction aborted'));
  });
}

function openDb(idb: IDBFactory): Promise<IDBDatabase> {
  const r = idb.open(DEVICE_DB, 1);
  r.onupgradeneeded = () => {
    if (!r.result.objectStoreNames.contains(DEVICE_STORE)) r.result.createObjectStore(DEVICE_STORE);
  };
  return request(r);
}

function isPair(v: unknown): v is CryptoKeyPair {
  const p = v as CryptoKeyPair | null | undefined;
  return !!p && typeof p === 'object' && !!p.privateKey && !!p.publicKey;
}

function stored(db: IDBDatabase): Promise<unknown> {
  return request(db.transaction(DEVICE_STORE, 'readonly').objectStore(DEVICE_STORE).get(DEVICE_KEY));
}

/**
 * This origin's device key: the stored one, or a new one stored now. Two pages making one at the same time keep the
 * first stored (add, not put), and both use it. Rejects when the browser gives this page no IndexedDB (the cloud's
 * sandboxed view runs in an opaque origin, which has none) or no WebCrypto.
 */
export async function loadDeviceKey(idb?: IDBFactory, subtle?: SubtleCrypto): Promise<DeviceKey> {
  const factory = idb ?? globalThis.indexedDB;
  const sc = subtle ?? globalThis.crypto?.subtle;
  if (!factory) throw new Error('this page has no IndexedDB');
  if (!sc) throw new Error('this page has no WebCrypto');
  const db = await openDb(factory);
  try {
    const was = await stored(db);
    let pair = isPair(was) ? was : null;
    if (!pair) {
      const made = await sc.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, false, ['sign', 'verify']) as CryptoKeyPair;
      const tx = db.transaction(DEVICE_STORE, 'readwrite');
      const store = tx.objectStore(DEVICE_STORE);
      // A stored value that is not a key pair is replaced; an empty slot is only added to (another page may race us).
      if (was !== undefined) store.put(made, DEVICE_KEY);
      else store.add(made, DEVICE_KEY);
      try { await finished(tx); } catch { /* another page stored its key first: use that one */ }
      const now = await stored(db);
      if (!isPair(now)) throw new Error('the device key could not be stored');
      pair = now;
    }
    const spki = new Uint8Array(await sc.exportKey('spki', pair.publicKey));
    const kid = await kidOf(spki, sc);
    return { keys: pair, spki, publicKey: base64url(spki), kid, fingerprint: fingerprintOf(kid) };
  } finally {
    db.close();
  }
}

// ------------------------------------------------------------------------------------------------ signing

export interface SignOptions {
  subtle?: SubtleCrypto;
  /** Unix milliseconds; Date.now() by default. */
  now?: number;
  /** 16 bytes; random by default. */
  nonce?: Uint8Array;
}

/** The `sig` of a call to the computer `instanceId`: p = JSON.stringify(params ?? {}), a fresh nonce, ts now. */
export async function signCall(key: DeviceKey, instanceId: string, method: string, params: unknown, opts: SignOptions = {}): Promise<CallSig> {
  const sc = opts.subtle ?? crypto.subtle;
  const p = JSON.stringify(params ?? {});
  const nonce = base64url(opts.nonce ?? crypto.getRandomValues(new Uint8Array(16)));
  const ts = Math.floor(opts.now ?? Date.now());
  const text = signedText(instanceId, method, hex(await sha256(sc, utf8(p))), nonce, ts);
  const s = new Uint8Array(await sc.sign({ name: 'ECDSA', hash: 'SHA-256' }, key.keys.privateKey, utf8(text) as BufferSource));
  return { v: 1, kid: key.kid, nonce, ts, p, s: base64url(s) };
}

// ------------------------------------------------------------------------------------------------ signers

/**
 * What signs this view's calls: the key's publicKey / kid / fingerprint (device.enroll and device.status use them) and
 * `sign`, which gives a call's `sig`, or null when this call cannot be signed now (it then goes out unsigned). Two
 * kinds: the local IndexedDB key (localSigner) and, in the cloud site's frame, the site's page (parentSigner.ts).
 */
export interface DeviceSigner {
  publicKey: string;
  kid: string;
  fingerprint: string;
  sign(method: string, params: Record<string, unknown>): Promise<CallSig | null>;
}

/** The local key as signer, for calls to the computer `instanceId`. */
export function localSigner(key: DeviceKey, instanceId: string, subtle?: SubtleCrypto): DeviceSigner {
  return {
    publicKey: key.publicKey,
    kid: key.kid,
    fingerprint: key.fingerprint,
    sign: (method, params) => signCall(key, instanceId, method, params, { subtle }),
  };
}

// ------------------------------------------------------------------------------------------------ the page

/**
 * The computer this view shows, as the cloud serves it: /i/<instance id>/ui/remote.html. The desktop rebuilds the
 * signed text with its own id, so a wrong one here only makes the call fail its check. Null for any other address
 * (the plain remote view next to the desktop): calls there are not signed. Used only for the local key: in the cloud
 * site's frame the site's page signs with its own instance id (parentSigner.ts).
 */
export function instanceIdFromPath(pathname: string): string | null {
  const m = /^\/i\/([^/]+)\/ui\//.exec(pathname);
  if (!m) return null;
  try {
    const id = decodeURIComponent(m[1]);
    // eslint-disable-next-line no-control-regex
    return id && !/[\u0000-\u001f\u007f]/.test(id) ? id : null;
  } catch {
    return null;
  }
}

/** A name for this device from the browser, e.g. "Chrome on Windows". */
export function defaultDeviceName(userAgent: string = typeof navigator !== 'undefined' ? navigator.userAgent : ''): string {
  const ua = userAgent;
  const browser = /Edg(e|A|iOS)?\//.test(ua) ? 'Edge'
    : /OPR\//.test(ua) ? 'Opera'
    : /Firefox\/|FxiOS\//.test(ua) ? 'Firefox'
    : /Chrome\/|CriOS\//.test(ua) ? 'Chrome'
    : /Safari\//.test(ua) ? 'Safari'
    : 'Browser';
  const os = /Windows/.test(ua) ? 'Windows'
    : /iPhone|iPad|iPod/.test(ua) ? 'iOS'
    : /Android/.test(ua) ? 'Android'
    : /CrOS/.test(ua) ? 'ChromeOS'
    : /Mac OS X|Macintosh/.test(ua) ? 'macOS'
    : /Linux/.test(ua) ? 'Linux'
    : '';
  return os ? `${browser} on ${os}` : browser;
}

/** device.enroll's rule for a name: trimmed, 1-60 characters, no control characters. The error, or null when fine. */
export function deviceNameProblem(name: string): string | null {
  const n = name.trim();
  if (!n) return 'Give this device a name.';
  if (n.length > 60) return 'The name is at most 60 characters.';
  // eslint-disable-next-line no-control-regex
  if (/[\u0000-\u001f\u007f-\u009f]/.test(n)) return 'The name cannot hold control characters.';
  return null;
}
