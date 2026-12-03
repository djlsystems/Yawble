import { instanceIdFromPath, loadDeviceKey, localSigner, type CallSig, type DeviceSigner } from './deviceKey';

// Who signs the remote view's calls (documents/cloud-link-signing-design.md, "In the cloud: the site's page signs for
// its frame"). The cloud runs these screens in a sandboxed frame with an opaque origin and no IndexedDB, so there the
// site's own page (the frame's parent) keeps the device key and signs for its frame over postMessage:
//   frame -> site { type: 'yawble.deviceKey.ask', version: 1, id }  -> { type: 'yawble.deviceKey', id, publicKey, kid, fingerprint } | { ..., id, error }
//   frame -> site { type: 'yawble.sign.ask', version: 1, id, method, params } -> { type: 'yawble.sign', id, sig } | { ..., id, error }
// The frame posts to window.parent at location.origin (the address's origin, still the cloud site's in the sandbox)
// and takes an answer only from window.parent at that origin, matched by its id. It never asks window.opener or anyone
// else. Outside the site frame the local key is used (an IndexedDB key, for the plain remote view next to the desktop);
// with none (top-level cloud remote.html: no IndexedDB) the calls go out unsigned.

export const PARENT_SIGNER_VERSION = 1;
/** How long the frame waits for yawble.deviceKey (once, at start). */
export const KEY_ASK_MS = 2_000;
/** How long the frame waits for each yawble.sign. */
export const SIGN_ASK_MS = 5_000;

const KID = /^[0-9a-f]{64}$/;
const B64URL = /^[A-Za-z0-9_-]+$/;

export type FrameWin = Pick<Window, 'addEventListener' | 'removeEventListener' | 'parent' | 'location' | 'setTimeout' | 'clearTimeout'>;

/** The page runs in the cloud site's frame: remote.html?embed=1 with a parent window. */
export function inSiteFrame(win: Pick<Window, 'parent' | 'location'>): boolean {
  let embed: boolean;
  try { embed = new URLSearchParams(win.location.search).get('embed') === '1'; } catch { embed = false; }
  return embed && !!win.parent && win.parent !== (win as unknown);
}

interface Waiter { type: string; resolve(data: Record<string, unknown> | null): void }

/**
 * A channel to the parent: `ask` posts one message with a fresh id and resolves the parent's answer of `answerType`
 * with that id, or null when none comes within `ms` (or the post fails). Late answers and anything not from the parent
 * at this address's origin are ignored.
 */
function parentChannel(win: FrameWin) {
  const parent = win.parent;
  const origin = win.location.origin;
  const waiting = new Map<string, Waiter>();
  const prefix = `f${Math.floor(Math.random() * 0x7fffffff).toString(36)}`;
  let n = 0;
  win.addEventListener('message', (e: Event) => {
    const m = e as MessageEvent;
    if (m.source !== parent || m.origin !== origin) return;
    const data = m.data as Record<string, unknown> | null;
    if (!data || typeof data !== 'object' || Array.isArray(data)) return;
    const id = data.id;
    if (typeof id !== 'string') return;
    const w = waiting.get(id);
    if (!w || data.type !== w.type) return;
    waiting.delete(id);
    w.resolve(data);
  });
  const ask = (message: Record<string, unknown>, answerType: string, ms: number): Promise<Record<string, unknown> | null> => {
    const id = `${prefix}-${++n}`;
    return new Promise((resolve) => {
      const timer = win.setTimeout(() => { if (waiting.delete(id)) resolve(null); }, ms);
      waiting.set(id, { type: answerType, resolve: (d) => { win.clearTimeout(timer); resolve(d); } });
      try {
        parent.postMessage({ ...message, version: PARENT_SIGNER_VERSION, id }, origin);
      } catch {
        waiting.delete(id);
        win.clearTimeout(timer);
        resolve(null);
      }
    });
  };
  return { ask };
}

function isSig(v: unknown): v is CallSig {
  return !!v && typeof v === 'object' && !Array.isArray(v);
}

/**
 * The site's page as signer: asks yawble.deviceKey.ask once (2 s). Rejects with no answer (an older site) or an
 * `error` answer, so the view falls back to unsigned. Each sign asks yawble.sign.ask (5 s): the parent's `sig` is
 * used unchanged; a timeout or an `error` gives null, and that call goes out unsigned.
 */
export async function askParentSigner(win: FrameWin, keyMs = KEY_ASK_MS, signMs = SIGN_ASK_MS): Promise<DeviceSigner> {
  if (!inSiteFrame(win)) throw new Error('not in the site frame');
  const channel = parentChannel(win);
  const answer = await channel.ask({ type: 'yawble.deviceKey.ask' }, 'yawble.deviceKey', keyMs);
  if (!answer) throw new Error('the site did not answer yawble.deviceKey.ask');
  if (answer.error !== undefined) throw new Error(`the site has no device key (${String(answer.error)})`);
  const { publicKey, kid, fingerprint } = answer;
  if (typeof publicKey !== 'string' || !B64URL.test(publicKey) || typeof kid !== 'string' || !KID.test(kid) || typeof fingerprint !== 'string') {
    throw new Error('the site answered yawble.deviceKey with no key');
  }
  return {
    publicKey,
    kid,
    fingerprint,
    sign: async (method, params) => {
      // Plain JSON, as the unsigned call would send it (the site signs JSON.stringify(params ?? {})).
      let plain: unknown;
      try { plain = params ? JSON.parse(JSON.stringify(params)) as unknown : null; } catch { return null; }
      const a = await channel.ask({ type: 'yawble.sign.ask', method, params: plain }, 'yawble.sign', signMs);
      if (!a || a.error !== undefined || !isSig(a.sig)) return null;
      return a.sig;
    },
  };
}

type PageWin = FrameWin & { indexedDB?: IDBFactory };

/**
 * The signer this page uses: in the site frame the parent; otherwise the local key for the computer in the address
 * (/i/<id>/ui/), null when the address names none (the plain remote view: unsigned, no banner). The local key rejects
 * when the page has no IndexedDB (no-storage: unsigned).
 */
export function chooseSigner(win: PageWin): (() => Promise<DeviceSigner>) | null {
  if (inSiteFrame(win)) return () => askParentSigner(win);
  const instanceId = instanceIdFromPath(win.location.pathname);
  if (!instanceId) return null;
  return async () => {
    let idb: IDBFactory | undefined;
    try { idb = win.indexedDB; } catch { idb = undefined; } // an opaque origin may throw SecurityError here
    if (!idb) throw new Error('this page has no IndexedDB');
    return localSigner(await loadDeviceKey(idb), instanceId);
  };
}
