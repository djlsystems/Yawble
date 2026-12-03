// The remote view's device key (deviceKey.ts) against documents/cloud-link-signing-design.md: the kid and fingerprint
// of an SPKI, the key kept in IndexedDB and not extractable, and a call's `sig` that Node's own crypto verifies over
// exactly the six-line text (IEEE P1363, as .NET's VerifyData with IeeeP1363FixedFieldConcatenation).
// Fakes only: WebCrypto is Node's globalThis.crypto, IndexedDB is an in-memory fake.
import { createHash, createPublicKey, verify } from 'node:crypto';
import { describe, expect, it } from 'vitest';
import {
  base64url, defaultDeviceName, deviceNameProblem, DEVICE_DB, DEVICE_KEY, DEVICE_STORE, fingerprintOf, instanceIdFromPath,
  kidOf, loadDeviceKey, signCall, signedText,
} from '../../src/renderer/src/deviceKey';
import { FakeIndexedDB, refusingIndexedDB } from './fake-indexeddb';

const subtle = globalThis.crypto.subtle;
// A P-256 SPKI made once with Node, and the SHA-256 of its DER worked out then.
const KNOWN_SPKI = 'MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE1xFafvAVa+YedUiLTdDfeHB47diUoSx4G5f3JVKBCdgAfmyMRFrZdyTBQoLq9ASHdtnfontxh3JBBT/Oo0MMlw==';
const KNOWN_KID = '7c43834a4978b5bcd6ac2b12c88e40b8a96cd97ee525cd9f3e30a4a01824197b';

const fromB64url = (s: string) => Buffer.from(s.replace(/-/g, '+').replace(/_/g, '/'), 'base64');

describe('kid and fingerprint', () => {
  it('the kid of a known SPKI is the lowercase hex SHA-256 of its DER; the fingerprint its first 8 bytes in 4 groups', async () => {
    const der = new Uint8Array(Buffer.from(KNOWN_SPKI, 'base64'));
    const kid = await kidOf(der, subtle);
    expect(kid).toBe(KNOWN_KID);
    expect(kid).toMatch(/^[0-9a-f]{64}$/);
    expect(fingerprintOf(kid)).toBe('7C43-834A-4978-B5BC');
    expect(base64url(der)).toBe(KNOWN_SPKI.replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, ''));
  });
});

describe('the key in IndexedDB', () => {
  it('is made once, kept in yawble-device / keys / device, the same kid on a second load, and not extractable', async () => {
    const idb = new FakeIndexedDB();
    const first = await loadDeviceKey(idb.asFactory(), subtle);
    expect(idb.opened).toEqual([DEVICE_DB]);
    const stored = idb.value(DEVICE_DB, DEVICE_STORE, DEVICE_KEY) as CryptoKeyPair;
    expect(stored.privateKey).toBe(first.keys.privateKey);

    const second = await loadDeviceKey(idb.asFactory(), subtle);
    expect(second.kid).toBe(first.kid);
    expect(second.fingerprint).toBe(first.fingerprint);
    expect(second.keys.privateKey).toBe(first.keys.privateKey);

    expect(first.keys.privateKey.extractable).toBe(false);
    expect(first.keys.privateKey.algorithm).toMatchObject({ name: 'ECDSA', namedCurve: 'P-256' });
    await expect(subtle.exportKey('pkcs8', first.keys.privateKey)).rejects.toThrow();
    await expect(subtle.exportKey('jwk', first.keys.privateKey)).rejects.toThrow();

    // The kid is the hash of the public key it sends, as the computer works it out.
    expect(first.kid).toBe(createHash('sha256').update(fromB64url(first.publicKey)).digest('hex'));
    expect(first.publicKey).not.toMatch(/[+/=]/);
  });

  it('two pages making a key at once both end with the first one stored', async () => {
    const idb = new FakeIndexedDB();
    const [a, b] = await Promise.all([loadDeviceKey(idb.asFactory(), subtle), loadDeviceKey(idb.asFactory(), subtle)]);
    expect(a.kid).toBe(b.kid);
  });

  it('a page with no IndexedDB (an opaque origin) gets a rejection, not a key', async () => {
    await expect(loadDeviceKey(refusingIndexedDB, subtle)).rejects.toThrow(/SecurityError/);
  });
});

describe('a signed call', () => {
  it('verifies with Node over exactly the six lines, as P1363 r||s; a changed method, p or computer does not', async () => {
    const key = await loadDeviceKey(new FakeIndexedDB().asFactory(), subtle);
    const nonce = new Uint8Array(16).map((_, i) => i * 7);
    const sig = await signCall(key, 'inst-42', 'teams.list', { teamId: 3, name: 'é' }, { subtle, now: 1796270044821.6, nonce });

    expect(Object.keys(sig).sort()).toEqual(['kid', 'nonce', 'p', 's', 'ts', 'v']);
    expect(sig.v).toBe(1);
    expect(sig.kid).toBe(key.kid);
    expect(sig.p).toBe('{"teamId":3,"name":"é"}');
    expect(sig.ts).toBe(1796270044821);
    expect(sig.nonce).toBe(base64url(nonce));
    expect(sig.nonce).toMatch(/^[A-Za-z0-9_-]{22}$/);
    expect(fromB64url(sig.s)).toHaveLength(64);

    const pHash = createHash('sha256').update(Buffer.from(sig.p, 'utf8')).digest('hex');
    const text = `yawble-call/1\ninst-42\nteams.list\n${pHash}\n${sig.nonce}\n1796270044821`;
    expect(signedText('inst-42', 'teams.list', pHash, sig.nonce, sig.ts)).toBe(text);

    const pub = createPublicKey({ key: fromB64url(key.publicKey), format: 'der', type: 'spki' });
    const ok = (t: string) => verify('sha256', Buffer.from(t, 'utf8'), { key: pub, dsaEncoding: 'ieee-p1363' }, fromB64url(sig.s));
    expect(ok(text)).toBe(true);
    expect(ok(text + '\n')).toBe(false);
    expect(ok(text.replace('teams.list', 'teams.delete'))).toBe(false);
    expect(ok(text.replace('inst-42', 'inst-43'))).toBe(false);
    expect(ok(text.replace(pHash, createHash('sha256').update('{"teamId":4,"name":"é"}').digest('hex')))).toBe(false);
  });

  it('no params sign as {}; each call gets a fresh 16-byte nonce', async () => {
    const key = await loadDeviceKey(new FakeIndexedDB().asFactory(), subtle);
    const a = await signCall(key, 'i', 'core.getInfo', undefined, { subtle });
    const b = await signCall(key, 'i', 'core.getInfo', null, { subtle });
    expect(a.p).toBe('{}');
    expect(b.p).toBe('{}');
    expect(a.nonce).not.toBe(b.nonce);
    expect(fromB64url(a.nonce)).toHaveLength(16);
    expect(Number.isInteger(a.ts)).toBe(true);
  });
});

describe('the page', () => {
  it('knows the computer from the cloud address /i/<id>/ui/, and nothing elsewhere', () => {
    expect(instanceIdFromPath('/i/abc123/ui/remote.html')).toBe('abc123');
    expect(instanceIdFromPath('/i/a%20b/ui/remote.html')).toBe('a b');
    expect(instanceIdFromPath('/remote.html')).toBeNull();
    expect(instanceIdFromPath('/i/abc123/remote.html')).toBeNull();
    expect(instanceIdFromPath('/i/%E0%A4%A/ui/remote.html')).toBeNull();
    expect(instanceIdFromPath('/i/a%0Ab/ui/remote.html')).toBeNull();
  });

  it('names the device from the browser, and checks a name as device.enroll does', () => {
    expect(defaultDeviceName('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36')).toBe('Chrome on Windows');
    expect(defaultDeviceName('Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36 Edg/131.0')).toBe('Edge on Windows');
    expect(defaultDeviceName('Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1')).toBe('Safari on iOS');
    expect(defaultDeviceName('Mozilla/5.0 (Macintosh; Intel Mac OS X 14.5; rv:132.0) Gecko/20100101 Firefox/132.0')).toBe('Firefox on macOS');
    expect(defaultDeviceName('Mozilla/5.0 (Linux; Android 14) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Mobile Safari/537.36')).toBe('Chrome on Android');
    expect(defaultDeviceName('')).toBe('Browser');
    expect(deviceNameProblem('  My phone ')).toBeNull();
    expect(deviceNameProblem('   ')).not.toBeNull();
    expect(deviceNameProblem('x'.repeat(61))).not.toBeNull();
    expect(deviceNameProblem('x'.repeat(60))).toBeNull();
    expect(deviceNameProblem('a\u0007b')).not.toBeNull();
  });
});
