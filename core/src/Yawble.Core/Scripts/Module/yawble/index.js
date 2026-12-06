// The Yawble module: what a script reaches the app through. It holds no logic of its own: every call goes to the app
// through the run's gateway with the run's token, and the app applies the script's rules.
import http from 'node:http';

/** The version of the calls this module speaks. The app answers run.start with the version it speaks. */
const API = 1;

const proxyUrl = process.env.HTTP_PROXY || process.env.http_proxy || process.env.ALL_PROXY || process.env.all_proxy;
const token = process.env.YAWBLE_RUN_TOKEN;
if (!proxyUrl || !token) throw new Error('the yawble module works only inside a script run');
const proxy = new URL(proxyUrl);
const BUS = 'http://bus.yawble.internal/mcp';

let nextId = 0;

/** One JSON-RPC call to the app. Rejects with the app's plain message when it refuses. */
function rpc(method, params) {
  return new Promise((resolve, reject) => {
    const body = JSON.stringify({ jsonrpc: '2.0', id: ++nextId, method, params: params ?? {} });
    const req = http.request({
      host: proxy.hostname, port: proxy.port, method: 'POST', path: BUS, agent: false,
      headers: { Host: 'bus.yawble.internal', 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(body), Authorization: `Bearer ${token}` },
    }, (res) => {
      const chunks = [];
      res.on('data', (c) => chunks.push(c));
      res.on('end', () => {
        const text = Buffer.concat(chunks).toString('utf8');
        let reply;
        try { reply = JSON.parse(text); } catch { reject(new Error(`yawble: the app answered ${res.statusCode} ${text.slice(0, 200)}`)); return; }
        if (reply && reply.error) reject(new Error(reply.error.message ?? 'the app refused the call'));
        else resolve(reply ? reply.result : undefined);
      });
    });
    req.on('error', (e) => reject(new Error(`yawble: could not reach the app (${e.message})`)));
    req.end(body);
  });
}

/** A call that may wait (on an agent, on the person): the app answers "pending" and the module asks again until it is done. */
async function call(method, params) {
  let r = await rpc(method, params);
  while (r && r.pending) r = await rpc('call.poll', { id: r.pending });
  return r ? r.value : undefined;
}

const start = await rpc('run.start', { api: API });
if (!start || start.api !== API) throw new Error('this script needs a newer Yawble');

// The script returned and left nothing to do: Node.js is about to exit on its own with this exit code. The app hears it
// before the process ends, so an exit code the sandbox reports afterwards without a word is not taken for the script's
// failure. A throw, an unhandled rejection or process.exit() never gets here; process.exitCode set by the script is
// passed on as it is.
let returned = false;
process.on('beforeExit', (code) => {
  if (returned) return;
  returned = true;
  const exitCode = Number(process.exitCode ?? code ?? 0);
  rpc('run.end', { exitCode: Number.isInteger(exitCode) ? exitCode : 1 }).catch(() => {});
});

/** What started this run: { kind, ... } with the changed files, the event's item, a tell's text, an agent's input, or the fire time. */
export const trigger = Object.freeze(start.trigger ?? { kind: 'person' });

/** The script's setting values, with the defaults script.json declares. */
export const settings = Object.freeze(start.settings ?? {});

/** True in a Test run: tells, host tasks and changing integration calls are simulated, and no heavy-work lease is taken. */
export const test = start.test === true;

/** Folders this run may use: its own data folder and the team's documents. */
export const folders = Object.freeze({ data: process.env.YAWBLE_SCRIPT_DATA ?? null, documents: process.env.YAWBLE_TEAM_DOCS ?? null });

const savedValues = new Map(Object.entries(start.saved ?? {}));

/** Values kept between this script's runs. A set is stored at once, so a run that fails later keeps it. */
export const saved = Object.freeze({
  get(name, fallback) { return savedValues.has(name) ? structuredClone(savedValues.get(name)) : fallback; },
  async set(name, value) {
    const stored = value === undefined ? null : value;
    await rpc('saved.set', { name, value: stored });
    if (stored === null) savedValues.delete(name); else savedValues.set(name, structuredClone(stored));
  },
  all() { return Object.fromEntries([...savedValues].map(([k, v]) => [k, structuredClone(v)])); },
});

/** A line in the run's log. */
export function log(...parts) {
  console.log(parts.map((p) => (typeof p === 'string' ? p : JSON.stringify(p))).join(' '));
}

/** The run's result: shown on the run, and returned to an agent that ran the script. */
export async function output(value) {
  await rpc('output', { value: value === undefined ? null : value });
}

/**
 * One line on what the run did, shown with its time on the script's member pane of the team (newest first) and kept
 * after the run: report(`Sent "${subject}" from ${from} to ${numbers}`). Call it only when the run did something: a
 * run that reports nothing leaves the pane's lines as they are. Line breaks become spaces; at most 500 characters.
 */
export async function report(text) {
  await rpc('report', { text: String(text ?? '') });
}

/**
 * Tells an agent. `to` is a member's name in the script's team, or { team } for another team's Manager.
 * options: wait (wait for the outcome and return the reply), reply (the shape the reply must have, such as
 * { tobacco: 'string', confidence: 'number' }), timeoutSec, attach (files to hand over).
 */
export async function tell(to, text, options = {}) {
  const target = typeof to === 'string' ? { member: to } : { team: to?.team, member: to?.member };
  return call('tell', { ...target, text, wait: options.wait === true || options.reply !== undefined, reply: options.reply, timeoutSec: options.timeoutSec, attach: options.attach });
}

/**
 * One of the team's integrations, by its name: integration('Support Inbox').call('list', { folder: 'INBOX' }).
 * A web API's operation is called under the team's rule for it: allowed, it is sent at once; one that asks first waits
 * for the person's approval (that wait does not count toward the script's timeout) and rejects when they decline; one
 * that is off rejects at once. In a Test run a changing call is not sent: it returns null.
 */
export function integration(name) {
  return Object.freeze({ call: (operation, args = {}) => call('integration.call', { name, operation, args }) });
}

/**
 * One of the team's host tasks, by its name: const r = await hostTask('Sign the build').run({ reason: 'release 1.4' }).
 * A host task is a program the person lets the team run on the computer itself, outside the sandbox. run() asks for it as
 * an agent of the team does: it starts at once under the person's standing approval, else it waits for their yes in
 * Needs you. It waits for the task to end and returns { ok, exitCode, timedOut, stoppedBy, seconds, output (its last
 * lines), log (the file with all of it), run, task, commit, checkAfter }. It rejects when nothing ran (refused,
 * declined). Only a reason can be given: the person defined the program, its arguments and its environment.
 * A Test run starts nothing and returns null.
 */
export function hostTask(name) {
  return Object.freeze({ run: (options = {}) => call('hostTask.run', { ...options, name }) });
}

/**
 * Runs fn while holding the app's heavy-work lease (a build, a test suite), so scripts and agents do not build at once:
 * heavyWork(() => build(), 'full build'). It waits in the lease's queue when the lease is taken; that wait does not
 * count toward the script's timeout. The lease is given back when fn ends or throws, and when the run ends. `what`
 * names the step where the lease is shown. Returns what fn returns. A Test run takes no lease and runs fn at once.
 */
export async function heavyWork(fn, what) {
  await call('heavyWork.begin', { what: typeof what === 'string' ? what : undefined });
  try { return await fn(); }
  finally { await call('heavyWork.end', {}); }
}
