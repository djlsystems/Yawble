import type { AvailableBackend, CoreInfo } from '../../shared/coreTypes';
import type { CoreEvent, YawbleApi } from '../../shared/ipc';
import { createChunkedCall } from './chunkedCall';
import { openMemberTerminalById } from './memberTerminal';

interface Pending {
  resolve(value: unknown): void;
  reject(error: Error): void;
}

/**
 * The same window API as the desktop's preload bridge, over a WebSocket at "rpc" next to the page: whatever is behind
 * it relays the core's JSON-RPC unchanged ({id, method, params} out; {id, result} or {id, error} and pushes {event,
 * data} in). A call is sent at once or it fails: calls made while the first connection opens wait for it; when a
 * connection closes every waiting call fails, and until the next one is open a new call fails at once.
 *
 * No message is large: a file or long text in a call goes to the core in pieces first (chunkedCall.ts), so whatever
 * relays the socket can keep its messages small.
 *
 * `nextUrl`, when given, is asked for the address of every connection after the first (the cloud's embedded view: a
 * view token opens one socket once, remoteViewToken.ts). Null, or a failure, means none yet: it is asked again after
 * the same growing wait as a closed connection.
 */
export function createRemoteApi(socketUrl: string = defaultSocketUrl(), nextUrl?: () => Promise<string | null>): YawbleApi {
  const pending = new Map<number, Pending>();
  const listeners = new Set<(event: CoreEvent) => void>();
  const queue: string[] = [];
  let nextId = 0;
  let socket: WebSocket | null = null;
  let retry = 500;
  // True only while the page's first connection is opening: the one time a call waits for a socket.
  let starting = true;
  const CLOSED = 'the connection to the instance closed';

  let first = true;
  const later = () => {
    setTimeout(connect, retry);
    retry = Math.min(retry * 2, 10_000);
  };
  const connect = () => {
    if (first || !nextUrl) {
      first = false;
      open(socketUrl);
      return;
    }
    nextUrl().then((url) => { if (url) open(url); else later(); }, later);
  };
  const open = (url: string) => {
    const ws = new WebSocket(url);
    socket = ws;
    ws.onopen = () => {
      starting = false;
      retry = 500;
      // The computer behind a new connection may run another version: ask again whether it takes files in pieces.
      chunked.reset();
      for (const text of queue.splice(0)) ws.send(text);
      for (const l of listeners) l({ event: 'remote.connected', data: null });
    };
    ws.onmessage = (m) => {
      const message = JSON.parse(String(m.data));
      if (message.id === undefined || message.id === null) {
        if (typeof message.event === 'string') for (const l of listeners) l({ event: message.event, data: message.data });
        return;
      }
      const waiter = pending.get(message.id);
      if (!waiter) return;
      pending.delete(message.id);
      // The code rides on the Error (as the desktop's CoreRpcError): remote_refused is the Cloud Link's own refusal.
      if (message.error) waiter.reject(Object.assign(new Error(message.error.message ?? message.error.code ?? 'error'), { code: message.error.code }));
      else waiter.resolve(message.result);
    };
    ws.onclose = (e) => {
      socket = null;
      starting = false;
      const why = e.reason || CLOSED;
      // Every call that waits has failed for its caller, the ones not sent yet too: none of them is sent later.
      queue.length = 0;
      for (const w of pending.values()) w.reject(new Error(why));
      pending.clear();
      for (const l of listeners) l({ event: 'remote.disconnected', data: { reason: why } });
      later();
    };
  };
  connect();

  const send = <T>(method: string, params?: Record<string, unknown>): Promise<T> =>
    new Promise<T>((resolve, reject) => {
      const open = socket?.readyState === WebSocket.OPEN;
      if (!open && !starting) { reject(new Error(CLOSED)); return; }
      const id = ++nextId;
      pending.set(id, { resolve: resolve as (v: unknown) => void, reject });
      const text = JSON.stringify({ id, method, params: params ? JSON.parse(JSON.stringify(params)) : null });
      if (open) socket!.send(text);
      else queue.push(text);
    });
  const chunked = createChunkedCall(send);
  const call = chunked.call;

  return {
    remote: true,
    getInfo: () => call<CoreInfo>('core.getInfo'),
    getAvailableBackends: () => call<AvailableBackend[]>('sandbox.getAvailableBackends'),
    call,
    onEvent: (listener) => {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },
    // An agent's terminal: in this page, on its team's page in that member's pane (memberTerminal.ts), not in a
    // browser window of its own. (A #terminal/<id> link opens the bare terminal page.)
    openTerminal: async (memberId) => { await openMemberTerminalById(memberId); },
    // No OS folder picker in a browser: the person types the folder's path on the instance.
    pickFolder: async () => null,
  };
}

function defaultSocketUrl(): string {
  const url = new URL('rpc', window.location.href);
  url.protocol = url.protocol === 'https:' ? 'wss:' : 'ws:';
  url.hash = '';
  return url.toString();
}
