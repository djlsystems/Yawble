// What Node.js starts for a Debug run, in place of the script's main file: it starts the debug helper (a thread in
// this process, debug-worker.js), waits until the helper has set the breakpoints, and only then imports the main file,
// so a breakpoint on its first line holds. A run that cannot hold breakpoints fails here with the reason; it never
// runs the script without them.
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

function fail(why) {
  console.error(`Error: this Debug run cannot hold breakpoints: ${why}`);
  process.exit(1);
}

if (process.env.YAWBLE_SCRIPT_DEBUG !== '1' || !process.env.YAWBLE_SCRIPT_MAIN) fail('it was not started as a Debug run');

let Worker;
try {
  const inspector = await import('node:inspector');
  if (typeof inspector.Session?.prototype?.connectToMainThread !== 'function') throw new Error('no connectToMainThread');
  ({ Worker } = await import('node:worker_threads'));
} catch {
  fail(`Node.js ${process.versions.node} on this computer has no built-in inspector that a helper thread can use; install a current Node.js`);
}

// The run's folder: this file is in <folder>/node_modules/yawble.
const root = fileURLToPath(new URL('../../', import.meta.url));
const ending = new Int32Array(new SharedArrayBuffer(4)); // 0: running, 1: the script's thread is ending, 2: the helper let go
const worker = new Worker(new URL('./debug-worker.js', import.meta.url), { workerData: { root, ending } });
// The thread must not be blocked while the helper sets up (its inspector commands are served by this thread): wait with a promise.
const ready = await new Promise((resolve) => {
  worker.once('message', resolve);
  worker.once('error', (e) => resolve({ error: String(e?.message ?? e) }));
  worker.once('exit', () => resolve({ error: 'the debug helper ended before the script started' }));
});
if (!ready || ready.error) fail(ready?.error ?? 'the debug helper did not start');
worker.removeAllListeners('exit');
worker.on('error', () => {}); // the helper failing later never fails the script
worker.unref();              // nor does the helper keep the process going once the script is done
// At its end Node.js says it waits for an attached inspector. The helper is told to let go first, and this thread
// waits a moment for it to say it has, so the run ends without that line in its output.
process.on('exit', () => {
  Atomics.store(ending, 0, 1);
  Atomics.notify(ending, 0);
  Atomics.wait(ending, 0, 1, 500);
});

// An error the script's main flow does not catch ends here, in this file's import of the main file. Node.js awaits
// this file under a handler of its own, so whether the inspector ever sees such an error as uncaught depends on the
// version (Node.js 26 fails the run from that handler without throwing it again in JavaScript, so it never does). So
// it is rejected once more here, on every version, with
// nothing to catch it, from a Node.js callback (a pause whose frames are all this module's is never sent): the
// inspector says it is uncaught, and the helper pauses on it, showing it as it was at the throw. A handler is added
// once that is done, so the rejection is not a failure of its own, and the error goes on to Node.js, which fails the
// run with it as it always does.
function showUncaught(error) {
  return new Promise((resolve) => process.nextTick(() => {
    const shown = Promise.reject(error);
    queueMicrotask(() => {
      shown.catch(() => {});
      resolve();
    });
  }));
}

const entry = path.join(root, process.env.YAWBLE_SCRIPT_MAIN);
process.argv[1] = entry;
try {
  await import(pathToFileURL(entry).href);
} catch (error) {
  await showUncaught(error);
  throw error;
}
