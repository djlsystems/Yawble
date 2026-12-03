// A real inspector worker stand-in, without a gateway or a loopback connection.
import { mkdtempSync, mkdirSync, readFileSync, writeFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { spawnSync, execFileSync } from 'node:child_process';
import assert from 'node:assert/strict';

const root = mkdtempSync(path.join(tmpdir(), 'debug-boot-probe-'));
const moduleDir = path.join(root, 'node_modules', 'yawble');
mkdirSync(moduleDir, { recursive: true });
writeFileSync(path.join(root, 'package.json'), '{"type":"module"}');
writeFileSync(path.join(moduleDir, 'package.json'), '{"type":"module"}');
writeFileSync(path.join(moduleDir, 'debug-worker.js'), `
import { parentPort, workerData } from 'node:worker_threads';
import { Session } from 'node:inspector';
import { appendFileSync } from 'node:fs';
const s = new Session(); s.connectToMainThread();
setInterval(() => {}, 1000);
const post = (method, params = {}) => new Promise((resolve, reject) => s.post(method, params, (e, r) => e ? reject(e) : resolve(r)));
s.on('Debugger.paused', ({params: p}) => {
  if (p.data?.uncaught) appendFileSync(workerData.root + '/pauses.txt', 'UNCAUGHT_PAUSE\u005cn');
  s.post('Debugger.resume');
});
await post('Debugger.enable');
await post('Debugger.setPauseOnExceptions', {state: 'all'});
parentPort.postMessage({ready: true});
setInterval(() => {
  if (Atomics.load(workerData.ending, 0)) {
    s.disconnect(); Atomics.store(workerData.ending, 0, 2);
    Atomics.notify(workerData.ending, 0); process.exit(0);
  }
}, 5);
`);
const current = readFileSync(new URL('../../core/src/Yawble.Core/Scripts/Module/yawble/debug-boot.js', import.meta.url), 'utf8');
const previous = execFileSync('git', ['show', 'd6d2b467~1:core/src/Yawble.Core/Scripts/Module/yawble/debug-boot.js'], {encoding: 'utf8'});
try {
  const results = {};
  for (const [version, boot] of [['previous', previous], ['current', current]]) {
    writeFileSync(path.join(moduleDir, 'debug-boot.js'), boot);
    for (const caught of [false, true]) {
      writeFileSync(path.join(root, 'pauses.txt'), '');
      writeFileSync(path.join(root, 'main.js'), `process.on('unhandledRejection', () => console.log('LISTENER_CALLED'));\n${caught ? "try { throw new Error('probe failure'); } catch {}\nconsole.log('caught ok');" : "throw new Error('probe failure');"}`);
      const run = spawnSync(process.execPath, [path.join(moduleDir, 'debug-boot.js')], {
        encoding: 'utf8', timeout: 15000,
        env: {...process.env, YAWBLE_SCRIPT_DEBUG: '1', YAWBLE_SCRIPT_MAIN: 'main.js'},
      });
      assert.ifError(run.error);
      run.stdout += readFileSync(path.join(root, 'pauses.txt'), 'utf8');
      assert.equal(run.status, caught ? 0 : 1);
      assert.doesNotMatch(run.stdout + run.stderr, /LISTENER_CALLED/);
      if (caught) assert.doesNotMatch(run.stdout, /UNCAUGHT_PAUSE/);
      if (!caught && version === 'current') assert.match(run.stdout, /UNCAUGHT_PAUSE/);
      if (!caught) {
        assert.match(run.stderr, /Error: probe failure/);
        const lines = run.stderr.split(/\r?\n/);
        const location = lines.findIndex((line) => line.startsWith('node:internal/'));
        assert.ok(location >= 0, 'Node prints its internal error location');
        results[version] = lines.slice(location, location + 6).join('\n');
      }
      console.log(JSON.stringify({node: process.version, version, caught, exit: run.status, stdout: run.stdout, stderr: run.stderr}));
    }
  }
  assert.equal(results.current, results.previous, 'Node error location and arrow remain unchanged');
} finally { rmSync(root, {recursive: true, force: true}); }
