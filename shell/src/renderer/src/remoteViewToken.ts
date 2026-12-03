import { EMBED_VERSION } from '../../shared/embedContract';

// The view token of a remote view embedded in the cloud page. The cloud runs these screens in a sandboxed frame with an
// opaque origin, which holds no session of the cloud site, so their socket opens with a token instead of a cookie:
// remote.html?...&view=<token> for the first connection, and for each later one a new token asked of the cloud page
// (yawble.viewToken.ask / yawble.viewToken, shared/embedContract.ts), as a token opens one socket once. A page with no
// `view` in its address (the plain remote view, or a cloud that gives none) connects as it always has: "rpc" next to
// the page, nothing asked.

/** How long the page waits for the cloud page's answer to an ask before it asks again later. */
export const ASK_TIMEOUT_MS = 10_000;

const TOKEN = /^[A-Za-z0-9_-]{16,128}$/;

/** The view token in the page's query (view=...), or null for none or one that is not a token. */
export function viewTokenFromQuery(search: string = typeof location !== 'undefined' ? location.search : ''): string | null {
  const t = new URLSearchParams(search).get('view');
  return t && TOKEN.test(t) ? t : null;
}

/** The socket's address: "rpc" next to the page, ws: or wss: as the page's scheme, with the token when one is given. */
export function socketUrl(pageHref: string, token: string | null): string {
  const url = new URL('rpc', pageHref);
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
  url.search = token ? `?view=${encodeURIComponent(token)}` : '';
  url.hash = '';
  return url.toString();
}

/** The token in a yawble.viewToken message: a token, null (the cloud gives none), or undefined (not that message). */
export function parseViewToken(data: unknown): string | null | undefined {
  if (!data || typeof data !== 'object' || (data as { type?: unknown }).type !== 'yawble.viewToken') return undefined;
  const t = (data as { token?: unknown }).token;
  return typeof t === 'string' && TOKEN.test(t) ? t : null;
}

type Win = Pick<Window, 'addEventListener' | 'removeEventListener' | 'parent' | 'location' | 'setTimeout' | 'clearTimeout'>;

/**
 * Asks the cloud page (the parent window) for a new view token: posts yawble.viewToken.ask to the parent at this
 * page's address's origin (location.origin, which in the sandboxed frame is still the cloud site's) and takes the first
 * yawble.viewToken from the parent at that origin. Resolves the token, or null when the cloud gives none, does not
 * answer within `timeoutMs`, or the page is not in a frame.
 */
export function askParentForViewToken(win: Win = window, timeoutMs = ASK_TIMEOUT_MS): Promise<string | null> {
  const parent = win.parent;
  if (!parent || parent === (win as unknown)) return Promise.resolve(null);
  const origin = win.location.origin;
  return new Promise((resolve) => {
    // done runs only from a message event (after this function returns) or the postMessage catch below, both after
    // timer is set.
    const done = (token: string | null) => {
      win.removeEventListener('message', onMessage);
      win.clearTimeout(timer);
      resolve(token);
    };
    const onMessage = (e: Event) => {
      const m = e as MessageEvent;
      if (m.origin !== origin || m.source !== parent) return;
      const token = parseViewToken(m.data);
      if (token !== undefined) done(token);
    };
    win.addEventListener('message', onMessage);
    const timer = win.setTimeout(() => done(null), timeoutMs);
    try { parent.postMessage({ type: 'yawble.viewToken.ask', version: EMBED_VERSION }, origin); } catch { done(null); }
  });
}

/**
 * The addresses the remote view's socket connects to, one per connection (remoteApi.ts `nextUrl`): with a token in the
 * page's address, the first connection uses it and every later one a token asked of the cloud page (null: none was
 * given; remoteApi then waits and asks again). Without one, null: the socket always connects to "rpc" next to the page.
 */
export function viewSocketUrls(win: Win & { location: Location } = window, ask: () => Promise<string | null> = () => askParentForViewToken(win)):
  { first: string; next: () => Promise<string | null> } | null {
  const first = viewTokenFromQuery(win.location.search);
  if (!first) return null;
  return {
    first: socketUrl(win.location.href, first),
    next: async () => {
      const token = await ask();
      return token ? socketUrl(win.location.href, token) : null;
    },
  };
}
