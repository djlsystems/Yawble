// The debug helper of a Debug run: a thread inside the script's own process. It attaches Node's built-in inspector to
// the script's thread (no port is opened), and talks to the app over the run's bus, as the Yawble module does. While
// the script is paused this thread keeps going, so it never prints (output from here would wait for the script's
// thread): everything it has to say goes to the app.
import { parentPort, workerData } from 'node:worker_threads';
import { Session } from 'node:inspector';
import http from 'node:http';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import { startDebugger } from './debug-core.js';

const proxyUrl = process.env.HTTP_PROXY || process.env.http_proxy || process.env.ALL_PROXY || process.env.all_proxy;
const token = process.env.YAWBLE_RUN_TOKEN;
const BUS = 'http://bus.yawble.internal/mcp';
let nextId = 0;

/** One JSON-RPC call to the app. Rejects with the app's plain message when it refuses. */
function rpc(method, params) {
  return new Promise((resolve, reject) => {
    const proxy = new URL(proxyUrl);
    const body = JSON.stringify({ jsonrpc: '2.0', id: `debug-${++nextId}`, method, params: params ?? {} });
    const req = http.request({
      host: proxy.hostname, port: proxy.port, method: 'POST', path: BUS, agent: false,
      headers: { Host: 'bus.yawble.internal', 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body), Authorization: `Bearer ${token}` },
    }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        let reply;
        try { reply = JSON.parse(Buffer.concat(chunks).toString('utf8')); } catch { reject(new Error(`the app answered ${res.statusCode}`)); return; }
        if (reply && reply.error) reject(new Error(reply.error.message ?? 'the app refused the call'));
        else resolve(reply ? reply.result : undefined);
      });
    });
    req.on('error', (e) => reject(new Error(`could not reach the app (${e.message})`)));
    req.end(body);
  });
}

// An inspector command that waits for its answer does not keep this thread going by itself: a timer does. The script's
// thread does not wait for this thread (debug-boot.js), so the timer never keeps the process going.
setInterval(() => {}, 0x7fffffff);

try {
  if (!proxyUrl || !token) throw new Error('breakpoints work only inside a script run');
  const session = new Session();
  session.connectToMainThread();
  const post = (method, params) => new Promise((resolve, reject) => {
    session.post(method, params ?? {}, (error, result) => (error ? reject(new Error(error.message ?? String(error))) : resolve(result ?? {})));
  });
  // The script's thread is ending (debug-boot.js says so and waits a moment): let go of it, and say so.
  const ending = workerData.ending;
  Promise.resolve(Atomics.waitAsync(ending, 0, 0).value).then(() => {
    try { session.disconnect(); } catch { /* it is gone already */ }
    Atomics.store(ending, 0, 2);
    Atomics.notify(ending, 0);
  });
  const handlers = [];
  session.on('inspectorNotification', (m) => { for (const h of handlers) h(m.method, m.params ?? {}); });
  // The run's folder, as the script's thread sees it (debug-boot.js gives it): the script's files are under it.
  const root = workerData.root;
  const rootUrl = pathToFileURL(path.join(root, 'x')).href.slice(0, -1);
  await startDebugger({
    post, rpc, rootUrl,
    on: (handler) => handlers.push(handler),
    toUrl: (file) => pathToFileURL(path.join(root, file)).href,
  });
  parentPort.postMessage({ ready: true });
} catch (e) {
  parentPort.postMessage({ error: String(e?.message ?? e) });
}
