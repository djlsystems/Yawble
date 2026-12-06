// @vitest-environment node
import http from 'node:http';
import path from 'node:path';
import { pathToFileURL } from 'node:url';
import net, { type AddressInfo } from 'node:net';
import { afterAll, beforeAll, beforeEach, describe, expect, it } from 'vitest';

// The Yawble module a script imports (core/src/Yawble.Core/Scripts/Module/yawble/index.js), run against a stand-in for
// the run's gateway: an HTTP server on this process's loopback that answers the module's JSON-RPC calls. Nothing
// outside this process is reached.
interface Call { method: string; params: Record<string, unknown>; url: string; auth: string | undefined; host: string | undefined }
const calls: Call[] = [];
let answer: (c: Call) => unknown = () => ({});
let server: http.Server;
let yawble: any;
let refusal: string | undefined;

/** The refusal message when a connection to this listener's port is refused with EACCES; any other error throws. */
function loopbackRefusal(port: number): Promise<string | undefined> {
  return new Promise((resolve, reject) => {
    const socket = net.connect(port, '127.0.0.1');
    socket.once('connect', () => { socket.destroy(); resolve(undefined); });
    socket.once('error', (e: NodeJS.ErrnoException) => {
      socket.destroy();
      if (e.code === 'EACCES') resolve(e.message);
      else reject(e);
    });
  });
}

beforeEach((ctx) => {
  if (refusal) ctx.skip(`this computer refuses a connection to the loopback (an agent's sandbox), so the module cannot reach this test's stand-in gateway: ${refusal}`);
});

beforeAll(async () => {
  server = http.createServer((req, res) => {
    const chunks: Buffer[] = [];
    req.on('data', (c: Buffer) => chunks.push(c));
    req.on('end', () => {
      const body = JSON.parse(Buffer.concat(chunks).toString('utf8'));
      const call: Call = { method: body.method, params: body.params, url: req.url ?? '', auth: req.headers.authorization, host: req.headers.host };
      calls.push(call);
      let reply: unknown;
      try { reply = { jsonrpc: '2.0', id: body.id, result: answer(call) }; }
      catch (e) { reply = { jsonrpc: '2.0', id: body.id, error: { code: -32000, message: (e as Error).message } }; }
      res.writeHead(200, { 'Content-Type': 'application/json' });
      res.end(JSON.stringify(reply));
    });
  });
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve));
  const port = (server.address() as AddressInfo).port;
  // Where this process is refused a loopback connection ("connect EACCES", an agent's sandbox) the module cannot reach
  // the stand-in, so every test is skipped with the reason (as ScriptDebugNodeTests in the core does). Any other error
  // fails the file; on a computer that allows the connection every test runs.
  refusal = await loopbackRefusal(port);
  if (refusal) return;
  process.env.HTTP_PROXY = `http://127.0.0.1:${port}`;
  process.env.YAWBLE_RUN_TOKEN = 'run-token-1';
  process.env.YAWBLE_SCRIPT_DATA = '/data/of/the/script';
  answer = (c) => {
    if (c.method === 'run.start') return { api: 1, trigger: { kind: 'folder', added: ['a.jpg'] }, settings: { threshold: 0.6 }, saved: { seen: ['x.jpg'] }, test: false };
    return {};
  };
  const file = path.resolve(__dirname, '../../../core/src/Yawble.Core/Scripts/Module/yawble/index.js');
  yawble = await import(/* @vite-ignore */ pathToFileURL(file).href);
});

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()));
  delete process.env.HTTP_PROXY;
  delete process.env.YAWBLE_RUN_TOKEN;
  delete process.env.YAWBLE_SCRIPT_DATA;
});

describe('the Yawble module', () => {
  it('asks the app for the run at import, through the proxy, with the run token', () => {
    const start = calls[0]!;
    expect(start.method).toBe('run.start');
    expect(start.params).toEqual({ api: 1 });
    expect(start.url).toBe('http://bus.yawble.internal/mcp');
    expect(start.host).toBe('bus.yawble.internal');
    expect(start.auth).toBe('Bearer run-token-1');
    expect(yawble.trigger).toEqual({ kind: 'folder', added: ['a.jpg'] });
    expect(yawble.settings).toEqual({ threshold: 0.6 });
    expect(yawble.test).toBe(false);
    expect(yawble.folders.data).toBe('/data/of/the/script');
    expect(Object.isFrozen(yawble.trigger)).toBe(true);
  });

  it('saved.get reads what the run started with; saved.set stores at once and is read back', async () => {
    expect(yawble.saved.get('seen')).toEqual(['x.jpg']);
    expect(yawble.saved.get('missing', 7)).toBe(7);
    // A value read is a copy: changing it changes nothing kept.
    yawble.saved.get('seen').push('changed');
    expect(yawble.saved.get('seen')).toEqual(['x.jpg']);

    calls.length = 0;
    await yawble.saved.set('seen', ['x.jpg', 'y.jpg']);
    expect(calls).toHaveLength(1);
    expect(calls[0]!.method).toBe('saved.set');
    expect(calls[0]!.params).toEqual({ name: 'seen', value: ['x.jpg', 'y.jpg'] });
    expect(yawble.saved.get('seen')).toEqual(['x.jpg', 'y.jpg']);
    await yawble.saved.set('seen', undefined);
    expect(calls[1]!.params).toEqual({ name: 'seen', value: null });
    expect(yawble.saved.get('seen', 'gone')).toBe('gone');
    expect(yawble.saved.all()).toEqual({});
  });

  it('output sends the result', async () => {
    calls.length = 0;
    await yawble.output({ logged: 3 });
    expect(calls[0]).toMatchObject({ method: 'output', params: { value: { logged: 3 } } });
  });

  it('report sends one line of text, as a string', async () => {
    calls.length = 0;
    await yawble.report('Released 2026.12.05.1 for linux');
    await yawble.report(42);
    await yawble.report(undefined);
    expect(calls.map((c) => c.params)).toEqual([{ text: 'Released 2026.12.05.1 for linux' }, { text: '42' }, { text: '' }]);
    expect(calls.every((c) => c.method === 'report')).toBe(true);
  });

  it('a tell that waits is asked about again until it is done, and returns the reply', async () => {
    calls.length = 0;
    let polls = 0;
    answer = (c) => {
      if (c.method === 'tell') return { pending: 'c1' };
      if (c.method === 'call.poll') return ++polls < 3 ? { pending: 'c1' } : { value: { tobacco: 'Net Wt 14', confidence: 0.8 } };
      return {};
    };
    const reply = await yawble.tell('ImageDetector', 'Describe the photo', { reply: { tobacco: 'string', confidence: 'number' }, attach: ['C:/photos/a.jpg'] });
    expect(reply).toEqual({ tobacco: 'Net Wt 14', confidence: 0.8 });
    expect(calls.map((c) => c.method)).toEqual(['tell', 'call.poll', 'call.poll', 'call.poll']);
    expect(calls[0]!.params).toEqual({ member: 'ImageDetector', text: 'Describe the photo', wait: true, reply: { tobacco: 'string', confidence: 'number' }, attach: ['C:/photos/a.jpg'] });
    expect(calls[1]!.params).toEqual({ id: 'c1' });
  });

  it('a tell to another team names the team; without wait it does not wait', async () => {
    calls.length = 0;
    answer = () => ({ value: { deliverable: 41 } });
    expect(await yawble.tell({ team: 'Engineering' }, 'The build failed.')).toEqual({ deliverable: 41 });
    expect(calls[0]!.params).toMatchObject({ team: 'Engineering', text: 'The build failed.', wait: false });
  });

  it('a refusal rejects with the app\'s message', async () => {
    answer = () => { throw new Error("Photos has no agent member named 'Nobody'"); };
    await expect(yawble.tell('Nobody', 'hi')).rejects.toThrow("Photos has no agent member named 'Nobody'");
    await expect(yawble.integration('Texting').call('send', { to: '+1' })).rejects.toThrow('Photos has no agent');
  });

  it('integration and hostTask calls name what they call; heavyWork holds the lease around the work and gives it back when the work throws', async () => {
    calls.length = 0;
    answer = (c) => (c.method === 'integration.call' ? { value: { status: 200, body: { items: [] } } } : { value: null });
    expect(await yawble.integration('Support Inbox').call('list', { folder: 'INBOX' })).toEqual({ status: 200, body: { items: [] } });
    expect(calls[0]).toMatchObject({ method: 'integration.call', params: { name: 'Support Inbox', operation: 'list', args: { folder: 'INBOX' } } });
    await yawble.hostTask('Sign the build').run();
    expect(calls[1]!.method).toBe('hostTask.run');
    expect(calls[1]!.params).toEqual({ name: 'Sign the build' });

    calls.length = 0;
    expect(await yawble.heavyWork(async () => 'built')).toBe('built');
    await expect(yawble.heavyWork(async () => { throw new Error('build failed'); })).rejects.toThrow('build failed');
    expect(calls.map((c) => c.method)).toEqual(['heavyWork.begin', 'heavyWork.end', 'heavyWork.begin', 'heavyWork.end']);
  });

  it('hostTask.run gives the task\'s name and the reason, waits for the task through the poll, and returns its outcome', async () => {
    calls.length = 0;
    let polls = 0;
    const outcome = { task: 'Sign the build', run: 12, ok: false, exitCode: 3, timedOut: false, stoppedBy: null, seconds: 41.5, output: 'signing\nthe key is missing', log: 'C:/docs/task-runs/sign-12.log' };
    answer = (c) => {
      if (c.method === 'hostTask.run') return { pending: 'c7' };
      if (c.method === 'call.poll') return ++polls < 2 ? { pending: 'c7' } : { value: outcome };
      return {};
    };
    // A task that ran and failed is returned, not thrown: the script decides what a failure means.
    expect(await yawble.hostTask('Sign the build').run({ reason: 'release 1.4' })).toEqual(outcome);
    expect(calls.map((c) => c.method)).toEqual(['hostTask.run', 'call.poll', 'call.poll']);
    expect(calls[0]!.params).toEqual({ name: 'Sign the build', reason: 'release 1.4' });

    // What a script gives beyond a reason reaches the app, which refuses it: the module drops nothing silently.
    calls.length = 0;
    answer = (c) => {
      if (c.method === 'hostTask.run' && 'args' in c.params) throw new Error("a host task takes only a reason, not 'args'");
      return { value: null };
    };
    await expect(yawble.hostTask('Sign the build').run({ args: ['--force'] })).rejects.toThrow("a host task takes only a reason, not 'args'");
    expect(calls[0]!.params).toEqual({ name: 'Sign the build', args: ['--force'] });
    // The name is the one hostTask was given, whatever the options say.
    await yawble.hostTask('Sign the build').run({ name: 'Another task' });
    expect(calls[1]!.params).toEqual({ name: 'Sign the build' });
    // Nothing ran (declined, refused): the call rejects with the app's reason. A Test run's stand-in is null.
    answer = () => { throw new Error('the person declined the host task Sign the build (request 9): not today; nothing ran'); };
    await expect(yawble.hostTask('Sign the build').run()).rejects.toThrow('the person declined the host task Sign the build');
    answer = () => ({ value: null });
    expect(await yawble.hostTask('Sign the build').run()).toBeNull();
  });

  it('heavyWork names the step, waits for the lease through the poll before the work starts, and ends once whatever the work does', async () => {
    calls.length = 0;
    let polls = 0;
    const order: string[] = [];
    answer = (c) => {
      order.push(c.method);
      if (c.method === 'heavyWork.begin') return { pending: 'c3' };
      if (c.method === 'call.poll') return ++polls < 3 ? { pending: 'c3' } : { value: null };
      return { value: null };
    };
    const result = await yawble.heavyWork(async () => { order.push('work'); return { tests: 412 }; }, 'full test suite');
    expect(result).toEqual({ tests: 412 });
    // The work starts only once the lease is the run's, and the lease is given back after it.
    expect(order).toEqual(['heavyWork.begin', 'call.poll', 'call.poll', 'call.poll', 'work', 'heavyWork.end']);
    expect(calls[0]!.params).toEqual({ what: 'full test suite' });

    // Without a name the app names the step; a name that is not text is not sent.
    calls.length = 0;
    answer = () => ({ value: null });
    await yawble.heavyWork(() => 1);
    await yawble.heavyWork(() => 1, 42);
    expect(calls.filter((c) => c.method === 'heavyWork.begin').map((c) => c.params)).toEqual([{}, {}]);

    // A lease that could not be taken: the work does not run, and nothing is given back.
    calls.length = 0;
    let ran = false;
    answer = (c) => { if (c.method === 'heavyWork.begin') throw new Error('the run is ending'); return { value: null }; };
    await expect(yawble.heavyWork(() => { ran = true; })).rejects.toThrow('the run is ending');
    expect(ran).toBe(false);
    expect(calls.map((c) => c.method)).toEqual(['heavyWork.begin']);
  });
});
